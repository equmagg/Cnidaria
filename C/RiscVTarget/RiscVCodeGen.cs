using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Linq;
using System.Numerics;
using System.Text;
using Cnidaria.Cs;
using Cnidaria.RiscV;

namespace Cnidaria.C;

public sealed class RiscVCodeGeneratorOptions
{
    public static RiscVCodeGeneratorOptions Default => new RiscVCodeGeneratorOptions();

    public bool EmitStartup { get; set; } = true;
    internal Action<NativeUnwindInfo>? RecordUnwindInfo { get; set; }
    internal bool EmitUnwindTables { get; set; }
    public string EntryFunctionName { get; set; } = "main";
    /// <summary>Starts the program through the C library's __libc_start_main, so returning from main runs exit</summary>
    public bool CLibraryStartup { get; set; }
    // The managed backend lays imported runtime code out again assuming every instruction takes 4 bytes
    internal bool CompressInstructions { get; set; } = true;
}

public sealed class RiscVCodeGenerator
{
    private const string TextSectionName = ".text";
    private const string RodataSectionName = ".rodata";
    private const string StringSectionName = ".rodata.str1.1";
    private const string DataSectionName = ".data";
    private const string BssSectionName = ".bss";

    private static readonly MachineRegister Sp = MachineRegister.X2;
    private static readonly MachineRegister FramePointer = MachineRegister.X8;
    private static readonly MachineRegister Ra = MachineRegister.X1;
    private static readonly MachineRegister GpScratch7 = MachineRegister.X13;
    private static readonly MachineRegister GpScratch8 = MachineRegister.X10;
    private static readonly MachineRegister GpScratch9 = MachineRegister.X11;
    private static readonly MachineRegister GpScratch10 = MachineRegister.X12;
    private static readonly ImmutableArray<MachineRegister> ManagedGeneralScratch = ImmutableArray.Create(
        MachineRegister.X5, MachineRegister.X6, MachineRegister.X7, MachineRegister.X28, MachineRegister.X29);
    private static readonly ImmutableArray<MachineRegister> SpareGeneralScratch = ImmutableArray.Create(MachineRegister.X30, MachineRegister.X31);
    private static readonly ImmutableArray<MachineRegister> ManagedFloatingScratch = ImmutableArray.Create(MachineRegister.F0, MachineRegister.F1);
    private static readonly ImmutableArray<MachineRegister> SpareFloatingScratch = ImmutableArray.Create(MachineRegister.F2);
    private static readonly MachineRegister MaskRegister = MachineRegister.V0;
    private const int VectorRegisterCount = 32;
    private const int VectorScratchGroups = 3;
    // The rodata fallback costs an auipc and a load that may miss, so a chain up to that length still beats it
    private const int WideImmediateInstructionBudget = 4;
    private const int RoundTowardZero = 1;

    private readonly LirModule _module;
    private readonly FileScopeLinkageMap _fileScopeLinkage;
    private readonly TargetInfo _target;
    private readonly RVTarget _machineTarget;
    private readonly LSRAOptions _allocationOptions;
    private readonly ScratchNeeds _scratchNeeds;
    private readonly RiscVCodeGeneratorOptions _options;
    private readonly Dictionary<FunctionSymbol, string> _functionLabels = new Dictionary<FunctionSymbol, string>();
    private readonly Dictionary<string, string> _functionLabelsByName = new Dictionary<string, string>(StringComparer.Ordinal);
    private readonly Dictionary<GimpleLabel, string> _labelAddressLabels = new Dictionary<GimpleLabel, string>();
    private readonly Dictionary<LirBlock, List<string>> _labelAddressBlocks = new Dictionary<LirBlock, List<string>>();
    private readonly Dictionary<Symbol, string> _dataLabels = new Dictionary<Symbol, string>();
    private readonly Dictionary<string, string> _dataLabelsByName = new Dictionary<string, string>(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _stringLabels = new Dictionary<string, string>(StringComparer.Ordinal);
    private readonly Dictionary<long, string> _wideImmediateLabels = new Dictionary<long, string>();
    private readonly Dictionary<(int Size, ulong Bits), string> _floatingLiteralLabels = new Dictionary<(int Size, ulong Bits), string>();
    private readonly HashSet<string> _usedLabels = new HashSet<string>(StringComparer.Ordinal);
    private readonly List<RVObjectSymbol> _symbols = new List<RVObjectSymbol>();
    private readonly DataSectionBuilder _rodata = new DataSectionBuilder(RodataSectionName, RVObjectSectionKind.Rodata);
    // String literals live in their own section: they are interned while a global is mid-emission into .rodata
    private readonly DataSectionBuilder _strings = new DataSectionBuilder(StringSectionName, RVObjectSectionKind.Rodata);
    private readonly DataSectionBuilder _data = new DataSectionBuilder(DataSectionName, RVObjectSectionKind.Data);
    private readonly BssSectionBuilder _bss = new BssSectionBuilder(BssSectionName);
    private TextSectionBuilder _text = null!;
    private readonly UnwindTables? _unwindTables;
    private UnwindFunction? _unwindFunction;
    private int _nextLocalId;

    private RiscVCodeGenerator(
        LirModule module,
        LSRAOptions? allocationOptions,
        RiscVCodeGeneratorOptions? options)
    {
        _module = module ?? throw new ArgumentNullException(nameof(module));
        _fileScopeLinkage = FileScopeLinkageMap.Create(_module.SemanticModel);
        _target = module.SemanticModel.Compilation.Options.Target;
        if (_target.Architecture is not TargetArchitectureKind.RiscV32 and not TargetArchitectureKind.RiscV64)
            throw new NotSupportedException("RISC-V C backend requires RiscV32 or RiscV64 target.");
        _machineTarget = RVTarget.FromTargetInfo(_target);
        _allocationOptions = ReserveCodeGenScratchRegisters(_target, allocationOptions ?? LSRAOptions.ForTarget(_target));
        _scratchNeeds = new ScratchNeeds(_target, _machineTarget.HasB);
        _options = options ?? RiscVCodeGeneratorOptions.Default;
        if (_options.EmitUnwindTables)
            _unwindTables = new UnwindTables(_target, new UnwindRegisters(2, 1, -4, UnwindRegisterNumber), CreateLocalLabel, GetFunctionLabel, GetSymbolLabel);
    }

    // LSRA kills scratch registers where an instruction needs them; t5, t6 and ft2 stay out for what a shape takes besides
    private static LSRAOptions ReserveCodeGenScratchRegisters(TargetInfo target, LSRAOptions options)
    {
        return new LSRAOptions(
            generalRegisters: BeforeCalleeSaved(target, options.GeneralRegisters, ManagedGeneralScratch),
            floatingRegisters: options.FloatingRegisters.IsDefaultOrEmpty
                ? options.FloatingRegisters
                : BeforeCalleeSaved(target, options.FloatingRegisters, ManagedFloatingScratch),
            vectorRegisters: options.VectorRegisters,
            callBoundarySplitClasses: ImmutableArray.Create(LirRegisterClass.General, LirRegisterClass.Address, LirRegisterClass.Floating),
            stackAlignment: options.StackAlignment,
            spillSlotSize: options.SpillSlotSize,
            spillSlotAlignment: options.SpillSlotAlignment,
            stackArgumentSlotSize: options.StackArgumentSlotSize);
    }

    private static ImmutableArray<MachineRegister> BeforeCalleeSaved(TargetInfo target, ImmutableArray<MachineRegister> registers, ImmutableArray<MachineRegister> scratch)
    {
        var list = registers.Where(r => !scratch.Contains(r)).ToList();
        var firstCalleeSaved = list.FindIndex(r => TargetRegisterInfo.IsCalleeSaved(target, r));
        list.InsertRange(firstCalleeSaved < 0 ? list.Count : firstCalleeSaved, scratch);
        return list.ToImmutableArray();
    }

    // Counts the low bits each value has to hold right for its uses, the way extension elimination does, demand flows back through the operations whose low result bits come from the low operand bits
    internal sealed class LowBitsDemand
    {
        private readonly TargetInfo _target;
        private readonly Dictionary<LirVirtualRegister, int> _bits = new();
        private readonly HashSet<LirVirtualRegister> _zeroExtendedLoads = new();

        public LirFunction Function { get; }

        public LowBitsDemand(LirFunction function, TargetInfo target)
        {
            Function = function;
            _target = target;
            int registerBits = RegisterBits;
            for (bool changed = true; changed;)
            {
                changed = false;
                for (int blockIndex = function.Blocks.Length - 1; blockIndex >= 0; blockIndex--)
                {
                    ImmutableArray<LirInstruction> instructions = function.Blocks[blockIndex].Instructions;
                    for (int index = instructions.Length - 1; index >= 0; index--)
                    {
                        LirInstruction instruction = instructions[index];
                        for (int i = 0; i < instruction.Operands.Length; i++)
                        {
                            LirOperand operand = instruction.Operands[i];
                            changed |= operand.Kind == LirOperandKind.Register && operand.Register is LirVirtualRegister used
                                ? Demand(used, OperandDemand(instruction, i))
                                : DemandWhole(operand);
                        }

                        foreach (LirParallelCopy copy in instruction.ParallelCopies)
                        {
                            if (copy.Source.Kind == LirOperandKind.Register && copy.Source.Register is LirVirtualRegister copied)
                            {
                                bool sameWidth = IsPlainInteger(copied.Type) && IsPlainInteger(copy.Destination.Type) &&
                                    _target.SizeOf(copied.Type) == _target.SizeOf(copy.Destination.Type);
                                changed |= Demand(copied, sameWidth ? Of(copy.Destination) : registerBits);
                            }
                            else
                            {
                                changed |= DemandWhole(copy.Source);
                            }
                        }

                        changed |= DemandWhole(instruction.Address);
                    }
                }
            }

            if (_target.Is64Bit)
                FindZeroExtendedLoads();
        }

        private int RegisterBits => _target.RegisterSize * 8;

        private void FindZeroExtendedLoads()
        {
            var uses = new Dictionary<LirVirtualRegister, int>();
            foreach (LirBlock block in Function.Blocks)
            {
                foreach (LirInstruction instruction in block.Instructions)
                    LirFunctionBuilder.CountUses(instruction, uses);
            }

            foreach (LirBlock block in Function.Blocks)
            {
                for (int i = 1; i < block.Instructions.Length; i++)
                {
                    LirInstruction load = block.Instructions[i - 1];
                    LirInstruction conversion = block.Instructions[i];
                    if (load.Kind == LirInstructionKind.Load && load.Result is LirVirtualRegister loaded && IsPlainInteger(loaded.Type) && !IsPointerLike(loaded.Type) &&
                        _target.SizeOf(loaded.Type) == 4 && !GimpleTypes.IsSigned(loaded.Type, _target) && uses.GetValueOrDefault(loaded) == 1 &&
                        conversion.Kind is LirInstructionKind.Convert or LirInstructionKind.Cast && conversion.Operands.Length == 1 &&
                        ReferenceEquals(conversion.Operands[0].Register, loaded) && conversion.Result is LirVirtualRegister widened &&
                        IsPlainInteger(widened.Type) && !IsPointerLike(widened.Type) && _target.SizeOf(widened.Type) == 8 && !PassesLowBits(conversion))
                    {
                        _zeroExtendedLoads.Add(loaded);
                    }
                }
            }
        }

        public bool LoadsZeroExtended(LirInstruction load)
            => load.Result is LirVirtualRegister loaded && _zeroExtendedLoads.Contains(loaded);

        public bool ReadsZeroExtendedLoad(LirInstruction conversion)
            => conversion.Kind is LirInstructionKind.Convert or LirInstructionKind.Cast && conversion.Operands.Length == 1 &&
               conversion.Operands[0].Register is LirVirtualRegister source && _zeroExtendedLoads.Contains(source);

        public int Of(LirVirtualRegister register)
            => _bits.GetValueOrDefault(register);

        public bool IsLowBitsOnly(LirVirtualRegister register)
            => IsPlainInteger(register.Type) && _target.SizeOf(register.Type) * 8 < RegisterBits && Of(register) <= _target.SizeOf(register.Type) * 8;

        public bool PassesLowBits(LirInstruction instruction)
            => instruction.Kind is LirInstructionKind.Convert or LirInstructionKind.Cast && instruction.Result is LirVirtualRegister result &&
               instruction.Operands.Length == 1 && IsPlainInteger(result.Type) && IsPlainInteger(instruction.Operands[0].Type) &&
               (result.Type.Type is not BuiltinType builtin || builtin.BuiltinKind != BuiltinTypeKind.Bool) &&
               Of(result) <= Math.Min(_target.SizeOf(instruction.Operands[0].Type), _target.SizeOf(result.Type)) * 8;

        private bool DemandWhole(LirOperand? operand)
        {
            if (operand is null)
                return false;
            bool changed = operand.Register is LirVirtualRegister register && Demand(register, RegisterBits);
            if (!operand.Parts.IsDefault)
            {
                foreach (LirOperand part in operand.Parts)
                    changed |= DemandWhole(part);
            }
            return changed | DemandWhole(operand.Address);
        }

        private bool DemandWhole(LirAddress? address)
        {
            bool changed = false;
            for (; address is not null; address = address.BaseAddress)
                changed |= DemandWhole(address.BaseOperand) | DemandWhole(address.Index);
            return changed;
        }

        private bool Demand(LirVirtualRegister register, int bits)
        {
            if (bits <= Of(register))
                return false;
            _bits[register] = bits;
            return true;
        }

        private bool IsPlainInteger(QualifiedType type)
            => IsIntegerLike(type) && !IsRiscVVectorType(type) && _target.SizeOf(type) <= _target.RegisterSize;

        private int OperandDemand(LirInstruction instruction, int index)
        {
            int storedBits = NarrowStoreValueBits(instruction);
            if (storedBits != 0 && index == 0)
                return storedBits;

            LirVirtualRegister? result = instruction.Result;
            if (result is null || !IsPlainInteger(result.Type) || instruction.Operands.Any(operand => !IsPlainInteger(operand.Type)))
                return RegisterBits;

            int demanded = Of(result);
            switch (instruction.Kind)
            {
                case LirInstructionKind.Convert:
                case LirInstructionKind.Cast:
                    // Narrowing extends again from the low bits of the narrower type, widening may lean on the source being extended already
                    int resultBits = _target.SizeOf(result.Type) * 8;
                    return PassesLowBits(instruction) ? demanded
                        : _target.SizeOf(instruction.Operands[0].Type) * 8 > resultBits && (result.Type.Type is not BuiltinType builtin || builtin.BuiltinKind != BuiltinTypeKind.Bool) ? resultBits
                        : RegisterBits;
                case LirInstructionKind.Copy:
                    return _target.SizeOf(instruction.Operands[0].Type) == _target.SizeOf(result.Type) ? demanded : RegisterBits;
                case LirInstructionKind.Unary:
                    return instruction.Operator switch
                    {
                        "+" or "~" => demanded,
                        "-" => Math.Min(demanded, OperationBits(instruction.Operands[0].Type)),
                        _ => RegisterBits,
                    };
                case LirInstructionKind.Binary when instruction.Operands.Length == 2:
                    return BinaryOperandDemand(instruction, index, demanded);
                default:
                    return RegisterBits;
            }
        }

        private int BinaryOperandDemand(LirInstruction instruction, int index, int demanded)
        {
            LirOperand left = instruction.Operands[0];
            LirOperand other = instruction.Operands[1 - index];
            switch (instruction.Operator)
            {
                case "+":
                case "-":
                case "*":
                    int wordBits = Math.Min(OperationBits(left.Type), OperationBits(instruction.Operands[1].Type));
                    return Math.Min(demanded, wordBits);
                case "|":
                case "^":
                    return demanded;
                case "&":
                    if (!IsIntegerImmediate(other))
                        return demanded;
                    ulong mask = ImmediateBits(other) & (demanded >= 64 ? ulong.MaxValue : (1UL << demanded) - 1);
                    return 64 - BitOperations.LeadingZeroCount(mask);
                case "<<" when index == 0:
                    return IsIntegerImmediate(other)
                        ? Math.Max(0, Math.Min(demanded, OperationBits(left.Type)) - ShiftAmount(other, left.Type))
                        : Math.Min(demanded, OperationBits(left.Type));
                case ">>" when index == 0:
                    return IsIntegerImmediate(other)
                        ? Math.Min(OperationBits(left.Type), demanded + ShiftAmount(other, left.Type))
                        : OperationBits(left.Type);
                default:
                    return RegisterBits;
            }
        }

        // The *w forms read the low word only
        private int OperationBits(QualifiedType type)
            => _target.RegisterSize == 8 && _target.SizeOf(type) <= 4 ? 32 : RegisterBits;

        private int ShiftAmount(LirOperand amount, QualifiedType shifted)
            => (int)(ImmediateBits(amount) & (ulong)(OperationBits(shifted) - 1));

        private static bool IsIntegerImmediate(LirOperand operand)
            => operand.Kind == LirOperandKind.Immediate && operand.Immediate is not string && !IsFloatType(operand.Type);

        private ulong ImmediateBits(LirOperand operand)
        {
            ulong raw = unchecked((ulong)ConvertIntegerConstant(operand.Immediate));
            int typeBits = _target.SizeOf(operand.Type) * 8;
            if (typeBits is <= 0 or >= 64)
                return raw;
            ulong typeMask = (1UL << typeBits) - 1;
            raw &= typeMask;
            return GimpleTypes.IsSigned(operand.Type, _target) && (raw >> (typeBits - 1) & 1) != 0 ? raw | ~typeMask : raw;
        }

        // The width a store or an fmv keeps of its first operand, or zero when the instruction reads it whole
        private int NarrowStoreValueBits(LirInstruction instruction)
        {
            if (instruction.Operands.Length == 0 || instruction.Operands[0].Register is not LirVirtualRegister value || !IsPlainInteger(value.Type))
                return 0;

            int bits;
            if (instruction.Kind == LirInstructionKind.Store && instruction.Address is not null && IsPlainInteger(instruction.Address.ElementType))
                bits = _target.SizeOf(instruction.Address.ElementType) * 8;
            else if (instruction.Kind == LirInstructionKind.Cast && instruction.Result is LirVirtualRegister result && IsFloatType(result.Type) &&
                     CAbi.UsesHardwareFloatingRegister(_target, result.Type, isVariadicUnnamedArgument: false) &&
                     _target.SizeOf(result.Type) == _target.SizeOf(value.Type))
                bits = _target.SizeOf(result.Type) * 8;
            else
                return 0;
            return bits > 0 && bits <= _target.SizeOf(value.Type) * 8 ? bits : 0;
        }
    }

    internal enum OperandFusion
    {
        None,
        BitSet,
        BitInvert,
        BitTest,
        BitExtract,
        AndNot,
        OrNot,
        XorNot,
        ZeroExtendedShift,
        ZeroExtendedAdd,
        ZeroExtendedIndex,
    }

    /// <summary>Says from its shape alone which scratch registers an instruction's code works in, following the emission routines</summary>
    internal sealed class ScratchNeeds : IScratchNeeds
    {
        private static readonly ImmutableHashSet<MachineRegister> General = ManagedGeneralScratch.ToImmutableHashSet();
        private static readonly ImmutableHashSet<MachineRegister> Floating = ManagedFloatingScratch.ToImmutableHashSet();
        private static readonly ImmutableHashSet<MachineRegister> All = General.Union(Floating);
        private readonly TargetInfo _target;
        private readonly bool _hasB;

        internal ScratchNeeds(TargetInfo target, bool hasB)
        {
            _target = target;
            _hasB = hasB;
        }

        private LowBitsDemand? _lowBits;

        // Room to park two general and two floating registers, one 16-byte slot each
        public int BorrowAreaSize => 64;

        public LowBitsDemand LowBitsFor(LirFunction function)
            => _lowBits is LowBitsDemand lowBits && ReferenceEquals(lowBits.Function, function) ? lowBits : _lowBits = new LowBitsDemand(function, _target);

        public bool PassesBitsUnchanged(LirFunction function, LirInstruction conversion)
        {
            LowBitsDemand lowBits = LowBitsFor(function);
            return lowBits.PassesLowBits(conversion) || lowBits.ReadsZeroExtendedLoad(conversion);
        }

        public ImmutableHashSet<MachineRegister> Registers(ScratchClass classes)
            => classes switch
            {
                ScratchClass.General => General,
                ScratchClass.Floating => Floating,
                _ => All,
            };

        // The spares are kept for what a shape takes besides its spilled values: two general, as a branch's two operands, and one floating
        public int SpareCount(ScratchClass scratchClass)
            => 0;

        public bool MayFoldLoad(LirInstruction? previous, LirInstruction instruction)
            => false;

        public LirInstruction? FoldedOperandSource(ImmutableArray<LirInstruction> instructions, int index)
            => FoldableDefinition(instructions, index, out _);

        // A load or two may stand between a value and its reader, as long as nothing there calls or overwrites what the value is computed from
        public LirInstruction? FoldableDefinition(ImmutableArray<LirInstruction> instructions, int index, out OperandFusion fusion)
        {
            fusion = OperandFusion.None;
            for (var back = 1; back <= 3 && index - back >= 0; back++)
            {
                LirInstruction definition = instructions[index - back];
                if (definition.Kind is LirInstructionKind.Call or LirInstructionKind.InlineAssembly)
                    return null;
                fusion = FusionOf(definition, instructions[index]);
                if (fusion == OperandFusion.None)
                    continue;
                for (var between = index - back + 1; between < index; between++)
                {
                    if (Overwrites(instructions[between], definition))
                    {
                        fusion = OperandFusion.None;
                        return null;
                    }
                }
                return definition;
            }
            return null;
        }

        private static bool Overwrites(LirInstruction instruction, LirInstruction definition)
        {
            if (instruction.Kind is LirInstructionKind.Call or LirInstructionKind.InlineAssembly || !instruction.ParallelCopies.IsDefaultOrEmpty)
                return true;
            foreach (LirOperand operand in definition.Operands)
            {
                if (operand.Register is LirVirtualRegister read && ReferenceEquals(instruction.Result, read))
                    return true;
            }
            return false;
        }

        public OperandFusion FusionOf(LirInstruction? previous, LirInstruction reader)
        {
            if (!_hasB || previous?.Result is not LirVirtualRegister value || previous.Address is not null || !previous.ParallelCopies.IsDefaultOrEmpty ||
                reader.Result is null || reader.Address is not null || !reader.ParallelCopies.IsDefaultOrEmpty || !IsBitInteger(value.Type))
            {
                return OperandFusion.None;
            }

            int read = ReadingOperand(reader, value);
            if (read < 0)
                return OperandFusion.None;
            LirOperand? other = reader.Operands.Length == 2 ? reader.Operands[1 - read] : null;
            bool binary = reader.Kind == LirInstructionKind.Binary && other is not null;
            ImmutableArray<LirOperand> operands = previous.Operands;
            switch (previous.Kind)
            {
                case LirInstructionKind.Binary when previous.Operator == "<<" && IsOne(operands[0]) && IsRegister(operands[1]):
                    return binary && IsRegister(other) && IsBitInteger(reader.Result.Type)
                        ? reader.Operator switch { "|" => OperandFusion.BitSet, "^" => OperandFusion.BitInvert, "&" => OperandFusion.BitTest, _ => OperandFusion.None }
                        : OperandFusion.None;
                case LirInstructionKind.Binary when previous.Operator == ">>" && IsRegister(operands[0]) && IsBitInteger(operands[0].Type) &&
                                                    (IsRegister(operands[1]) || IsInteger(operands[1])):
                    return binary && reader.Operator == "&" && IsOne(other) && IsBitInteger(reader.Result.Type) ? OperandFusion.BitExtract : OperandFusion.None;
                case LirInstructionKind.Unary when previous.Operator == "~" && IsRegister(operands[0]):
                    return binary && IsRegister(other) && IsBitInteger(reader.Result.Type)
                        ? reader.Operator switch { "&" => OperandFusion.AndNot, "|" => OperandFusion.OrNot, _ => OperandFusion.None }
                        : OperandFusion.None;
                case LirInstructionKind.Binary when previous.Operator == "^" && IsRegister(operands[0]) && IsRegister(operands[1]):
                    return reader.Kind == LirInstructionKind.Unary && reader.Operator == "~" ? OperandFusion.XorNot : OperandFusion.None;
                case LirInstructionKind.Convert or LirInstructionKind.Cast when IsZeroExtendedWord(previous):
                    if (!binary)
                        return OperandFusion.None;
                    if (reader.Operator == "<<")
                        return read == 0 && IsInteger(other) && (ConvertIntegerConstant(other!.Immediate) & 63) != 0 ? OperandFusion.ZeroExtendedShift : OperandFusion.None;
                    if (reader.Operator != "+" || !IsRegister(other))
                        return OperandFusion.None;
                    return IsPointerLike(other!.Type) ? OperandFusion.ZeroExtendedIndex
                        : IsBitInteger(other.Type) && _target.SizeOf(other.Type) == 8 ? OperandFusion.ZeroExtendedAdd
                        : OperandFusion.None;
                default:
                    return OperandFusion.None;
            }
        }

        internal static int ReadingOperand(LirInstruction reader, LirVirtualRegister value)
        {
            var read = -1;
            for (var i = 0; i < reader.Operands.Length; i++)
            {
                if (reader.Operands[i].Kind != LirOperandKind.Register || !ReferenceEquals(reader.Operands[i].Register, value))
                    continue;
                if (read >= 0)
                    return -1;
                read = i;
            }
            return read;
        }

        private bool IsZeroExtendedWord(LirInstruction conversion)
            => _target.Is64Bit && conversion.Operands.Length == 1 && IsRegister(conversion.Operands[0]) && conversion.Result is LirVirtualRegister result &&
               IsBitInteger(conversion.Operands[0].Type) && !GimpleTypes.IsSigned(conversion.Operands[0].Type, _target) &&
               _target.SizeOf(conversion.Operands[0].Type) == 4 && IsBitInteger(result.Type) && _target.SizeOf(result.Type) == 8;

        private bool IsBitInteger(QualifiedType type)
            => IsIntegerLike(type) && !IsPointerLike(type) && !IsFloatType(type) && !IsRiscVVectorType(type) &&
               (type.Type is not BuiltinType builtin || builtin.BuiltinKind != BuiltinTypeKind.Bool) && _target.SizeOf(type) <= _target.RegisterSize;

        private static bool IsRegister(LirOperand? operand)
            => operand?.Kind == LirOperandKind.Register && operand.Register is LirVirtualRegister;

        private static bool IsInteger(LirOperand? operand)
            => operand?.Kind == LirOperandKind.Immediate && operand.Immediate is not string && !IsFloatType(operand.Type);

        private static bool IsOne(LirOperand? operand)
            => IsInteger(operand) && ConvertIntegerConstant(operand!.Immediate) == 1;

        public bool ReadsRightAfterWrite(LirInstruction instruction)
            => false;

        // A slot past the 12-bit load offset is reached through one more register
        public int StackAccessScratch(int spillAreaEnd, bool dynamicStack)
            => spillAreaEnd > 2040 ? 1 : 0;

        public ScratchClass Needs(LirInstruction instruction, LirInstruction? previous)
        {
            var result = instruction.Result;
            var operands = instruction.Operands;
            if (result is not null && !IsPlain(result.Type))
                return ScratchClass.All;
            foreach (var operand in operands)
            {
                if (operand.Kind is LirOperandKind.Segments || HasValue(operand) && !IsPlain(operand.Type))
                    return ScratchClass.All;
            }
            foreach (var copy in instruction.ParallelCopies)
            {
                if (!IsPlain(copy.Destination.Type) || HasValue(copy.Source) && !IsPlain(copy.Source.Type) ||
                    copy.Source.Kind is not (LirOperandKind.Register or LirOperandKind.Immediate or LirOperandKind.Void or LirOperandKind.None or LirOperandKind.Undefined) ||
                    copy.Source.Kind == LirOperandKind.Immediate && IsFloatType(copy.Source.Type))
                    return ScratchClass.All;
            }

            switch (instruction.Kind)
            {
                case LirInstructionKind.Select:
                    return ScratchClass.All;
                case LirInstructionKind.Nop:
                case LirInstructionKind.Jump:
                case LirInstructionKind.Unreachable:
                case LirInstructionKind.LandingPad:
                case LirInstructionKind.Parameter:
                case LirInstructionKind.Zero:
                case LirInstructionKind.ParallelCopy:
                    return ScratchClass.None;
                case LirInstructionKind.Copy:
                case LirInstructionKind.Constant:
                case LirInstructionKind.Return:
                    return operands.Length == 0 ? ScratchClass.None : ValueNeeds(operands[0]);
                case LirInstructionKind.Unary:
                    if (result is null || operands.Length != 1)
                        return ScratchClass.All;
                    if (IsFloatType(result.Type) || IsFloatType(operands[0].Type))
                        return instruction.Operator is "-" or "+" && operands[0].Kind == LirOperandKind.Register && IsFloatType(result.Type) &&
                            IsFloatType(operands[0].Type) && SameFloatingType(result.Type, operands[0].Type) ? ScratchClass.None : ScratchClass.All;
                    return ValueNeeds(operands[0]);
                case LirInstructionKind.Convert:
                case LirInstructionKind.Cast:
                    return result is null || operands.Length != 1 || IsFloatType(result.Type) || IsFloatType(operands[0].Type)
                        ? ScratchClass.All
                        : ValueNeeds(operands[0]);
                case LirInstructionKind.Binary:
                    return BinaryNeeds(instruction);
                case LirInstructionKind.MultiplyAdd:
                    return operands.All(static operand => operand.Kind == LirOperandKind.Register) ? ScratchClass.None : ScratchClass.All;
                case LirInstructionKind.AddressOf:
                    return instruction.Address is null || HasComputedBase(instruction.Address) ? ScratchClass.All : ScratchClass.None;
                case LirInstructionKind.Load:
                    return instruction.Address is null ? ScratchClass.All : AddressNeeds(instruction.Address);
                case LirInstructionKind.Store:
                    if (instruction.Address is null || operands.Length == 0)
                        return ScratchClass.All;
                    // An indexed address takes both spares, leaving none for a constant to store
                    if (operands[0].Kind != LirOperandKind.Register && !IsZero(operands[0]) && IsIndexed(instruction.Address))
                        return ScratchClass.General;
                    return AddressNeeds(instruction.Address) | ValueNeeds(operands[0]);
                case LirInstructionKind.Branch:
                    return BranchNeeds(instruction);
                case LirInstructionKind.Atomic:
                    return instruction.Address is null ? ScratchClass.None : ScratchClass.General;
                case LirInstructionKind.Call:
                    // Scalar arguments move one at a time through at most the two spares; vector intrinsics configure in t4
                    return IsRiscVVectorIntrinsicCall(instruction) ? ScratchClass.All : ScratchClass.None;
                case LirInstructionKind.InlineAssembly when instruction.SourceStatement is GimpleAsmStatement asmStatement &&
                                                            !InlineAsmConstraints.FormatsThroughScratch(asmStatement):
                    return ScratchClass.None;
                default:
                    return ScratchClass.All;
            }
        }

        private bool IsPlain(QualifiedType type)
            => !IsAggregateType(type) && !IsRiscVVectorType(type) &&
               (IsFloatType(type)
                   ? CAbi.UsesHardwareFloatingRegister(_target, type, isVariadicUnnamedArgument: false)
                   : Math.Max(1, _target.SizeOf(type)) <= _target.RegisterSize);

        private static bool HasValue(LirOperand operand)
            => operand.Kind is not (LirOperandKind.Void or LirOperandKind.None or LirOperandKind.Undefined);

        private static ScratchClass ValueNeeds(LirOperand operand)
            => operand.Kind is LirOperandKind.Register or LirOperandKind.Void or LirOperandKind.None or LirOperandKind.Undefined or
                LirOperandKind.Immediate or LirOperandKind.Symbol or LirOperandKind.Label or LirOperandKind.StackSlot
                ? ScratchClass.None
                : ScratchClass.All;

        private static bool SameFloatingType(QualifiedType left, QualifiedType right)
            => IsFloat32(left) == IsFloat32(right);

        private ScratchClass BinaryNeeds(LirInstruction instruction)
        {
            var result = instruction.Result;
            if (result is null || instruction.Operands.Length != 2)
                return ScratchClass.All;
            var left = instruction.Operands[0];
            var right = instruction.Operands[1];
            if (IsFloatType(result.Type) || IsFloatType(left.Type) || IsFloatType(right.Type))
            {
                if (!IsFloatType(left.Type) || !IsFloatType(right.Type) || !SameFloatingType(left.Type, right.Type) ||
                    left.Kind is not (LirOperandKind.Register or LirOperandKind.Immediate) ||
                    right.Kind is not (LirOperandKind.Register or LirOperandKind.Immediate) ||
                    left.Kind == LirOperandKind.Immediate && right.Kind == LirOperandKind.Immediate)
                    return ScratchClass.All;
                if (instruction.Operator is "+" or "-" or "*" or "/")
                    return IsFloatType(result.Type) && SameFloatingType(result.Type, left.Type) ? ScratchClass.None : ScratchClass.All;
                return instruction.Operator is "==" or "!=" or "<" or "<=" or ">" or ">=" ? ScratchClass.None : ScratchClass.All;
            }

            if (left.Kind is not (LirOperandKind.Register or LirOperandKind.Immediate) || right.Kind is not (LirOperandKind.Register or LirOperandKind.Immediate) ||
                left.Immediate is string || right.Immediate is string)
                return ScratchClass.All;

            // Constants and scaled indices take at most the two spares; a reciprocal division works in three scratch registers
            return LirStrengthReduction.TryGetMagicDivisor(instruction, _target, out _) ? ScratchClass.General : ScratchClass.None;
        }

        private static bool HasComputedBase(LirAddress address)
            => address.Kind switch
            {
                LirAddressKind.Indirect => address.BaseOperand?.Kind != LirOperandKind.Register,
                LirAddressKind.Field or LirAddressKind.Element => address.BaseAddress is null || HasComputedBase(address.BaseAddress),
                _ => false,
            };

        // An index is added into scratch, and scaled apart from the add unless Zba's shNadd does both
        private ScratchClass AddressNeeds(LirAddress address)
            => address.Kind switch
            {
                LirAddressKind.StackSlot or LirAddressKind.Symbol => ScratchClass.None,
                LirAddressKind.Indirect => address.BaseOperand?.Kind == LirOperandKind.Register ? ScratchClass.None : ScratchClass.General,
                LirAddressKind.Field when address.BaseAddress is not null => AddressNeeds(address.BaseAddress),
                LirAddressKind.Element when address.BaseAddress is not null =>
                    address.Index is null || address.Index.Kind == LirOperandKind.Immediate
                        ? AddressNeeds(address.BaseAddress)
                        : _hasB && address.BaseAddress.Kind != LirAddressKind.Element && address.Scale is 1 or 2 or 4 or 8
                            ? AddressNeeds(address.BaseAddress)
                            : ScratchClass.General,
                _ => ScratchClass.All,
            };

        private static bool IsIndexed(LirAddress address)
            => address.Kind switch
            {
                LirAddressKind.Element => address.Index is not null && address.Index.Kind != LirOperandKind.Immediate || address.BaseAddress is not null && IsIndexed(address.BaseAddress),
                LirAddressKind.Field => address.BaseAddress is not null && IsIndexed(address.BaseAddress),
                _ => false,
            };

        private static bool IsZero(LirOperand operand)
            => operand.Kind == LirOperandKind.Immediate && operand.Immediate is not string && !IsFloatType(operand.Type) &&
               operand.Immediate is IConvertible && ConvertIntegerConstant(operand.Immediate) == 0;

        private static ScratchClass BranchNeeds(LirInstruction branch)
        {
            var operands = branch.Operands;
            if (operands.Length == 2 && branch.Operator is "==" or "!=" or "<" or "<=" or ">" or ">=")
            {
                if (IsFloatType(operands[0].Type) || IsFloatType(operands[1].Type))
                {
                    return operands[0].Kind == LirOperandKind.Register && operands[1].Kind == LirOperandKind.Register &&
                        IsFloatType(operands[0].Type) && IsFloatType(operands[1].Type) && SameFloatingType(operands[0].Type, operands[1].Type)
                        ? ScratchClass.None
                        : ScratchClass.All;
                }
                return ValueNeeds(operands[0]) | ValueNeeds(operands[1]);
            }
            if (operands.Length != 1 || IsFloatType(operands[0].Type))
                return ScratchClass.All;
            return ValueNeeds(operands[0]);
        }
    }

    /// <summary>Holds back the scratch groups the vector emitters need, sized for the widest group in the function</summary>
    private static LSRAOptions ReserveVectorScratchRegisters(LSRAOptions options, LirFunction function, int groups)
    {
        if (options.VectorRegisters.IsDefaultOrEmpty)
            return options;

        var group = MaxVectorGroupRegisters(function);
        var scratchBase = (int)MachineRegister.V0 + VectorRegisterCount - groups * group;
        var needsMask = FunctionNeedsVectorMask(function);
        var allocatable = options.VectorRegisters
            .Where(register => (int)register < scratchBase && (register != MaskRegister || !needsMask))
            .ToImmutableArray();

        return new LSRAOptions(
            generalRegisters: options.GeneralRegisters,
            floatingRegisters: options.FloatingRegisters,
            vectorRegisters: allocatable,
            callBoundarySplitClasses: options.CallBoundarySplitClasses,
            stackAlignment: options.StackAlignment,
            spillSlotSize: options.SpillSlotSize,
            spillSlotAlignment: options.SpillSlotAlignment,
            stackArgumentSlotSize: options.StackArgumentSlotSize);
    }

    /// <summary>Scratch groups the emitters can demand: one, unless a tuple or a non-register vector operand needs all three</summary>
    private static int MinimumVectorScratchGroups(LirFunction function)
    {
        foreach (var block in function.Blocks)
        {
            foreach (var instruction in block.Instructions)
            {
                if (instruction.Kind == LirInstructionKind.Vector)
                    return VectorScratchGroups;
                if (!IsRiscVVectorIntrinsicCall(instruction))
                {
                    if (VectorOperandNeedsMaterializing(instruction))
                        return VectorScratchGroups;
                    continue;
                }

                var name = ((FunctionSymbol)instruction.Operands[0].Symbol!).Name;
                if (name.StartsWith("__riscv_vcreate_", StringComparison.Ordinal) ||
                    name.StartsWith("__riscv_vget_", StringComparison.Ordinal) ||
                    name.StartsWith("__riscv_vset_", StringComparison.Ordinal))
                {
                    return VectorScratchGroups;
                }

                if (VectorOperandNeedsMaterializing(instruction))
                    return VectorScratchGroups;
            }
        }

        return 1;
    }

    private static bool VectorOperandNeedsMaterializing(LirInstruction instruction)
    {
        foreach (var operand in instruction.Operands)
        {
            if (operand.Type.Type is RVVectorType && operand.Kind != LirOperandKind.Register)
                return true;
        }

        return false;
    }

    private static bool HasSpilledVectorRegister(AllocationResult allocation)
    {
        foreach (var register in allocation.Function.VirtualRegisters)
        {
            if (register.RegisterClass == LirRegisterClass.Vector && allocation[register].IsSpilled)
                return true;
        }

        return false;
    }

    private static int MaxVectorGroupRegisters(LirFunction function)
    {
        var group = 1;
        foreach (var register in function.VirtualRegisters)
        {
            if (register.Type.Type is RVVectorType vector)
                group = Math.Max(group, vector.RegisterCount);
        }

        return group;
    }

    private static bool FunctionNeedsVectorMask(LirFunction function)
    {
        foreach (var register in function.VirtualRegisters)
        {
            if (register.Type.Type is RVVectorType vector && vector.IsMask || register.Type.Type is VectorType vectorType && vectorType.IsMask)
                return true;
        }

        return function.Blocks.SelectMany(static b => b.Instructions).Any(static i => i.Kind == LirInstructionKind.InlineAssembly);
    }

    public static RiscVProgram Generate(
        LirModule module,
        LSRAOptions? allocationOptions = null,
        RiscVCodeGeneratorOptions? options = null)
        => new RiscVCodeGenerator(module, allocationOptions, options).Generate();

    private RiscVProgram Generate()
    {
        _text = new TextSectionBuilder(TextSectionName);
        IndexFunctions();
        EmitGlobalStorage();
        foreach (var function in _module.Functions)
        {
            _module.SemanticModel.Compilation.Options.CancellationToken.ThrowIfCancellationRequested();
            EmitFunction(function);
        }

        var selectedEntry = _functionLabelsByName.TryGetValue(_options.EntryFunctionName, out var entryLabel)
            ? entryLabel
            : (_functionLabels.Values.FirstOrDefault() ?? string.Empty);
        var entry = IsLinuxExecutableTarget && _options.EmitStartup
            ? EmitLinuxRuntime(selectedEntry)
            : selectedEntry;

        _text.RelaxBranches(_symbols);
        AddSectionSymbols();
        if (_options.CompressInstructions)
            _text.Compress(_symbols, _machineTarget);
        var dataSections = ImmutableArray.CreateBuilder<RVDataSection>();
        dataSections.Add(_rodata.ToSection());
        dataSections.Add(_strings.ToSection());
        dataSections.Add(_data.ToSection());
        dataSections.Add(_bss.ToSection());
        if (_unwindTables is not null)
        {
            foreach (UnwindSection section in _unwindTables.CreateSections(_text.GetFinalOffset))
                dataSections.Add(CreateUnwindSection(section));
        }

        return new RiscVProgram(
            _machineTarget,
            _text.ToSection(),
            dataSections.ToImmutable(),
            _symbols.ToImmutableArray(),
            entry);
    }

    private bool IsLinuxExecutableTarget
        => _target.OperatingSystem == OperatingSystemKind.Linux && _target.IsRiscV;

    private const string LibcStartMain = "__libc_start_main";

    private string EmitLinuxRuntime(string userEntryLabel)
        => _options.CLibraryStartup ? EmitLinuxCLibraryStart(userEntryLabel) : EmitLinuxStart(userEntryLabel);

    // The sequence glibc's crt1 runs: __libc_start_main(main, argc, argv, init, fini, rtld_fini, stack_end)
    private string EmitLinuxCLibraryStart(string userEntryLabel)
    {
        if (string.IsNullOrEmpty(userEntryLabel))
            throw new InvalidOperationException("A C library entry sequence needs an entry function.");

        var label = CreateUniqueGlobalLabel("_start");
        var startOffset = _text.ByteLength;
        _text.DefineLabel(label);
        BeginUnwindFunction(isOutermost: true);
        Emit(RVInstruction.I(_machineTarget.Is64Bit ? RVInstrKind.Ld : RVInstrKind.Lw, RVRegister.X11, RVRegister.X2, 0));
        Emit(RVInstruction.I(RVInstrKind.Addi, RVRegister.X12, RVRegister.X2, _target.PointerSize));
        Emit(RVInstruction.I(RVInstrKind.Andi, RVRegister.X2, RVRegister.X2, -16));
        var hiOffset = _text.ByteLength;
        Emit(new RVInstruction(RVInstrKind.Auipc, RVRegister.X10, symbol: userEntryLabel, relocationKind: RVRelocationKind.AbsoluteUpper20));
        _text.AddRelocation(hiOffset, userEntryLabel, 0, RVObjectRelocationKind.PcrelHi20);
        var loOffset = _text.ByteLength;
        Emit(new RVInstruction(RVInstrKind.Addi, RVRegister.X10, RVRegister.X10, RVRegister.Invalid, 0, userEntryLabel, RVRelocationKind.AbsoluteLow12));
        _text.AddRelocation(loOffset, userEntryLabel, 0, RVObjectRelocationKind.PcrelLo12I);
        Emit(RVInstruction.I(RVInstrKind.Addi, RVRegister.X13, RVRegister.X0, 0));
        Emit(RVInstruction.I(RVInstrKind.Addi, RVRegister.X14, RVRegister.X0, 0));
        Emit(RVInstruction.I(RVInstrKind.Addi, RVRegister.X15, RVRegister.X0, 0));
        Emit(RVInstruction.I(RVInstrKind.Addi, RVRegister.X16, RVRegister.X2, 0));
        EmitCall(LibcStartMain);
        Emit(new RVInstruction(RVInstrKind.Ebreak));

        EndUnwindFunction();
        _symbols.Add(new RVObjectSymbol(label, TextSectionName, startOffset, _text.ByteLength - startOffset, RVObjectSymbolBinding.Global, RVObjectSymbolKind.Function));
        return label;
    }

    private string EmitLinuxStart(string userEntryLabel)
    {
        var label = CreateUniqueGlobalLabel("_start");
        var startOffset = _text.ByteLength;
        _text.DefineLabel(label);
        BeginUnwindFunction(isOutermost: true);

        Emit(RVInstruction.I(_machineTarget.Is64Bit ? RVInstrKind.Ld : RVInstrKind.Lw, RVRegister.X10, RVRegister.X2, 0));
        Emit(RVInstruction.I(RVInstrKind.Addi, RVRegister.X11, RVRegister.X2, _target.PointerSize));
        Emit(RVInstruction.I(RVInstrKind.Addi, RVRegister.X12, RVRegister.X10, 1));
        Emit(RVInstruction.I(RVInstrKind.Slli, RVRegister.X12, RVRegister.X12, _target.PointerSize == 8 ? 3 : 2));
        Emit(RVInstruction.R(RVInstrKind.Add, RVRegister.X12, RVRegister.X12, RVRegister.X11));
        Emit(RVInstruction.I(RVInstrKind.Andi, RVRegister.X2, RVRegister.X2, -16));
        if (!string.IsNullOrEmpty(userEntryLabel))
            EmitCall(userEntryLabel);
        else
            Emit(RVInstruction.I(RVInstrKind.Addi, RVRegister.X10, RVRegister.X0, 0));
        Emit(RVInstruction.I(RVInstrKind.Addi, RVRegister.X17, RVRegister.X0, 93));
        Emit(new RVInstruction(RVInstrKind.Ecall));
        Emit(new RVInstruction(RVInstrKind.Ebreak));

        EndUnwindFunction();
        _symbols.Add(new RVObjectSymbol(label, TextSectionName, startOffset, _text.ByteLength - startOffset, RVObjectSymbolBinding.Global, RVObjectSymbolKind.Function));
        return label;
    }

    private void EmitCall(string label)
    {
        var offset = _text.ByteLength;
        Emit(RVInstruction.J(RVInstrKind.Jal, RVRegister.X1, label));
        _text.AddRelocation(offset, label, 0, RVObjectRelocationKind.Jal20);
    }

    private void Emit(RVInstruction instruction)
        => _text.Emit(instruction);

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
        _symbols.Add(new RVObjectSymbol(TextSectionName, TextSectionName, 0, _text.ByteLength, RVObjectSymbolBinding.Local, RVObjectSymbolKind.Section));
        _symbols.Add(new RVObjectSymbol(RodataSectionName, RodataSectionName, 0, _rodata.ByteLength, RVObjectSymbolBinding.Local, RVObjectSymbolKind.Section));
        _symbols.Add(new RVObjectSymbol(StringSectionName, StringSectionName, 0, _strings.ByteLength, RVObjectSymbolBinding.Local, RVObjectSymbolKind.Section));
        _symbols.Add(new RVObjectSymbol(DataSectionName, DataSectionName, 0, _data.ByteLength, RVObjectSymbolBinding.Local, RVObjectSymbolKind.Section));
        _symbols.Add(new RVObjectSymbol(BssSectionName, BssSectionName, 0, _bss.ByteLength, RVObjectSymbolBinding.Local, RVObjectSymbolKind.Section));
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
                var binding = internalLinkage ? RVObjectSymbolBinding.Local : RVObjectSymbolBinding.Global;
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
    {
        var name = CreateExternalLabel(symbol.Name);
        _symbols.Add(new RVObjectSymbol(name, string.Empty, 0, 0, RVObjectSymbolBinding.External, RVObjectSymbolKind.Object));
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
        var integer = ConvertIntegerConstant(value);
        section.EmitInteger(integer, size, _target.Endianness);
        return size;
    }

    // Absolute code addresses: the image is linked at a fixed base, so no runtime relocation is needed
    private string CreateJumpTable(IReadOnlyList<string> targetLabels)
    {
        var label = CreateLocalLabel("jump_table");
        int offset = _rodata.Align(4);
        _rodata.DefineSymbol(label, offset, targetLabels.Count * 4, RVObjectSymbolBinding.Local, _symbols);
        for (int i = 0; i < targetLabels.Count; i++)
        {
            _rodata.AddRelocation(_rodata.ByteLength, targetLabels[i], i * 4, RVObjectRelocationKind.PcRelative32);
            _rodata.EmitZero(4);
            _text.Reference(targetLabels[i]);
        }
        return label;
    }

    private void EmitPointerRelocation(DataSectionBuilder section, string symbol, long addend = 0)
    {
        var offset = section.ByteLength;
        section.EmitZero(_target.PointerSize);
        section.AddRelocation(offset, symbol, checked((int)addend), _target.PointerSize == 8 ? RVObjectRelocationKind.Absolute64 : RVObjectRelocationKind.Absolute32);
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
            return CreateExternalLabel(function.Name);
        }

        if (TryGetDefinedDataLabel(symbol, out var dataLabel))
            return dataLabel;

        return CreateExternalLabel(symbol.Name);
    }

    private bool TryGetDefinedDataLabel(Symbol symbol, [NotNullWhen(true)] out string? label)
    {
        label = null;
        return symbol is not FunctionSymbol &&
            (_dataLabels.TryGetValue(symbol, out label) || _dataLabelsByName.TryGetValue(symbol.Name, out label));
    }

    private void EmitFunction(LirFunction function)
    {
        if (function.Symbol is null || !_functionLabels.TryGetValue(function.Symbol, out var label))
            throw new NotSupportedException("Cannot emit anonymous functions to object code.");

        // Allocate with the smaller reservation first; the full set only if a vector spilled
        var scratchGroups = MinimumVectorScratchGroups(function);
        var allocationOptions = ReserveVectorScratchRegisters(_allocationOptions, function, scratchGroups);
        var allocation = LinearScanRegisterAllocator.Allocate(function, _target, allocationOptions, _scratchNeeds);
        if (scratchGroups != VectorScratchGroups && HasSpilledVectorRegister(allocation))
        {
            scratchGroups = VectorScratchGroups;
            allocationOptions = ReserveVectorScratchRegisters(_allocationOptions, function, scratchGroups);
            allocation = LinearScanRegisterAllocator.Allocate(function, _target, allocationOptions, _scratchNeeds);
        }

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

        var context = new FunctionEmissionContext(this, function, allocation, allocationOptions, label, blockLabels, jumpOnlyBlocks, scratchGroups);
        var startOffset = _text.ByteLength;
        _text.DefineLabel(label);
        BeginUnwindFunction(isOutermost: false, function.Symbol.Personality);
        context.EmitPrologue();
        context.EmitBlocks();
        if (!_text.EndsWithoutFallthrough)
            context.EmitTrap();
        EndUnwindFunction();
        var size = _text.ByteLength - startOffset;
        var binding = _fileScopeLinkage.IsInternal(function.Symbol) ? RVObjectSymbolBinding.Local : RVObjectSymbolBinding.Global;
        _symbols.Add(new RVObjectSymbol(label, TextSectionName, startOffset, size, binding, RVObjectSymbolKind.Function));
    }

    private RVDataSection CreateUnwindSection(UnwindSection section)
    {
        var builder = new DataSectionBuilder(section.Name, RVObjectSectionKind.Rodata);
        builder.Align(4);
        foreach (UnwindReference reference in section.References)
        {
            if (reference.Kind == UnwindReferenceKind.Distance)
            {
                section.SetWord(reference.Offset, _text.GetOffset(reference.Label) + reference.Addend - _text.GetOffset(reference.Origin!));
                continue;
            }

            builder.AddRelocation(reference.Offset, reference.Label, reference.Addend, RVObjectRelocationKind.PcRelative32);
            _text.Reference(reference.Label);
        }

        builder.EmitBytes([.. section.Bytes], section.Length);
        if (section.Label is not null)
            builder.DefineSymbol(section.Label, 0, 0, RVObjectSymbolBinding.Local, _symbols);
        return builder.ToSection();
    }

    private static int UnwindRegisterNumber(MachineRegister register)
        => register >= MachineRegister.F0 ? 32 + (register - MachineRegister.F0) : register - MachineRegister.X0;

    private string GetFunctionLabel(string name)
        => _functionLabelsByName.TryGetValue(name, out string? label) ? label : CreateExternalLabel(name);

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
        var baseName = $".L{SanitizeSymbolName(prefix)}";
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
        _strings.DefineSymbol(label, offset, bytes.Length + 1, RVObjectSymbolBinding.Local, _symbols);
        _strings.EmitBytes(bytes, bytes.Length);
        _strings.EmitByte(0);
        _stringLabels.Add(text, label);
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

    // Mirrors the immediate forms below: true when the emitter would load this constant into a register every time
    internal static bool NeedsRegisterForConstant(TargetInfo target, LirInstructionKind kind, string? op, ImmutableArray<LirOperand> operands, int index)
    {
        var constant = operands[index];
        if (constant.Kind != LirOperandKind.Immediate || constant.Immediate is string)
            return false;
        if (IsFloatType(constant.Type))
        {
            return CAbi.UsesHardwareFloatingRegister(target, constant.Type, isVariadicUnnamedArgument: false) &&
                kind is LirInstructionKind.Binary or LirInstructionKind.MultiplyAdd or LirInstructionKind.Branch or LirInstructionKind.Store;
        }

        // A value wider than a register already lives in memory, where a hoisted copy saves nothing
        if (!IsIntegerLike(constant.Type) && !IsPointerLike(constant.Type) || target.SizeOf(constant.Type) > target.PointerSize)
            return false;

        var value = ConvertIntegerConstant(constant.Immediate);
        if (target.Is64Bit && target.SizeOf(constant.Type) == 4)
            value = (int)value;
        if (value == 0)
            return false;

        switch (kind)
        {
            case LirInstructionKind.Store:
                return index == 0;
            case LirInstructionKind.Branch:
                return operands.Length == 2;
            case LirInstructionKind.Select:
                // The values go through registers, and a bound the select also takes as a value shares that register
                if (index >= 2 || index == 0 || IsSameConstant(constant, operands[2]) || IsSameConstant(constant, operands[3]))
                    return true;
                return op switch
                {
                    "==" or "!=" or "<" or ">=" => !FitsImmediate12(value),
                    _ => !FitsImmediate12(value + 1),
                };
            case LirInstructionKind.Binary:
                return op switch
                {
                    "*" => index == 0 || (value & (value - 1)) != 0 && !TryPlanMultiply(value, target.HasFeature(TargetArchitectureFeatures.RiscVB), out _) || value < 0,
                    "/" or "%" => false,
                    "<<" => index == 0 && (value != 1 || !target.HasFeature(TargetArchitectureFeatures.RiscVB)),
                    ">>" or "rotr" => index == 0,
                    "rotl" => true,
                    "-" => index == 0 || !FitsImmediate12(-value),
                    "&" => !FitsImmediate12(value) && !IsSingleBit(~value) &&
                           !TryGetBitRun(unchecked((ulong)value), Math.Min(target.SizeOf(constant.Type), target.RegisterSize) * 8, out _, out _),
                    "|" or "^" => !FitsImmediate12(value) && !IsSingleBit(value),
                    "+" or "==" or "!=" => !FitsImmediate12(value),
                    "<" or ">=" => !FitsImmediate12(index == 1 ? value : value + 1),
                    "<=" or ">" => !FitsImmediate12(index == 1 ? value + 1 : value),
                    _ => false,
                };
            case LirInstructionKind.Call:
                return IsRiscVVectorIntrinsicCall(operands) && IsVectorScalarRegisterOperand(operands, index, value);
            default:
                return false;
        }

        static bool FitsImmediate12(long value)
            => value is >= -2048 and <= 2047;

        bool IsSingleBit(long value)
            => target.HasFeature(TargetArchitectureFeatures.RiscVB) && BitOperations.IsPow2(unchecked((ulong)value));

        static bool IsSameConstant(LirOperand constant, LirOperand other)
            => other.Kind == LirOperandKind.Immediate && Equals(constant.Immediate, other.Immediate) && ReferenceEquals(constant.Type.Type, other.Type.Type);
    }

    // A mask of only the low or only the high bits is a shift pair, so it never needs a register
    private static bool TryGetBitRun(ulong mask, int bits, out int shift, out bool keepsLow)
    {
        ulong full = bits >= 64 ? ulong.MaxValue : (1UL << bits) - 1;
        mask &= full;
        ulong cleared = ~mask & full;
        keepsLow = (mask & (mask + 1)) == 0;
        shift = System.Numerics.BitOperations.TrailingZeroCount(keepsLow ? ~mask : mask);
        return mask != 0 && mask != full && (keepsLow || (cleared & (cleared + 1)) == 0);
    }

    internal readonly record struct MultiplyPlan(long Odd, int FirstShift, bool FirstSubtracts, int SecondShift, bool SecondFromFirst, int FinalShift);

    // At most as many operations as li and mul, (x << a) + x, (x << a) - x, then (v << j) + v or (v << j) + x and a final shift, each a cycle where mul takes several
    internal static bool TryPlanMultiply(long multiplier, bool hasB, out MultiplyPlan plan)
    {
        plan = default;
        if (multiplier <= 1)
            return false;
        int finalShift = BitOperations.TrailingZeroCount(multiplier);
        long odd = multiplier >> finalShift;
        int budget = finalShift != 0 ? 1 : 2;
        for (var first = 1; first < 63 && odd != 1; first++)
        {
            if (odd == (1L << first) + 1 && (hasB && first <= 3 ? 1 : 2) <= budget || first >= 2 && odd == (1L << first) - 1 && budget >= 2)
            {
                plan = new MultiplyPlan(odd, first, odd != (1L << first) + 1, 0, false, finalShift);
                return true;
            }
        }

        for (var first = 1; hasB && budget >= 2 && first <= 3; first++)
        {
            long value = (1L << first) + 1;
            for (var second = 1; second <= 3; second++)
            {
                if (odd != value * ((1L << second) + 1) && odd != (value << second) + 1)
                    continue;
                plan = new MultiplyPlan(odd, first, false, second, odd == value * ((1L << second) + 1), finalShift);
                return true;
            }
        }

        plan = new MultiplyPlan(odd, 0, false, 0, false, finalShift);
        return odd == 1;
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

    private static bool IsRiscVVectorType(QualifiedType type)
        => type.Type is RVVectorType or VectorType;

    private static bool IsRiscVVectorIntrinsicCall(LirInstruction instruction)
        => instruction.Kind == LirInstructionKind.Call && IsRiscVVectorIntrinsicCall(instruction.Operands);

    private static bool IsRiscVVectorIntrinsicCall(ImmutableArray<LirOperand> operands)
        => operands.Length != 0 && operands[0].Kind == LirOperandKind.Symbol && TargetRegisterInfo.IsRiscVVectorIntrinsic(operands[0].Symbol);

    // Only the scalar of a vx form, just before vl, goes through a register, and not where a twin carries the value in its instruction
    private static bool IsVectorScalarRegisterOperand(ImmutableArray<LirOperand> operands, int index, long value)
    {
        string[] parts = ((FunctionSymbol)operands[0].Symbol!).Name.Substring("__riscv_".Length).Split('_');
        return index == operands.Length - 2 && parts.Length > 2 && parts[1] is "vx" or "wx" && !VectorImmediateTwin(parts[0], parts[1], value, out _);
    }

    // A scalar that fits five bits rides in the instruction, signed for arithmetic and compares and unsigned for shift counts
    private static bool VectorImmediateTwin(string mnemonic, string form, long value, out RVInstrKind twin)
    {
        twin = default;
        bool count = mnemonic is "vsll" or "vsrl" or "vsra" or "vssrl" or "vssra" or "vnsrl" or "vnsra" or "vnclipu" or "vnclip" or "vslidedown" or "vrgather";
        bool signed = mnemonic is "vadd" or "vrsub" or "vand" or "vor" or "vxor" or "vmseq" or "vmsne" or "vmsleu" or "vmsle" or "vmsgtu" or "vmsgt" or "vsaddu" or "vsadd";
        if (count ? value is < 0 or > 31 : !signed || value is < -16 or > 15)
            return false;

        return RVEncodedInstructions.TryGetOpcode(mnemonic + (form == "vx" ? ".vi" : ".wi"), out twin);
    }

    /// <summary>Names the element width and length multiplier one vector operation runs at</summary>
    private readonly struct VectorShape
    {
        public VectorShape(int elementWidth, int lengthMultiplierLog2, bool isFloating)
        {
            ElementWidth = elementWidth;
            LengthMultiplierLog2 = lengthMultiplierLog2;
            IsFloating = isFloating;
        }

        public int ElementWidth { get; }
        public int LengthMultiplierLog2 { get; }
        public bool IsFloating { get; }
        public int GroupRegisters => LengthMultiplierLog2 <= 0 ? 1 : 1 << LengthMultiplierLog2;
    }

    /// <summary>Carries the RVV tail and mask policies an intrinsic name asks for</summary>
    private readonly struct VectorPolicy
    {
        private VectorPolicy(bool masked, bool keepsDestination, bool tailAgnostic, bool maskAgnostic)
        {
            Masked = masked;
            KeepsDestination = keepsDestination;
            TailAgnostic = tailAgnostic;
            MaskAgnostic = maskAgnostic;
        }

        public bool Masked { get; }
        public bool KeepsDestination { get; }
        public bool TailAgnostic { get; }
        public bool MaskAgnostic { get; }

        public static VectorPolicy Agnostic => new VectorPolicy(false, false, true, true);
        public static VectorPolicy Undisturbed => new VectorPolicy(false, true, false, true);

        /// <summary>Strips a policy suffix; without one an operation is unmasked and both tail and mask are agnostic</summary>
        public static VectorPolicy Parse(ref string name)
        {
            if (TryStrip(ref name, "_tumu"))
                return new VectorPolicy(true, true, false, false);
            if (TryStrip(ref name, "_tum"))
                return new VectorPolicy(true, true, false, true);
            if (TryStrip(ref name, "_tu"))
                return new VectorPolicy(false, true, false, true);
            if (TryStrip(ref name, "_mu"))
                return new VectorPolicy(true, true, true, false);
            if (TryStrip(ref name, "_m"))
                return new VectorPolicy(true, false, true, true);
            return Agnostic;
        }

        private static bool TryStrip(ref string name, string suffix)
        {
            if (!name.EndsWith(suffix, StringComparison.Ordinal))
                return false;
            name = name.Substring(0, name.Length - suffix.Length);
            return true;
        }
    }

    private sealed class FunctionEmissionContext
    {
        private readonly RiscVCodeGenerator _owner;
        private readonly LirFunction _function;
        private readonly AllocationResult _allocation;
        private readonly LSRAOptions _allocationOptions;
        private readonly int _vectorScratchGroup;
        private readonly int _vectorScratchGroups;
        private readonly string _functionLabel;
        private readonly IReadOnlyDictionary<LirBlock, string> _labels;
        private readonly IReadOnlyDictionary<LirBlock, LirBlock> _jumpOnlyBlocks;
        private LowBitsDemand _lowBits = null!;
        private readonly Dictionary<LirInstruction, (LirInstruction Definition, OperandFusion Fusion)> _fusedReaders = new();
        private readonly HashSet<LirInstruction> _fusedDefinitions = new();
        private LirBlock? _currentBlock;
        private readonly bool _hasCalls;
        private readonly int _raSaveOffset;
        private readonly int _riscVVarArgsSaveAreaOffset;
        private readonly int _riscVVarArgsSaveAreaSize;
        private readonly int _totalFrameSize;
        private readonly int _firstStackStep;
        private readonly string _epilogueLabel;
        private bool _epilogueReferenced;
        private bool _epilogueEmitted;
        private readonly IntegerRepresentationFact[] _integerRepresentationFacts = new IntegerRepresentationFact[32];
        private RVRegister _vectorConfigLength = RVRegister.Invalid;
        private RVRegister _vectorConfigResult = RVRegister.Invalid;
        private int _vectorConfigType = -1;
        private readonly HashSet<MachineRegister> _callOperandRegisters = new HashSet<MachineRegister>();
        private int _currentInstructionPosition;
        private LirInstruction? _currentInstruction;
        private readonly MachineRegister[] _scratchRoles = { MachineRegister.Invalid, MachineRegister.Invalid, MachineRegister.Invalid, MachineRegister.Invalid, MachineRegister.Invalid, MachineRegister.Invalid, MachineRegister.Invalid, MachineRegister.Invalid, MachineRegister.Invalid, MachineRegister.Invalid };
        private readonly List<(MachineRegister Register, int Offset, bool Saved)> _borrowedScratch = new();
        private bool _placeholdersIssued;
        private LirBlock? _fallthroughBlock;
        private bool _useCallPreservationSources;

        private enum IntegerRepresentationKind : byte
        {
            Unknown,
            SignExtended,
            ZeroExtended,
        }

        private readonly struct IntegerRepresentationFact
        {
            public IntegerRepresentationFact(IntegerRepresentationKind kind, int bits)
            {
                Kind = kind;
                Bits = bits;
            }

            public IntegerRepresentationKind Kind { get; }
            public int Bits { get; }
            public bool IsKnown => Kind != IntegerRepresentationKind.Unknown;

            public static IntegerRepresentationFact Unknown => default;
            public static IntegerRepresentationFact SignExtended(int bits) => new IntegerRepresentationFact(IntegerRepresentationKind.SignExtended, bits);
            public static IntegerRepresentationFact ZeroExtended(int bits) => new IntegerRepresentationFact(IntegerRepresentationKind.ZeroExtended, bits);
        }

        private enum ScratchRole
        {
            General0,
            General1,
            General2,
            General3,
            General4,
            General5,
            General6,
            Floating0,
            Floating1,
            Floating2,
        }

        // Past V31, so no register class test or encoding mistakes a placeholder for a register
        private const int ScratchPlaceholderBase = 200;

        private MachineRegister GpScratch0 => ResolveScratch(ScratchRole.General0);
        private MachineRegister GpScratch1 => ResolveScratch(ScratchRole.General1);
        private MachineRegister GpScratch2 => ResolveScratch(ScratchRole.General2);
        private MachineRegister GpScratch3 => ResolveScratch(ScratchRole.General3);
        private MachineRegister GpScratch4 => ResolveScratch(ScratchRole.General4);
        private MachineRegister GpScratch5 => ResolveScratch(ScratchRole.General5);
        private MachineRegister GpScratch6 => ResolveScratch(ScratchRole.General6);
        private MachineRegister GpVectorConfigScratch => GpScratch4;
        private MachineRegister FpScratch0 => ResolveScratch(ScratchRole.Floating0);
        private MachineRegister FpScratch1 => ResolveScratch(ScratchRole.Floating1);
        private MachineRegister FpScratch2 => ResolveScratch(ScratchRole.Floating2);

        private static MachineRegister ScratchHome(ScratchRole role)
            => role switch
            {
                ScratchRole.General0 => MachineRegister.X5,
                ScratchRole.General1 => MachineRegister.X6,
                ScratchRole.General2 => MachineRegister.X7,
                ScratchRole.General3 => MachineRegister.X28,
                ScratchRole.General4 => MachineRegister.X29,
                ScratchRole.General5 => MachineRegister.X30,
                ScratchRole.General6 => MachineRegister.X31,
                ScratchRole.Floating0 => MachineRegister.F0,
                ScratchRole.Floating1 => MachineRegister.F1,
                _ => MachineRegister.F2,
            };

        // Homes are free where their class was killed; elsewhere a role is a placeholder bound at its first use
        private MachineRegister ResolveScratch(ScratchRole role)
        {
            if (_currentInstruction is null)
                return ScratchHome(role);
            var scratchClass = role >= ScratchRole.Floating0 ? ScratchClass.Floating : ScratchClass.General;
            if ((_allocation.GetScratchKills(_currentInstructionPosition) & scratchClass) != 0)
                return ScratchHome(role);
            _placeholdersIssued = true;
            return (MachineRegister)(ScratchPlaceholderBase + (int)role);
        }

        private static bool IsScratchPlaceholder(MachineRegister register, out ScratchRole role)
        {
            role = (ScratchRole)((int)register - ScratchPlaceholderBase);
            return role is >= ScratchRole.General0 and <= ScratchRole.Floating2;
        }

        private MachineRegister BindScratch(ScratchRole role)
        {
            if (_scratchRoles[(int)role] == MachineRegister.Invalid)
                _scratchRoles[(int)role] = FindFreeScratch(role);
            var bound = _scratchRoles[(int)role];

            var borrow = _borrowedScratch.FindIndex(entry => entry.Register == bound);
            if (borrow >= 0 && !_borrowedScratch[borrow].Saved)
            {
                var (register, offset, _) = _borrowedScratch[borrow];
                EmitRaw(RVInstruction.S(SpillStoreOpcode(register), (RVRegister)(int)register, (RVRegister)(int)FrameBase, offset));
                _borrowedScratch[borrow] = (register, offset, true);
                _owner._text.ScratchBorrowed = true;
            }
            return bound;
        }

        private MachineRegister FindFreeScratch(ScratchRole role)
        {
            var floating = role >= ScratchRole.Floating0;
            var home = ScratchHome(role);
            if (IsUnboundAndFree(home))
                return home;
            foreach (var spare in floating ? SpareFloatingScratch : SpareGeneralScratch)
            {
                if (Array.IndexOf(_scratchRoles, spare) < 0)
                    return spare;
            }
            foreach (var register in floating ? ManagedFloatingScratch : ManagedGeneralScratch)
            {
                if (IsUnboundAndFree(register))
                    return register;
            }
            return BorrowScratch(floating);
        }

        private bool IsUnboundAndFree(MachineRegister register)
        {
            if (Array.IndexOf(_scratchRoles, register) >= 0)
                return false;
            if (SpareGeneralScratch.Contains(register) || SpareFloatingScratch.Contains(register))
                return true;
            return _allocation.IsScratchFree(register, _currentInstructionPosition);
        }

        private MachineRegister BorrowScratch(bool floating)
        {
            var frame = _allocation.Frame;
            var offset = frame.ScratchBorrowOffset + _borrowedScratch.Count * 16;
            if (frame.ScratchBorrowSize == 0 || offset + 16 > frame.ScratchBorrowOffset + frame.ScratchBorrowSize)
                throw new InvalidOperationException(
                    $"'{_functionLabel}' runs out of scratch registers at LIR position {_currentInstructionPosition}.");
            if (!FitsSignedImmediate(offset, 12))
                throw new InvalidOperationException(
                    $"'{_functionLabel}' cannot reach its scratch parking slot at LIR position {_currentInstructionPosition}.");

            var referenced = new HashSet<MachineRegister>();
            CollectInstructionRegisters(_currentInstruction!, referenced);
            foreach (var candidate in floating ? FloatingBorrowCandidates : GeneralBorrowCandidates)
            {
                if (Array.IndexOf(_scratchRoles, candidate) >= 0 || referenced.Contains(candidate))
                    continue;
                _borrowedScratch.Add((candidate, offset, false));
                return candidate;
            }

            throw new InvalidOperationException(
                $"'{_functionLabel}' has no register to borrow at LIR position {_currentInstructionPosition}.");
        }

        // Argument registers carry what a call is being handed, so only callee-saved ones are borrowed
        private static readonly MachineRegister[] GeneralBorrowCandidates =
        {
            MachineRegister.X9, MachineRegister.X18, MachineRegister.X19, MachineRegister.X20, MachineRegister.X21, MachineRegister.X22,
            MachineRegister.X23, MachineRegister.X24, MachineRegister.X25, MachineRegister.X26, MachineRegister.X27,
        };

        private static readonly MachineRegister[] FloatingBorrowCandidates =
        {
            MachineRegister.F8, MachineRegister.F9, MachineRegister.F18, MachineRegister.F19, MachineRegister.F20, MachineRegister.F21,
            MachineRegister.F22, MachineRegister.F23, MachineRegister.F24, MachineRegister.F25, MachineRegister.F26, MachineRegister.F27,
        };

        private RVInstrKind SpillStoreOpcode(MachineRegister register)
            => IsFloatRegister(register) ? FloatingStoreOpcode(_owner._machineTarget.HasD ? 8 : 4) : StoreOpcode(_owner._target.RegisterSize);

        private RVInstrKind SpillLoadOpcode(MachineRegister register)
            => IsFloatRegister(register) ? FloatingLoadOpcode(_owner._machineTarget.HasD ? 8 : 4) : LoadOpcode(_owner._target.RegisterSize, signed: true);

        private void CollectInstructionRegisters(LirInstruction instruction, HashSet<MachineRegister> registers)
        {
            void Add(LirVirtualRegister? register)
            {
                if (register is not null && _allocation.TryGetPhysicalRegister(register, out var physical))
                    registers.Add(physical);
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
                AddOperand(operand);
            if (instruction.Address is not null)
                AddAddress(instruction.Address);
            foreach (var copy in instruction.ParallelCopies)
            {
                Add(copy.Destination);
                AddOperand(copy.Source);
            }
        }

        // A borrowed register gets its value back before control leaves, which a branch reading it would lose
        private void RestoreBorrowedScratch(RVInstruction? leaving)
        {
            for (var i = _borrowedScratch.Count - 1; i >= 0; i--)
            {
                var (register, offset, saved) = _borrowedScratch[i];
                if (!saved)
                    continue;
                var encoded = (RVRegister)(int)register;
                if (leaving is RVInstruction transfer && (transfer.Rs1 == encoded || transfer.Rs2 == encoded))
                    throw new InvalidOperationException(
                        $"A branch at LIR position {_currentInstructionPosition} of '{_functionLabel}' reads a borrowed register.");
                EmitRaw(RVInstruction.I(SpillLoadOpcode(register), encoded, (RVRegister)(int)FrameBase, offset));
                _borrowedScratch[i] = (register, offset, false);
            }
            _owner._text.ScratchBorrowed = false;
        }

        private MachineRegister VecScratch0 => (MachineRegister)((int)MachineRegister.V0 + VectorRegisterCount - _vectorScratchGroups * _vectorScratchGroup);
        // Groups past the first exist only where the full set was reserved
        private MachineRegister VectorScratchAt(int index)
        {
            if (index >= _vectorScratchGroups)
                throw new InvalidOperationException($"Vector scratch group {index} was not reserved for '{_functionLabel}'.");
            return (MachineRegister)((int)VecScratch0 + index * _vectorScratchGroup);
        }

        /// <summary>Loads an operand, resolving the scratch group lazily so it is demanded only when used</summary>
        private MachineRegister LoadOperandOrVectorScratch(LirOperand operand, int scratchIndex)
        {
            if (operand.Kind == LirOperandKind.Register && operand.Register is not null)
            {
                var allocation = _allocation[operand.Register];
                if (!allocation.IsSpilled)
                    return allocation.PhysicalRegister;
            }

            return LoadOperand(operand, VectorScratchAt(scratchIndex));
        }

        public FunctionEmissionContext(
            RiscVCodeGenerator owner,
            LirFunction function,
            AllocationResult allocation,
            LSRAOptions allocationOptions,
            string functionLabel,
            IReadOnlyDictionary<LirBlock, string> labels,
            IReadOnlyDictionary<LirBlock, LirBlock> jumpOnlyBlocks,
            int vectorScratchGroups)
        {
            _owner = owner ?? throw new ArgumentNullException(nameof(owner));
            _function = function ?? throw new ArgumentNullException(nameof(function));
            _allocation = allocation ?? throw new ArgumentNullException(nameof(allocation));
            _allocationOptions = allocationOptions ?? throw new ArgumentNullException(nameof(allocationOptions));
            _vectorScratchGroup = MaxVectorGroupRegisters(function);
            _vectorScratchGroups = vectorScratchGroups;
            _functionLabel = functionLabel ?? string.Empty;
            _labels = labels ?? throw new ArgumentNullException(nameof(labels));
            _jumpOnlyBlocks = jumpOnlyBlocks;
            _hasCalls = function.Blocks.SelectMany(static b => b.Instructions).Any(i =>
                i.Kind == LirInstructionKind.InlineAssembly && (i.SourceStatement is not GimpleAsmStatement asmStatement || InlineAsmConstraints.MayCall(asmStatement, owner._target)) ||
                i.Kind == LirInstructionKind.Call && !i.IsTailCall && !IsRiscVVectorIntrinsicCall(i));
            _raSaveOffset = _hasCalls ? AlignUp(_allocation.Frame.FrameSize, _owner._target.PointerAlignment) : -1;
            _riscVVarArgsSaveAreaSize = ComputeRiscVVarArgsSaveAreaSize();
            var baseFrameSize = _allocation.Frame.FrameSize;
            if (_hasCalls)
                baseFrameSize = Math.Max(baseFrameSize, checked(_raSaveOffset + _owner._target.PointerSize));
            _totalFrameSize = AlignUp(checked(baseFrameSize + _riscVVarArgsSaveAreaSize), _allocation.Frame.FrameAlignment);
            _riscVVarArgsSaveAreaOffset = _riscVVarArgsSaveAreaSize == 0 ? -1 : checked(_totalFrameSize - _riscVVarArgsSaveAreaSize);
            _firstStackStep = ComputeFirstStackStep();
            _epilogueLabel = owner.CreateLocalLabel(functionLabel + "_epilogue");
        }

        private int ComputeFirstStackStep()
        {
            var lowest = _hasCalls ? _raSaveOffset : int.MaxValue;
            var highest = _raSaveOffset;
            foreach (var offset in _allocation.Frame.SavedRegisterOffsets.Values)
            {
                lowest = Math.Min(lowest, offset);
                highest = Math.Max(highest, offset);
            }

            if (highest < 0 || FitsSignedImmediate(highest, 12))
                return _totalFrameSize;

            var secondStep = lowest - lowest % _allocation.Frame.FrameAlignment;
            var firstStep = _totalFrameSize - secondStep;
            return FitsSignedImmediate(-firstStep, 12) ? firstStep : _totalFrameSize;
        }

        private MachineRegister FrameBase => _allocation.Frame.HasDynamicStack ? FramePointer : Sp;

        private void RecordUnwindInfo()
        {
            if (_owner._options.RecordUnwindInfo is null || !_hasCalls)
                return;
            var saved = ImmutableArray.CreateBuilder<(MachineRegister Register, int Offset, int Size)>();
            foreach (var pair in _allocation.Frame.SavedRegisterOffsets)
                saved.Add((pair.Key, pair.Value, RegisterSaveSize(pair.Key)));
            _owner._options.RecordUnwindInfo(new NativeUnwindInfo(
                _functionLabel, _totalFrameSize, _raSaveOffset,
                _allocation.Frame.HasDynamicStack ? _allocation.Frame.FrameBaseSaveOffset : -1,
                saved.ToImmutable()));
        }

        private void RecordUnwindStep(UnwindStepKind kind, MachineRegister register, int value = 0)
            => _owner._unwindFunction?.AddStep(kind, _owner._text.ByteLength, register, value);

        public void EmitPrologue()
        {
            RecordUnwindInfo();
            var secondStep = _totalFrameSize - _firstStackStep;
            AdjustPrologueStack(_firstStackStep);
            foreach (var pair in _allocation.Frame.SavedRegisterOffsets.OrderBy(static p => p.Value))
            {
                StoreRegister(pair.Key, Sp, pair.Value - secondStep, RegisterSaveSize(pair.Key));
                RecordUnwindStep(UnwindStepKind.Save, pair.Key, pair.Value - secondStep);
            }

            if (_hasCalls)
            {
                StoreRegister(Ra, Sp, _raSaveOffset - secondStep, _owner._target.PointerSize);
                RecordUnwindStep(UnwindStepKind.Save, Ra, _raSaveOffset - secondStep);
            }

            AdjustPrologueStack(secondStep);
            if (_allocation.Frame.HasDynamicStack)
            {
                StoreRegister(FramePointer, Sp, _allocation.Frame.FrameBaseSaveOffset, _owner._target.PointerSize);
                RecordUnwindStep(UnwindStepKind.Save, FramePointer, _allocation.Frame.FrameBaseSaveOffset);
                MoveRegister(FramePointer, Sp);
                RecordUnwindStep(UnwindStepKind.SetFrame, FramePointer);
            }
            if (_allocation.Frame.ScalableSlotCount != 0)
            {
                ScaleVectorBytes(GpScratch0, _allocation.Frame.ScalableSlotCount, GpScratch1);
                Emit(RVInstruction.R(RVInstrKind.Sub, ToRegister(Sp), ToRegister(Sp), ToRegister(GpScratch0)));
                AdjustStack(-_allocation.Frame.OutgoingArgumentAreaSize);
            }
            SaveIncomingVarArgsPointer();
            SaveIncomingHiddenReturnBuffer();
        }

        public void EmitBlocks()
        {
            _lowBits = _owner._scratchNeeds.LowBitsFor(_function);
            FindFusions();
            _currentInstructionPosition = 0;
            for (var blockIndex = 0; blockIndex < _function.Blocks.Length; blockIndex++)
            {
                if (blockIndex == _function.ColdBlockStart)
                    EmitSharedEpilogue();
                var block = _function.Blocks[blockIndex];
                if (_jumpOnlyBlocks.ContainsKey(block))
                {
                    _currentInstructionPosition += block.Instructions.Length * 2;
                    continue;
                }

                _fallthroughBlock = NextEmittedBlock(blockIndex);
                ClearIntegerRepresentationFacts();
                _currentBlock = block;
                _owner._text.DefineLabel(LabelOf(block));
                if (_owner._labelAddressBlocks.TryGetValue(block, out List<string>? addressLabels))
                {
                    foreach (string addressLabel in addressLabels)
                        _owner._text.DefineLabel(addressLabel);
                }
                foreach (var instruction in block.Instructions)
                {
                    _currentInstruction = instruction;
                    if (_fusedReaders.TryGetValue(instruction, out (LirInstruction Definition, OperandFusion Fusion) fused))
                        EmitFused(instruction, fused.Definition, fused.Fusion);
                    else if (!_fusedDefinitions.Contains(instruction))
                        EmitInstruction(instruction);
                    if (_placeholdersIssued)
                    {
                        RestoreBorrowedScratch(null);
                        _borrowedScratch.Clear();
                        Array.Fill(_scratchRoles, MachineRegister.Invalid);
                        _placeholdersIssued = false;
                    }
                    _currentInstruction = null;
                    _currentInstructionPosition += 2;
                }
            }
            _fallthroughBlock = null;
            EmitSharedEpilogue();
        }

        private void FindFusions()
        {
            var uses = new Dictionary<LirVirtualRegister, int>();
            foreach (LirBlock block in _function.Blocks)
            {
                foreach (LirInstruction instruction in block.Instructions)
                    LirFunctionBuilder.CountUses(instruction, uses);
            }

            var zeroTests = new Dictionary<LirVirtualRegister, int>();
            foreach (LirBlock block in _function.Blocks)
            {
                foreach (LirInstruction instruction in block.Instructions)
                {
                    if (ZeroTested(instruction) is LirVirtualRegister tested)
                        zeroTests[tested] = zeroTests.GetValueOrDefault(tested) + 1;
                }
            }

            foreach (LirBlock block in _function.Blocks)
            {
                for (var i = 1; i < block.Instructions.Length; i++)
                {
                    LirInstruction reader = block.Instructions[i];
                    if (_owner._scratchNeeds.FoldableDefinition(block.Instructions, i, out OperandFusion fusion) is not LirInstruction definition ||
                        _fusedReaders.ContainsKey(definition) || uses.GetValueOrDefault(definition.Result!) != 1 ||
                        !_allocation.TryGetAllocation(definition.Result!, out var allocation) || allocation.IsSpilled || _lowBits.ReadsZeroExtendedLoad(definition) ||
                        fusion == OperandFusion.BitTest && zeroTests.GetValueOrDefault(reader.Result!) != uses.GetValueOrDefault(reader.Result!))
                    {
                        continue;
                    }
                    _fusedReaders.Add(reader, (definition, fusion));
                    _fusedDefinitions.Add(definition);
                }
            }
        }

        // A masked bit read only by tests against zero reads the same as the bit brought down to bit 0
        private static LirVirtualRegister? ZeroTested(LirInstruction instruction)
        {
            ImmutableArray<LirOperand> operands = instruction.Operands;
            if (operands.Length == 0 || operands[0].Register is not LirVirtualRegister tested || !instruction.ParallelCopies.IsDefaultOrEmpty)
                return null;
            bool zeroTest = instruction.Kind switch
            {
                LirInstructionKind.Branch => operands.Length == 1 || operands.Length == 2 && instruction.Operator is "==" or "!=" && IsZeroOperand(operands[1]),
                LirInstructionKind.Binary => operands.Length == 2 && instruction.Operator is "==" or "!=" && IsZeroOperand(operands[1]),
                LirInstructionKind.Unary => instruction.Operator == "!",
                _ => false,
            };
            return zeroTest ? tested : null;
        }

        private static bool IsZeroOperand(LirOperand operand)
            => IsIntegerImmediate(operand) && ConvertIntegerConstant(operand.Immediate) == 0;

        private void EmitFused(LirInstruction reader, LirInstruction definition, OperandFusion fusion)
        {
            LirVirtualRegister result = reader.Result!;
            MachineRegister dst = GetWritableRegister(result, GpScratch0);
            ImmutableArray<LirOperand> sources = definition.Operands;
            LirOperand other = reader.Operands.Length == 2 ? reader.Operands[1 - ScratchNeeds.ReadingOperand(reader, definition.Result!)] : sources[0];
            switch (fusion)
            {
                case OperandFusion.BitSet:
                case OperandFusion.BitInvert:
                    Emit(RVInstruction.R(fusion == OperandFusion.BitSet ? RVInstrKind.Bset : RVInstrKind.Binv, ToRegister(dst),
                        ToRegister(LoadIntegerSourceOperand(other, GpScratch1)), ToRegister(LoadOperand(sources[1], GpScratch2))));
                    break;
                case OperandFusion.BitTest:
                    Emit(RVInstruction.R(RVInstrKind.Bext, ToRegister(dst), ToRegister(LoadIntegerSourceOperand(other, GpScratch1)), ToRegister(LoadOperand(sources[1], GpScratch2))));
                    break;
                case OperandFusion.BitExtract when IsIntegerImmediate(sources[1]):
                    EmitShiftImmediate(RVInstrKind.Bexti, dst, LoadOperand(sources[0], GpScratch1),
                        GetShiftImmediate(sources[1], _owner._target.Is64Bit && SizeOf(sources[0].Type) <= 4 ? 32 : _owner._target.RegisterSize * 8));
                    break;
                case OperandFusion.BitExtract:
                    Emit(RVInstruction.R(RVInstrKind.Bext, ToRegister(dst), ToRegister(LoadOperand(sources[0], GpScratch1)), ToRegister(LoadOperand(sources[1], GpScratch2))));
                    break;
                case OperandFusion.AndNot:
                case OperandFusion.OrNot:
                    Emit(RVInstruction.R(fusion == OperandFusion.AndNot ? RVInstrKind.Andn : RVInstrKind.Orn, ToRegister(dst),
                        ToRegister(LoadOperand(other, GpScratch1)), ToRegister(LoadOperand(sources[0], GpScratch2))));
                    break;
                case OperandFusion.XorNot:
                    Emit(RVInstruction.R(RVInstrKind.Xnor, ToRegister(dst), ToRegister(LoadOperand(sources[0], GpScratch1)), ToRegister(LoadOperand(sources[1], GpScratch2))));
                    break;
                case OperandFusion.ZeroExtendedShift:
                    EmitShiftImmediate(RVInstrKind.SlliUw, dst, LoadOperand(sources[0], GpScratch1), GetShiftImmediate(other, 64));
                    break;
                case OperandFusion.ZeroExtendedAdd:
                    Emit(RVInstruction.R(RVInstrKind.AddUw, ToRegister(dst), ToRegister(LoadOperand(sources[0], GpScratch1)), ToRegister(LoadOperand(other, GpScratch2))));
                    break;
                case OperandFusion.ZeroExtendedIndex:
                    EmitAddScaledIndex(dst, LoadOperand(other, GpScratch1), sources[0], PointerScale(other.Type), GpScratch2, GpScratch3);
                    break;
                default:
                    throw Unsupported(reader, $"Unknown operand fusion {fusion}.");
            }
            NormalizeResultRegister(dst, result);
            StoreWritableRegisterIfSpilled(result, dst);
        }

        // Zicond turns a conditional expression into two masked moves and an or, with no branch at all
        private void EmitSelect(LirInstruction instruction)
        {
            LirVirtualRegister result = instruction.Result ?? throw Unsupported(instruction, "Select has no result.");
            LirOperand whenTrue = instruction.Operands[2];
            LirOperand whenFalse = instruction.Operands[3];
            MachineRegister destination;
            if (TryGetMinMaxOpcode(instruction, out RVInstrKind minMax))
            {
                destination = GetWritableRegister(result, GpScratch0);
                MachineRegister left = LoadIntegerSourceOperand(instruction.Operands[0], GpScratch1);
                MachineRegister right = LoadIntegerSourceOperand(instruction.Operands[1], GpScratch2);
                Emit(RVInstruction.R(minMax, ToRegister(destination), ToRegister(left), ToRegister(right)));
            }
            else if (IsTruthSelect(whenTrue, whenFalse, out bool truthInverted))
            {
                MachineRegister condition = EmitSelectCondition(instruction, out bool inverted, out bool boolean);
                destination = GetWritableRegister(result, GpScratch0);
                bool flip = inverted != truthInverted;
                if (boolean)
                    EmitImm(flip ? RVInstrKind.Xori : RVInstrKind.Addi, destination, condition, flip ? 1 : 0);
                else if (flip)
                    EmitImm(RVInstrKind.Sltiu, destination, condition, 1);
                else
                    Emit(RVInstruction.R(RVInstrKind.Sltu, ToRegister(destination), RVRegister.X0, ToRegister(condition)));
                SetIntegerRepresentation(destination, IntegerRepresentationFact.ZeroExtended(1));
            }
            else
            {
                MachineRegister condition = EmitSelectCondition(instruction, out bool inverted, out _);
                destination = GetWritableRegister(result, GpScratch0);

                LirOperand whenSet = inverted ? whenFalse : whenTrue;
                LirOperand whenClear = inverted ? whenTrue : whenFalse;
                IntegerRepresentationFact required = CanonicalIntegerRepresentation(result.Type);
                bool canonical;
                if (IsZeroIntegerImmediate(whenClear))
                {
                    MachineRegister value = LoadOperand(whenSet, GpScratch1);
                    canonical = IntegerRepresentationSatisfies(KnownIntegerRepresentation(value, whenSet.Type), required);
                    Emit(RVInstruction.R(RVInstrKind.CzeroEqz, ToRegister(destination), ToRegister(value), ToRegister(condition)));
                }
                else if (IsZeroIntegerImmediate(whenSet))
                {
                    MachineRegister value = LoadOperand(whenClear, GpScratch2);
                    canonical = IntegerRepresentationSatisfies(KnownIntegerRepresentation(value, whenClear.Type), required);
                    Emit(RVInstruction.R(RVInstrKind.CzeroNez, ToRegister(destination), ToRegister(value), ToRegister(condition)));
                }
                else
                {
                    MachineRegister setValue = LoadOperand(whenSet, GpScratch1);
                    canonical = IntegerRepresentationSatisfies(KnownIntegerRepresentation(setValue, whenSet.Type), required);
                    Emit(RVInstruction.R(RVInstrKind.CzeroEqz, ToRegister(GpScratch1), ToRegister(setValue), ToRegister(condition)));
                    MachineRegister clearValue = LoadOperand(whenClear, GpScratch2);
                    canonical &= IntegerRepresentationSatisfies(KnownIntegerRepresentation(clearValue, whenClear.Type), required);
                    Emit(RVInstruction.R(RVInstrKind.CzeroNez, ToRegister(GpScratch2), ToRegister(clearValue), ToRegister(condition)));
                    Emit(RVInstruction.R(RVInstrKind.Or, ToRegister(destination), ToRegister(GpScratch1), ToRegister(GpScratch2)));
                }
                SetIntegerRepresentation(destination, canonical ? required : IntegerRepresentationFact.Unknown);
            }

            NormalizeIntegerRegister(destination, result.Type);
            StoreWritableRegisterIfSpilled(result, destination);
        }

        private bool TryGetMinMaxOpcode(LirInstruction select, out RVInstrKind opcode)
        {
            opcode = default;
            if (!_owner._machineTarget.HasB || select.Operator is not ("<" or "<=" or ">" or ">="))
                return false;

            LirOperand left = select.Operands[0];
            LirOperand right = select.Operands[1];
            if ((!IsIntegerLike(left.Type) && !IsPointerLike(left.Type)) || SizeOf(left.Type) > _owner._target.RegisterSize ||
                (!IsIntegerLike(right.Type) && !IsPointerLike(right.Type)) || SizeOf(right.Type) > _owner._target.RegisterSize)
                return false;

            bool takesLeft;
            if (SameOperand(select.Operands[2], left) && SameOperand(select.Operands[3], right))
                takesLeft = true;
            else if (SameOperand(select.Operands[2], right) && SameOperand(select.Operands[3], left))
                takesLeft = false;
            else
                return false;

            bool minimum = (select.Operator is "<" or "<=") == takesLeft;
            bool signed = IsSignedIntegerType(left.Type) || IsSignedIntegerType(right.Type);
            opcode = minimum ? (signed ? RVInstrKind.Min : RVInstrKind.Minu) : (signed ? RVInstrKind.Max : RVInstrKind.Maxu);
            return true;
        }

        private bool IsTruthSelect(LirOperand whenTrue, LirOperand whenFalse, out bool inverted)
        {
            inverted = IsImmediateValue(whenTrue, 0) && IsImmediateValue(whenFalse, 1);
            return inverted || IsImmediateValue(whenTrue, 1) && IsImmediateValue(whenFalse, 0);
        }

        private bool IsImmediateValue(LirOperand operand, long value)
            => IsIntegerImmediate(operand) && CanonicalImmediate(operand) == value;

        private bool SameOperand(LirOperand left, LirOperand right)
            => left.Kind == LirOperandKind.Register
                ? right.Kind == LirOperandKind.Register && ReferenceEquals(left.Register, right.Register)
                : IsIntegerImmediate(left) && IsIntegerImmediate(right) && CanonicalImmediate(left) == CanonicalImmediate(right);

        // czero reads the whole register, so the condition only has to be zero or non-zero, and it may come inverted
        private MachineRegister EmitSelectCondition(LirInstruction branch, out bool inverted, out bool boolean)
        {
            inverted = false;
            boolean = false;
            LirOperand leftOperand = branch.Operands[0];
            LirOperand rightOperand = branch.Operands[1];
            bool signed = IsSignedIntegerType(leftOperand.Type) || IsSignedIntegerType(rightOperand.Type);
            if (branch.Operator is "==" or "!=")
            {
                inverted = branch.Operator == "==";
                if (IsZeroIntegerImmediate(rightOperand))
                    return LoadIntegerSourceOperand(leftOperand, GpScratch3);
                MachineRegister difference = LoadIntegerSourceOperand(leftOperand, GpScratch1);
                if (IsIntegerImmediate(rightOperand) && TryGetCanonicalImmediate12(rightOperand, out int equality))
                    EmitImm(RVInstrKind.Xori, GpScratch3, difference, equality);
                else
                    Emit(RVInstruction.R(RVInstrKind.Xor, ToRegister(GpScratch3), ToRegister(difference), ToRegister(LoadIntegerSourceOperand(rightOperand, GpScratch2))));
                return GpScratch3;
            }

            boolean = true;
            MachineRegister left = LoadIntegerSourceOperand(leftOperand, GpScratch1);
            RVInstrKind lessThan = signed ? RVInstrKind.Slti : RVInstrKind.Sltiu;
            if (branch.Operator is "<" or ">=")
            {
                inverted = branch.Operator == ">=";
                if (IsIntegerImmediate(rightOperand) && TryGetCanonicalImmediate12(rightOperand, out int bound))
                    EmitImm(lessThan, GpScratch3, left, bound);
                else
                    EmitLessThan(GpScratch3, left, LoadIntegerSourceOperand(rightOperand, GpScratch2), signed);
                return GpScratch3;
            }

            inverted = branch.Operator == "<=";
            if (IsIntegerImmediate(rightOperand) && TryGetCanonicalImmediate12(rightOperand, out int limit) &&
                TryGetComparisonSuccessorImmediate(limit, signed, out int successor))
            {
                EmitImm(lessThan, GpScratch3, left, successor);
                inverted = !inverted;
            }
            else
            {
                EmitLessThan(GpScratch3, LoadIntegerSourceOperand(rightOperand, GpScratch2), left, signed);
            }

            return GpScratch3;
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

        public void EmitTrap()
            => Emit(new RVInstruction(RVInstrKind.Ebreak));

        private int ComputeRiscVVarArgsSaveAreaSize()
        {
            if (!_allocation.Frame.HasVarArgsPointer || !_owner._target.IsRiscV || _function.Symbol?.FunctionType?.IsVariadic != true)
                return 0;

            var cursor = ComputeNamedArgumentCursor();
            var integerRegisters = TargetRegisterInfo.IntegerArgumentRegisters(_owner._target);
            var remainingRegisters = Math.Max(0, integerRegisters.Length - cursor.Integer);
            return checked(remainingRegisters * _allocationOptions.StackArgumentSlotSize);
        }

        private AbiCursor ComputeNamedArgumentCursor()
        {
            var cursor = new AbiCursor();
            if (_allocation.Frame.HasHiddenReturnBuffer)
                _ = CAbi.AssignHiddenReturnBufferLocation(_owner._target, ref cursor, _allocationOptions.StackArgumentSlotSize);
            var functionType = _function.Symbol?.FunctionType;
            if (functionType is not null)
            {
                foreach (var parameter in functionType.Parameters)
                {
                    var value = CAbi.ClassifyValue(_owner._target, parameter.Type, isReturn: false, isVariadicUnnamedArgument: false);
                    _ = CAbi.AssignArgumentLocation(value, ref cursor, _allocationOptions.StackArgumentSlotSize);
                }
            }
            return cursor;
        }

        private void SaveIncomingVarArgsPointer()
        {
            if (!_allocation.Frame.HasVarArgsPointer)
                return;

            var cursor = ComputeNamedArgumentCursor();
            if (_riscVVarArgsSaveAreaOffset >= 0)
            {
                var integerRegisters = TargetRegisterInfo.IntegerArgumentRegisters(_owner._target);
                for (var register = cursor.Integer; register < integerRegisters.Length; register++)
                    StoreRegister(integerRegisters[register], FrameBase, checked(_riscVVarArgsSaveAreaOffset + (register - cursor.Integer) * _allocationOptions.StackArgumentSlotSize), _owner._target.PointerSize);
                AddImmediate(GpScratch0, FrameBase, _riscVVarArgsSaveAreaOffset);
            }
            else
            {
                AddImmediate(GpScratch0, FrameBase, IncomingStackOffset(cursor.Stack * _allocationOptions.StackArgumentSlotSize));
            }
            StoreRegister(GpScratch0, FrameBase, _allocation.Frame.VarArgsPointerOffset, _owner._target.PointerSize);
        }

        private void SaveIncomingHiddenReturnBuffer()
        {
            var returnType = _function.Symbol?.FunctionType?.ReturnType;
            if (!returnType.HasValue || !CAbi.RequiresHiddenReturnBuffer(_owner._target, returnType.Value))
                return;

            var cursor = new AbiCursor();
            var location = CAbi.AssignHiddenReturnBufferLocation(_owner._target, ref cursor, _allocationOptions.StackArgumentSlotSize);
            if (!_allocation.Frame.HasHiddenReturnBuffer)
                return;

            if (location.Kind == AbiLocationKind.Register)
            {
                StoreRegister(location.Register, FrameBase, _allocation.Frame.HiddenReturnBufferOffset, _owner._target.PointerSize);
                return;
            }

            if (location.Kind == AbiLocationKind.Stack)
            {
                LoadFromMemory(GpScratch0, FrameBase, IncomingStackOffset(location.StackByteOffset(_allocationOptions.StackArgumentSlotSize)), _owner._target.PointerSize, signed: false);
                StoreRegister(GpScratch0, FrameBase, _allocation.Frame.HiddenReturnBufferOffset, _owner._target.PointerSize);
            }
        }

        private void EmitInstruction(LirInstruction instruction)
        {
            switch (instruction.Kind)
            {
                case LirInstructionKind.Nop:
                    EmitNop();
                    break;
                case LirInstructionKind.Parameter:
                    EmitParameter(instruction);
                    break;
                case LirInstructionKind.Copy:
                case LirInstructionKind.Constant:
                    EmitCopyLike(instruction);
                    break;
                case LirInstructionKind.Cast:
                case LirInstructionKind.Convert:
                    EmitConvert(instruction);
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
                    EmitMultiplyAdd(instruction);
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
                    EmitCall(instruction);
                    break;
                case LirInstructionKind.VaStart:
                    EmitVaStart(instruction);
                    break;
                case LirInstructionKind.VaArg:
                    EmitVaArg(instruction);
                    break;
                case LirInstructionKind.StackAllocate:
                    {
                        var bytes = LoadOperand(instruction.Operands[0], GpScratch0);
                        EmitImm(RVInstrKind.Addi, GpScratch0, bytes, 15);
                        EmitImm(RVInstrKind.Andi, GpScratch0, GpScratch0, -16);
                        Emit(RVInstruction.R(RVInstrKind.Sub, ToRegister(Sp), ToRegister(Sp), ToRegister(GpScratch0)));
                        var destination = GetWritableRegister(instruction.Result!, GpScratch0);
                        AddImmediate(destination, Sp, _allocation.Frame.OutgoingArgumentAreaSize);
                        StoreWritableRegisterIfSpilled(instruction.Result!, destination);
                        break;
                    }
                case LirInstructionKind.StackSave:
                    {
                        var destination = GetWritableRegister(instruction.Result!, GpScratch0);
                        MoveRegister(destination, Sp);
                        StoreWritableRegisterIfSpilled(instruction.Result!, destination);
                        break;
                    }
                case LirInstructionKind.StackRestore:
                    MoveRegister(Sp, LoadOperand(instruction.Operands[0], GpScratch0));
                    break;
                case LirInstructionKind.InlineAssembly:
                    EmitInlineAssembly(instruction);
                    break;
                case LirInstructionKind.Jump:
                    if (!IsFallthroughTarget(instruction.Target))
                        EmitJump(LabelOf(instruction.Target));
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
                    Emit(RVInstruction.I(RVInstrKind.Jalr, RVRegister.X0, ToRegister(LoadOperand(instruction.Operands[0], GpScratch0)), 0));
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
                    break;
                case LirInstructionKind.LandingPad:
                    EmitLandingPad(instruction);
                    break;
                default:
                    throw Unsupported(instruction, $"Unsupported LIR instruction kind: {instruction.Kind}.");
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
            var outputBindings = new List<RiscVAsmRegisterBinding>();
            var inputBindings = new List<RiscVAsmRegisterBinding>();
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
                    formatted = new InlineAsmFormattedOperand(output.Name, modifier => FormatRiscVAsmMemoryOperand(operand));
                }
                else
                {
                    if (copyIndex >= instruction.ParallelCopies.Length)
                        throw Unsupported(instruction, "Inline assembly output register is missing from LIR.");
                    var destination = instruction.ParallelCopies[copyIndex++].Destination;
                    var binding = new RiscVAsmRegisterBinding(output, destination, null, AssignedRiscVAsmRegister(assigned.Outputs, index));
                    outputBindings.Add(binding);
                    formatted = new InlineAsmFormattedOperand(
                        output.Name,
                        modifier => RVRegisters.Format(ToAnyRegister(binding.Register)));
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
                    formatted = new InlineAsmFormattedOperand(input.Name, modifier => FormatRiscVAsmMemoryOperand(value));
                }
                else if (storage == InlineAsmOperandStorage.Immediate)
                {
                    formatted = new InlineAsmFormattedOperand(input.Name, modifier => FormatRiscVAsmImmediate(value));
                }
                else
                {
                    var binding = new RiscVAsmRegisterBinding(input, null, value, AssignedRiscVAsmRegister(assigned.Inputs, index));
                    inputBindings.Add(binding);
                    formatted = new InlineAsmFormattedOperand(
                        input.Name,
                        modifier => RVRegisters.Format(ToAnyRegister(binding.Register)));
                }
                AddAsmOperand(operands, namedOperands, formatted);
            }

            foreach (var label in asmStatement.GotoLabels)
            {
                if (operandIndex >= instruction.Operands.Length
                    || instruction.Operands[operandIndex].Kind != LirOperandKind.Label
                    || instruction.Operands[operandIndex].Label is null)
                    throw Unsupported(instruction, "Inline assembly goto label is missing from LIR.");

                var text = LabelOf(instruction.Operands[operandIndex++].Label!);
                if (label.Symbol is not null && !namedLabels.ContainsKey(label.Symbol.Name))
                    namedLabels.Add(label.Symbol.Name, labels.Count);
                if (!namedLabels.ContainsKey(label.Name))
                    namedLabels.Add(label.Name, labels.Count);
                labels.Add(text);
            }

            var unavailable = GetRiscVAsmUnavailableRegisters(asmStatement, outputBindings, inputBindings, instruction);
            ResolveRiscVAsmMatchingOperands(outputBindings, inputBindings, instruction);
            AllocateRiscVAsmRegisters(outputBindings, inputBindings, unavailable, instruction);
            EmitRiscVAsmInputMoves(outputBindings, inputBindings, instruction);

            var expanded = InlineAsmTemplateExpander.Expand(
                asmStatement.Text,
                operands,
                namedOperands,
                labels,
                namedLabels,
                _owner.CreateLocalLabel(_functionLabel + "_asm_id"));
            EmitInlineAssemblyText(instruction, expanded);

            EmitRiscVAsmOutputMoves(outputBindings);

            if (asmStatement.IsGoto && instruction.Target is not null && !IsFallthroughTarget(instruction.Target))
                EmitJump(LabelOf(instruction.Target));
        }

        private void AddAsmOperand(List<InlineAsmFormattedOperand> operands, Dictionary<string, int> namedOperands, InlineAsmFormattedOperand operand)
        {
            if (operand.Name is not null && !namedOperands.ContainsKey(operand.Name))
                namedOperands.Add(operand.Name, operands.Count);
            operands.Add(operand);
        }

        private void ResolveRiscVAsmMatchingOperands(
            IReadOnlyList<RiscVAsmRegisterBinding> outputs,
            IReadOnlyList<RiscVAsmRegisterBinding> inputs,
            LirInstruction instruction)
        {
            var namedOutputs = new Dictionary<string, RiscVAsmRegisterBinding>(StringComparer.Ordinal);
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

                RiscVAsmRegisterBinding? output = null;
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
                if (RiscVAsmRegisterClass(input.Type) != RiscVAsmRegisterClass(output.Type))
                    throw Unsupported(instruction, "Inline assembly matching operands use incompatible register classes.");

                input.MatchingOutput = output;
            }
        }

        private HashSet<MachineRegister> GetRiscVAsmUnavailableRegisters(
            GimpleAsmStatement asmStatement,
            IReadOnlyList<RiscVAsmRegisterBinding> outputs,
            IReadOnlyList<RiscVAsmRegisterBinding> inputs,
            LirInstruction instruction)
        {
            var result = new HashSet<MachineRegister>();
            foreach (var clobber in asmStatement.Clobbers)
            {
                if (clobber == "memory" ||
                    clobber == "cc" ||
                    clobber == "redzone")
                {
                    continue;
                }

                if (!TryParseRiscVAsmRegister(clobber, out var register))
                    throw Unsupported(instruction, $"Invalid or unsupported RISC-V inline assembly clobber '{clobber}'.");
                result.Add(register);
            }

            // A hard-coded register in the template is unavailable to a generic operand unless
            // that register is itself named by an explicit operand constraint. This mirrors the
            // LSRA's conservative template scan and prevents a generic operand from silently
            // aliasing a scratch register used directly by the template.
            var explicitOperands = new HashSet<MachineRegister>();
            foreach (var binding in outputs.Concat(inputs))
            {
                var fixedRegister = TryGetRiscVConstraintRegister(binding.Operand.Constraint, binding.Type);
                if (fixedRegister.HasValue)
                    explicitOperands.Add(fixedRegister.Value);
            }

            foreach (var register in RiscVAsmTemplateRegisters(asmStatement.Text))
            {
                if (!explicitOperands.Contains(register))
                    result.Add(register);
            }

            return result;
        }

        private IEnumerable<MachineRegister> RiscVAsmTemplateRegisters(string text)
        {
            if (string.IsNullOrEmpty(text))
                yield break;

            var start = -1;
            for (var i = 0; i <= text.Length; i++)
            {
                var isIdentifier = i < text.Length && (char.IsLetterOrDigit(text[i]) || text[i] == '_');
                if (isIdentifier)
                {
                    if (start < 0)
                        start = i;
                    continue;
                }

                if (start < 0)
                    continue;

                var token = text.Substring(start, i - start);
                if (TryParseRiscVAsmRegister(token, out var register))
                    yield return register;
                start = -1;
            }
        }

        private bool TryParseRiscVAsmRegister(string text, out MachineRegister register)
        {
            foreach (var registerClass in new[]
            {
                LirRegisterClass.General,
                LirRegisterClass.Address,
                LirRegisterClass.Floating,
                LirRegisterClass.Vector,
            })
            {
                if (TargetRegisterInfo.TryParseExplicitRegister(_owner._target, text, registerClass, out register))
                    return true;
            }

            register = MachineRegister.Invalid;
            return false;
        }

        private void AllocateRiscVAsmRegisters(
            IReadOnlyList<RiscVAsmRegisterBinding> outputs,
            IReadOnlyList<RiscVAsmRegisterBinding> inputs,
            HashSet<MachineRegister> unavailable,
            LirInstruction instruction)
        {
            var used = new HashSet<MachineRegister>();

            foreach (var output in outputs)
            {
                var fixedRegister = TryGetRiscVConstraintRegister(output.Operand.Constraint, output.Type);
                if (!fixedRegister.HasValue)
                    continue;
                AssignRiscVAsmRegister(output, fixedRegister.Value, used, unavailable, instruction, "output");
            }

            foreach (var input in inputs)
            {
                if (input.MatchingOutput is not null)
                    continue;
                var fixedRegister = TryGetRiscVConstraintRegister(input.Operand.Constraint, input.Type);
                if (!fixedRegister.HasValue)
                    continue;
                AssignRiscVAsmRegister(input, fixedRegister.Value, used, unavailable, instruction, "input");
            }

            foreach (var output in outputs)
            {
                if (output.Register == MachineRegister.Invalid)
                    AssignRiscVAsmRegister(output, RequireAssignedRiscVAsmRegister(output, instruction), used, unavailable, instruction, "output");
            }

            foreach (var input in inputs)
            {
                if (input.MatchingOutput is null)
                    continue;
                input.Register = input.MatchingOutput.Register;
            }

            foreach (var input in inputs)
            {
                if (input.Register != MachineRegister.Invalid)
                    continue;
                MachineRegister register = RequireAssignedRiscVAsmRegister(input, instruction);
                if (inputs.Any(other => other.MatchingOutput is null && other.Register == register && SameRiscVAsmInputValue(other.Input, input.Input!)))
                    input.Register = register;
                else
                    AssignRiscVAsmRegister(input, register, used, unavailable, instruction, "input");
            }
        }

        private static MachineRegister AssignedRiscVAsmRegister(ImmutableArray<MachineRegister> registers, int index)
            => index < registers.Length ? registers[index] : MachineRegister.Invalid;

        private MachineRegister RequireAssignedRiscVAsmRegister(RiscVAsmRegisterBinding binding, LirInstruction instruction)
        {
            if (InlineAsmConstraints.HasExplicitRegister(binding.Operand.Constraint))
                throw Unsupported(instruction, $"Invalid or unsupported RISC-V explicit register constraint '{binding.Operand.Constraint}'.");
            if (binding.Assigned == MachineRegister.Invalid)
                throw Unsupported(instruction, $"Cannot satisfy RISC-V inline assembly constraint '{binding.Operand.Constraint}'.");
            return binding.Assigned;
        }

        private void AssignRiscVAsmRegister(
            RiscVAsmRegisterBinding binding,
            MachineRegister register,
            HashSet<MachineRegister> used,
            HashSet<MachineRegister> unavailable,
            LirInstruction instruction,
            string kind)
        {
            if (unavailable.Contains(register))
                throw Unsupported(instruction, $"RISC-V inline assembly {kind} register {RVRegisters.Format(ToAnyRegister(register))} is clobbered or used directly by the template.");
            if (!used.Add(register))
                throw Unsupported(instruction, $"RISC-V inline assembly operands require incompatible values in {RVRegisters.Format(ToAnyRegister(register))}.");
            binding.Register = register;
        }

        private LirRegisterClass RiscVAsmRegisterClass(QualifiedType type)
        {
            var registerClass = CAbi.PreferredLirRegisterClass(_owner._target, type);
            return registerClass == LirRegisterClass.Address ? LirRegisterClass.General : registerClass;
        }

        private void EmitRiscVAsmInputMoves(
            IReadOnlyList<RiscVAsmRegisterBinding> outputs,
            IReadOnlyList<RiscVAsmRegisterBinding> inputs,
            LirInstruction instruction)
        {
            var moves = new List<RiscVAsmInputMove>();
            foreach (var output in outputs)
            {
                if (output.Operand.IsReadWrite && output.Output is not null)
                    AddRiscVAsmInputMove(moves, output.Register, LirOperand.ForRegister(output.Output), output.Type, instruction);
            }
            foreach (var input in inputs)
            {
                if (input.Input is not null)
                    AddRiscVAsmInputMove(moves, input.Register, input.Input, input.Type, instruction);
            }
            EmitRiscVAsmParallelInputMoves(moves, instruction);
        }

        private void AddRiscVAsmInputMove(
            List<RiscVAsmInputMove> moves,
            MachineRegister destination,
            LirOperand source,
            QualifiedType type,
            LirInstruction instruction)
        {
            foreach (var existing in moves)
            {
                if (existing.Destination != destination)
                    continue;
                if (SameRiscVAsmInputValue(existing.SourceOperand, source))
                    return;
                throw Unsupported(instruction, $"Inline assembly requires multiple values in {RVRegisters.Format(ToAnyRegister(destination))}.");
            }

            moves.Add(new RiscVAsmInputMove(destination, source, type));
        }

        private static bool SameRiscVAsmInputValue(LirOperand? left, LirOperand right)
        {
            if (left is null || left.Kind != right.Kind)
                return false;
            if (left.Kind == LirOperandKind.Register)
                return ReferenceEquals(left.Register, right.Register);
            if (left.Kind == LirOperandKind.Immediate)
                return Equals(left.Immediate, right.Immediate) && left.Type.Equals(right.Type);
            return ReferenceEquals(left, right);
        }

        private void EmitRiscVAsmParallelInputMoves(List<RiscVAsmInputMove> moves, LirInstruction instruction)
        {
            foreach (var move in moves)
            {
                if (move.SourceOperand is not null && TryGetPhysicalRegister(move.SourceOperand, out var sourceRegister))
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
                    var isSource = moves.Any(other => other.HasRegisterSource && other.SourceRegister == destination);
                    if (isSource)
                        continue;

                    EmitRiscVAsmInputMove(moves[i], instruction);
                    moves.RemoveAt(i);
                    emitted = true;
                    break;
                }
                if (!emitted)
                    throw InlineAssemblyMoveCycle();
            }
        }

        private Exception InlineAssemblyMoveCycle()
            => new InvalidOperationException($"Inline assembly operand moves in '{_functionLabel}' form a cycle at LIR position {_currentInstructionPosition}.");

        private void EmitRiscVAsmInputMove(RiscVAsmInputMove move, LirInstruction instruction)
        {
            if (move.HasRegisterSource)
            {
                MoveRegister(move.Destination, move.SourceRegister, VectorGroupOf(move.Type));
                return;
            }
            if (move.SourceOperand is null)
                throw Unsupported(instruction, "RISC-V inline assembly input move has no source.");
            LoadOperandIntoAs(move.SourceOperand, move.Destination, move.Type, instruction);
        }

        private void EmitRiscVAsmOutputMoves(IReadOnlyList<RiscVAsmRegisterBinding> outputs)
        {
            var moves = new List<RiscVAsmRegisterMove>();
            foreach (var output in outputs)
            {
                if (output.Output is null)
                    continue;

                NormalizeScalarRegister(output.Register, output.Type);
                if (!TryGetPhysicalRegister(output.Output, out var destination))
                {
                    StoreWritableRegisterIfSpilled(output.Output, output.Register);
                    continue;
                }
                if (destination != output.Register)
                    moves.Add(new RiscVAsmRegisterMove(destination, output.Register, output.Type));
            }

            EmitRiscVAsmParallelRegisterMoves(moves);
        }

        private void EmitRiscVAsmParallelRegisterMoves(List<RiscVAsmRegisterMove> moves)
        {
            while (moves.Count != 0)
            {
                var emitted = false;
                for (var i = 0; i < moves.Count; i++)
                {
                    var destination = moves[i].Destination;
                    if (moves.Any(move => move.Source == destination))
                        continue;
                    MoveRegister(destination, moves[i].Source, VectorGroupOf(moves[i].Type));
                    moves.RemoveAt(i);
                    emitted = true;
                    break;
                }
                if (!emitted)
                    throw InlineAssemblyMoveCycle();
            }
        }

        private MachineRegister? TryGetRiscVConstraintRegister(string constraint, QualifiedType type)
        {
            var explicitRegister = InlineAsmConstraints.ExplicitRegisterName(constraint);
            if (explicitRegister is null)
                return null;

            var registerClass = CAbi.PreferredLirRegisterClass(_owner._target, type);
            if (TargetRegisterInfo.TryParseExplicitRegister(_owner._target, explicitRegister, registerClass, out var register))
                return register;
            return null;
        }

        private string FormatRiscVAsmMemoryOperand(LirOperand operand)
        {
            if (operand.Kind == LirOperandKind.Address && operand.Address is not null)
            {
                var address = BuildAddress(operand.Address, GpScratch0, GpScratch1);
                return $"{address.Offset}({RVRegisters.Format(ToRegister(address.BaseRegister))})";
            }

            var register = LoadOperand(operand, GpScratch0);
            return $"0({RVRegisters.Format(ToRegister(register))})";
        }

        private string FormatRiscVAsmImmediate(LirOperand operand)
        {
            switch (operand.Kind)
            {
                case LirOperandKind.Immediate:
                    return ConvertIntegerConstant(operand.Immediate).ToString(CultureInfo.InvariantCulture);
                case LirOperandKind.Symbol when operand.Symbol is not null:
                    return _owner.GetSymbolLabel(operand.Symbol);
                default:
                    return RVRegisters.Format(ToAnyRegister(LoadOperand(operand, GpScratch1)));
            }
        }

        private sealed class RiscVAsmRegisterBinding
        {
            public GimpleAsmOperand Operand { get; }
            public LirVirtualRegister? Output { get; }
            public LirOperand? Input { get; }
            public QualifiedType Type => Output?.Type ?? Input!.Type;
            public RiscVAsmRegisterBinding? MatchingOutput { get; set; }
            public MachineRegister Register { get; set; }
            public MachineRegister Assigned { get; }

            public RiscVAsmRegisterBinding(GimpleAsmOperand operand, LirVirtualRegister? output, LirOperand? input, MachineRegister assigned)
            {
                Operand = operand ?? throw new ArgumentNullException(nameof(operand));
                Output = output;
                Input = input;
                Register = MachineRegister.Invalid;
                Assigned = assigned;
            }
        }

        private sealed class RiscVAsmInputMove
        {
            public MachineRegister Destination { get; }
            public LirOperand? SourceOperand { get; set; }
            public MachineRegister SourceRegister { get; set; }
            public QualifiedType Type { get; }
            public bool HasRegisterSource => SourceRegister != MachineRegister.Invalid;

            public RiscVAsmInputMove(MachineRegister destination, LirOperand sourceOperand, QualifiedType type)
            {
                Destination = destination;
                SourceOperand = sourceOperand ?? throw new ArgumentNullException(nameof(sourceOperand));
                SourceRegister = MachineRegister.Invalid;
                Type = type;
            }
        }

        private readonly struct RiscVAsmRegisterMove
        {
            public MachineRegister Destination { get; }
            public MachineRegister Source { get; }
            public QualifiedType Type { get; }

            public RiscVAsmRegisterMove(MachineRegister destination, MachineRegister source, QualifiedType type)
            {
                Destination = destination;
                Source = source;
                Type = type;
            }
        }

        private void EmitInlineAssemblyText(LirInstruction instruction, string text)
        {
            try
            {
                _owner._text.EmitAssembly(text, _owner.CreateLocalLabel(_functionLabel + "_asm"), _owner._machineTarget);
                ClearIntegerRepresentationFacts();
            }
            catch (Exception ex) when (ex is FormatException or ArgumentException or InvalidOperationException)
            {
                throw Unsupported(instruction, $"Invalid RISC-V inline assembly: {ex.Message}");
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
                _ = CAbi.AssignHiddenReturnBufferLocation(_owner._target, ref cursor, _allocationOptions.StackArgumentSlotSize);

            for (var i = 0; i < parameterIndex; i++)
            {
                var precedingParameter = functionType.Parameters[i];
                var precedingValue = CAbi.ClassifyValue(_owner._target, precedingParameter.Type, isReturn: false, isVariadicUnnamedArgument: false);
                _ = CAbi.AssignArgumentLocation(precedingValue, ref cursor, _allocationOptions.StackArgumentSlotSize);
            }

            var type = functionType.Parameters[parameterIndex].Type;
            var value = CAbi.ClassifyValue(_owner._target, type, isReturn: false, isVariadicUnnamedArgument: false);

            if (instruction.Operands.Length == 1 && instruction.Operands[0].Immediate is int segmentIndex)
            {
                var partLocation = CAbi.AssignParameterSegmentLocation(value, segmentIndex, ref cursor, _allocationOptions.StackArgumentSlotSize);
                var part = GetWritableRegister(instruction.Result, PreferredScratch(instruction.Result.Type, GpScratch0, FpScratch0, VecScratch0));
                if (partLocation.Kind == AbiLocationKind.Register)
                    MoveRegister(part, partLocation.Register);
                else if (partLocation.Kind == AbiLocationKind.Stack)
                    LoadFromMemory(part, FrameBase, IncomingStackOffset(partLocation.StackByteOffset(_allocationOptions.StackArgumentSlotSize)),
                        SizeOfRegisterType(instruction.Result.Type), signed: false);
                else
                    throw Unsupported(instruction, "Invalid parameter segment ABI location.");
                StoreWritableRegisterIfSpilled(instruction.Result, part);
                return;
            }

            var placement = CAbi.PlaceArgument(value, ref cursor, _allocationOptions.StackArgumentSlotSize);
            value = placement.Value;
            if (value.PassingKind == AbiPassingKind.Indirect)
            {
                var loc = placement.Locations[0];
                var destinationAddress = MaterializeVirtualRegisterStorageAddress(instruction.Result, GpScratch0);
                if (loc.Kind == AbiLocationKind.Register)
                {
                    CopyMemory(destinationAddress, loc.Register, value.Size, BlockAlignment(type));
                }
                else if (loc.Kind == AbiLocationKind.Stack)
                {
                    LoadFromMemory(
                        GpScratch1,
                        FrameBase,
                        IncomingStackOffset(loc.StackByteOffset(_allocationOptions.StackArgumentSlotSize)),
                        _owner._target.PointerSize,
                        signed: false);
                    CopyMemory(destinationAddress, GpScratch1, value.Size, BlockAlignment(type));
                }
                else
                {
                    throw Unsupported(instruction, "Invalid indirect parameter ABI location.");
                }
                return;
            }

            if (value.PassingKind == AbiPassingKind.MultiRegister)
            {
                var destinationAddress = MaterializeVirtualRegisterStorageAddress(instruction.Result, GpScratch0);
                for (var i = 0; i < value.Segments.Length; i++)
                {
                    var segment = value.Segments[i];
                    var loc = placement.Locations[i];
                    if (loc.Kind == AbiLocationKind.Register)
                    {
                        StoreRawBitsToAddress(loc.Register, destinationAddress, segment.Offset, segment.Size, BlockAlignment(type));
                    }
                    else if (loc.Kind == AbiLocationKind.Stack)
                    {
                        LoadRawBitsFromMemory(GpScratch1, FrameBase, IncomingStackOffset(loc.StackByteOffset(_allocationOptions.StackArgumentSlotSize)), segment.Size, _owner._target.RegisterSize);
                        StoreRawBitsToAddress(GpScratch1, destinationAddress, segment.Offset, segment.Size, BlockAlignment(type));
                    }
                    else
                    {
                        throw Unsupported(instruction, "Invalid multi-register parameter ABI location.");
                    }
                }
                return;
            }

            if (value.PassingKind == AbiPassingKind.Stack && IsAggregateType(type))
            {
                var loc = placement.Locations[0];
                var destinationAddress = MaterializeVirtualRegisterStorageAddress(instruction.Result, GpScratch0);
                AddImmediate(GpScratch1, FrameBase, IncomingStackOffset(loc.StackByteOffset(_allocationOptions.StackArgumentSlotSize)));
                CopyMemory(destinationAddress, GpScratch1, value.Size, BlockAlignment(type));
                return;
            }

            var scalarLocation = placement.Locations[0];
            var destination = GetWritableRegister(instruction.Result, PreferredScratch(type, GpScratch0, FpScratch0, VecScratch0));
            if (scalarLocation.Kind == AbiLocationKind.Register)
            {
                if (!IsFloatRegister(scalarLocation.Register) && !IsVectorRegister(scalarLocation.Register))
                    SetIntegerRepresentation(scalarLocation.Register, CanonicalIntegerRepresentation(type));
                if (IsFloatRegister(destination) && !IsFloatRegister(scalarLocation.Register))
                    EmitFloatingMoveFromInteger(IsFloat32(type) ? RVInstrKind.FmvWX : RVInstrKind.FmvDX, destination, scalarLocation.Register);
                else
                    MoveRegister(destination, scalarLocation.Register, VectorGroupOf(type));
            }
            else if (scalarLocation.Kind == AbiLocationKind.Stack)
            {
                LoadFromMemory(destination, FrameBase, IncomingStackOffset(
                    scalarLocation.StackByteOffset(_allocationOptions.StackArgumentSlotSize)), SizeOfRegisterType(type), IsCanonicallySignExtended(type));
            }
            else
            {
                throw Unsupported(instruction, "Invalid scalar parameter ABI location.");
            }

            NormalizeResultRegister(destination, instruction.Result);
            StoreWritableRegisterIfSpilled(instruction.Result, destination);
        }

        private int FindParameterIndex(string name)
        {
            var functionType = _function.Symbol?.FunctionType;
            if (functionType is null)
                return -1;

            for (var i = 0; i < functionType.Parameters.Length; i++)
            {
                if (functionType.Parameters[i].Name == name)
                    return i;
            }

            return -1;
        }

        private void EmitCopyLike(LirInstruction instruction)
        {
            if (instruction.Result is null)
                return;
            if (instruction.Operands.Length == 0)
                throw Unsupported(instruction, "Copy-like instruction has no source operand.");

            if (IsAggregateType(instruction.Result.Type))
            {
                EmitAggregateCopyToRegisterStorage(instruction.Result, instruction.Operands[0], instruction);
                return;
            }

            if (RequiresStackBackedScalar(instruction.Result.Type) || RequiresStackBackedScalar(instruction.Operands[0].Type))
            {
                EmitStackBackedScalarCopy(instruction.Result, instruction.Operands[0], instruction);
                return;
            }

            var destination = GetWritableRegister(instruction.Result, PreferredScratch(instruction.Result.Type, GpScratch0, FpScratch0, VecScratch0));
            LoadOperandIntoAs(instruction.Operands[0], destination, instruction.Result.Type, instruction);
            StoreWritableRegisterIfSpilled(instruction.Result, destination);
        }

        private void EmitZero(LirInstruction instruction)
        {
            if (instruction.Result is null)
                return;

            if (IsAggregateType(instruction.Result.Type))
            {
                var destinationAddress = MaterializeVirtualRegisterStorageAddress(instruction.Result, GpScratch0);
                ZeroMemory(destinationAddress, SizeOf(instruction.Result.Type), BlockAlignment(instruction.Result.Type));
                return;
            }

            if (RequiresStackBackedScalar(instruction.Result.Type))
            {
                var destinationAddress = MaterializeVirtualRegisterStorageAddress(instruction.Result, GpScratch0);
                ZeroMemory(destinationAddress, SizeOf(instruction.Result.Type), BlockAlignment(instruction.Result.Type));
                return;
            }

            var destination = GetWritableRegister(instruction.Result, PreferredScratch(instruction.Result.Type, GpScratch0, FpScratch0, VecScratch0));
            if (IsRiscVVectorType(instruction.Result.Type))
                ZeroVectorRegister(destination, VectorGroupOf(instruction.Result.Type));
            else if (IsFloatType(instruction.Result.Type) && UsesHardwareFloating(instruction.Result.Type))
                LoadFloatingImmediate(destination, 0.0, instruction.Result.Type);
            else
                MoveRegister(destination, MachineRegister.X0);
            StoreWritableRegisterIfSpilled(instruction.Result, destination);
        }

        private void EmitUnary(LirInstruction instruction)
        {
            if (instruction.Result is null)
                throw Unsupported(instruction, "Unary instruction has no result.");
            if (instruction.Operands.Length == 0)
                throw Unsupported(instruction, "Unary instruction has no operand.");
            if (IsFloatType(instruction.Result.Type) || IsFloatType(instruction.Operands[0].Type))
            {
                EmitFloatingUnary(instruction);
                return;
            }

            if (RequiresStackBackedScalar(instruction.Operands[0].Type) && instruction.Operator == "!")
            {
                EmitStackBackedScalarIsZero(instruction.Result, instruction.Operands[0], instruction);
                return;
            }

            if (TryEmitSoftwareIntegerUnary(instruction))
                return;

            if (RequiresSoftwareScalar(instruction.Result.Type) || RequiresSoftwareScalar(instruction.Operands[0].Type))
                throw HelperRequired(instruction, SelectScalarMoveHelper(instruction.Result.Type),
                    "Unary operation for scalar wider than one machine register is not implemented yet.");

            var dst = GetWritableRegister(instruction.Result, GpScratch0);
            var src = LoadOperand(instruction.Operands[0], GpScratch1);
            switch (instruction.Operator)
            {
                case "+":
                    MoveRegister(dst, src);
                    break;
                case "-":
                    var wordOp = _owner._target.Is64Bit && SizeOf(instruction.Operands[0].Type) <= 4;
                    Emit(RVInstruction.R(wordOp ? RVInstrKind.Subw : RVInstrKind.Sub, ToRegister(dst), RVRegister.X0, ToRegister(src)));
                    break;
                case "~":
                    EmitImm(RVInstrKind.Xori, dst, src, -1);
                    break;
                case "!":
                    EmitImm(RVInstrKind.Sltiu, dst, src, 1);
                    break;
                default:
                    throw Unsupported(instruction, $"Unsupported unary operator '{instruction.Operator}'.");
            }

            NormalizeResultRegister(dst, instruction.Result);
            StoreWritableRegisterIfSpilled(instruction.Result, dst);
        }

        private bool TryEmitSoftwareIntegerUnary(LirInstruction instruction)
        {
            if (instruction.Result is null || instruction.Operands.Length == 0)
                return false;
            if (!IsRv32WideInteger(instruction.Result.Type) && !IsRv32WideInteger(instruction.Operands[0].Type))
                return false;

            if (!IsRv32WideInteger(instruction.Result.Type) || !IsRv32WideInteger(instruction.Operands[0].Type))
                throw HelperRequired(instruction, SelectConversionHelper(instruction.Operands[0].Type, instruction.Result.Type),
                    "Unary operation requires an explicit wide integer conversion.");

            LoadWideIntegerOperand(instruction.Operands[0], GpScratch0, GpScratch1, instruction);
            switch (instruction.Operator)
            {
                case "+":
                    break;
                case "-":
                    Emit(RVInstruction.R(RVInstrKind.Sltu, ToRegister(GpScratch2), RVRegister.X0, ToRegister(GpScratch0)));
                    Emit(RVInstruction.R(RVInstrKind.Sub, ToRegister(GpScratch0), RVRegister.X0, ToRegister(GpScratch0)));
                    Emit(RVInstruction.R(RVInstrKind.Sub, ToRegister(GpScratch1), RVRegister.X0, ToRegister(GpScratch1)));
                    Emit(RVInstruction.R(RVInstrKind.Sub, ToRegister(GpScratch1), ToRegister(GpScratch1), ToRegister(GpScratch2)));
                    break;
                case "~":
                    EmitImm(RVInstrKind.Xori, GpScratch0, GpScratch0, -1);
                    EmitImm(RVInstrKind.Xori, GpScratch1, GpScratch1, -1);
                    break;
                default:
                    return false;
            }

            StoreWideIntegerResult(instruction.Result, GpScratch0, GpScratch1);
            return true;
        }

        private bool TryEmitSoftwareIntegerBinary(LirInstruction instruction)
        {
            if (instruction.Result is null || instruction.Operands.Length != 2)
                return false;
            if (!IsRv32WideInteger(instruction.Result.Type) && !IsRv32WideInteger(instruction.Operands[0].Type) && !IsRv32WideInteger(instruction.Operands[1].Type))
                return false;

            var op = instruction.Operator;
            if (op is "==" or "!=" or "<" or ">" or "<=" or ">=")
            {
                EmitWideIntegerRelation(instruction);
                return true;
            }

            if (!IsRv32WideInteger(instruction.Result.Type))
                throw HelperRequired(instruction, SelectScalarMoveHelper(instruction.Result.Type),
                    "Wide integer binary operation requires a wide integer result.");

            switch (op)
            {
                case "+":
                    LoadWideIntegerOperand(instruction.Operands[0], GpScratch0, GpScratch1, instruction);
                    LoadWideIntegerOperand(instruction.Operands[1], GpScratch2, GpScratch3, instruction);
                    Emit(RVInstruction.R(RVInstrKind.Add, ToRegister(GpScratch0), ToRegister(GpScratch0), ToRegister(GpScratch2)));
                    Emit(RVInstruction.R(RVInstrKind.Sltu, ToRegister(GpScratch2), ToRegister(GpScratch0), ToRegister(GpScratch2)));
                    Emit(RVInstruction.R(RVInstrKind.Add, ToRegister(GpScratch1), ToRegister(GpScratch1), ToRegister(GpScratch3)));
                    Emit(RVInstruction.R(RVInstrKind.Add, ToRegister(GpScratch1), ToRegister(GpScratch1), ToRegister(GpScratch2)));
                    StoreWideIntegerResult(instruction.Result, GpScratch0, GpScratch1);
                    return true;
                case "-":
                    LoadWideIntegerOperand(instruction.Operands[0], GpScratch0, GpScratch1, instruction);
                    LoadWideIntegerOperand(instruction.Operands[1], GpScratch2, GpScratch3, instruction);
                    StoreToMemory(GpScratch0, FrameBase, _allocation.Frame.FloatingImmediateTempOffset, 4);
                    Emit(RVInstruction.R(RVInstrKind.Sub, ToRegister(GpScratch0), ToRegister(GpScratch0), ToRegister(GpScratch2)));
                    LoadFromMemory(GpScratch2, FrameBase, _allocation.Frame.FloatingImmediateTempOffset, 4, signed: false);
                    Emit(RVInstruction.R(RVInstrKind.Sltu, ToRegister(GpScratch2), ToRegister(GpScratch2), ToRegister(GpScratch0)));
                    Emit(RVInstruction.R(RVInstrKind.Sub, ToRegister(GpScratch1), ToRegister(GpScratch1), ToRegister(GpScratch3)));
                    Emit(RVInstruction.R(RVInstrKind.Sub, ToRegister(GpScratch1), ToRegister(GpScratch1), ToRegister(GpScratch2)));
                    StoreWideIntegerResult(instruction.Result, GpScratch0, GpScratch1);
                    return true;
                case "&":
                case "|":
                case "^":
                    LoadWideIntegerOperand(instruction.Operands[0], GpScratch0, GpScratch1, instruction);
                    LoadWideIntegerOperand(instruction.Operands[1], GpScratch2, GpScratch3, instruction);
                    var opcode = op == "&" ? RVInstrKind.And : op == "|" ? RVInstrKind.Or : RVInstrKind.Xor;
                    Emit(RVInstruction.R(opcode, ToRegister(GpScratch0), ToRegister(GpScratch0), ToRegister(GpScratch2)));
                    Emit(RVInstruction.R(opcode, ToRegister(GpScratch1), ToRegister(GpScratch1), ToRegister(GpScratch3)));
                    StoreWideIntegerResult(instruction.Result, GpScratch0, GpScratch1);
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

        private void EmitWideIntegerShift(LirInstruction instruction)
        {
            LoadWideIntegerOperand(instruction.Operands[0], GpScratch0, GpScratch1, instruction);
            if (instruction.Operands[1].Kind == LirOperandKind.Immediate && instruction.Operands[1].Immediate is not string)
            {
                EmitWideIntegerShiftByConstant(instruction, (int)(ConvertIntegerConstant(instruction.Operands[1].Immediate) & 63));
                StoreWideIntegerResult(instruction.Result!, GpScratch0, GpScratch1);
                return;
            }

            LoadWideIntegerLowWord(instruction.Operands[1], GpScratch2, instruction);
            EmitImm(RVInstrKind.Andi, GpScratch2, GpScratch2, 63);

            var largeShift = _owner.CreateLocalLabel(_functionLabel + "_i64_shift_large");
            var done = _owner.CreateLocalLabel(_functionLabel + "_i64_shift_done");
            EmitBranch(RVInstrKind.Beq, GpScratch2, MachineRegister.X0, done);
            EmitImm(RVInstrKind.Andi, GpScratch3, GpScratch2, 32);
            EmitBranch(RVInstrKind.Bne, GpScratch3, MachineRegister.X0, largeShift);

            LoadImmediate(GpScratch3, 32);
            Emit(RVInstruction.R(RVInstrKind.Sub, ToRegister(GpScratch3), ToRegister(GpScratch3), ToRegister(GpScratch2)));
            if (instruction.Operator == "<<")
            {
                MoveRegister(GpScratch4, GpScratch0);
                Emit(RVInstruction.R(RVInstrKind.Srl, ToRegister(GpScratch4), ToRegister(GpScratch4), ToRegister(GpScratch3)));
                Emit(RVInstruction.R(RVInstrKind.Sll, ToRegister(GpScratch1), ToRegister(GpScratch1), ToRegister(GpScratch2)));
                Emit(RVInstruction.R(RVInstrKind.Or, ToRegister(GpScratch1), ToRegister(GpScratch1), ToRegister(GpScratch4)));
                Emit(RVInstruction.R(RVInstrKind.Sll, ToRegister(GpScratch0), ToRegister(GpScratch0), ToRegister(GpScratch2)));
            }
            else
            {
                MoveRegister(GpScratch4, GpScratch1);
                Emit(RVInstruction.R(RVInstrKind.Sll, ToRegister(GpScratch4), ToRegister(GpScratch4), ToRegister(GpScratch3)));
                Emit(RVInstruction.R(RVInstrKind.Srl, ToRegister(GpScratch0), ToRegister(GpScratch0), ToRegister(GpScratch2)));
                Emit(RVInstruction.R(RVInstrKind.Or, ToRegister(GpScratch0), ToRegister(GpScratch0), ToRegister(GpScratch4)));
                Emit(RVInstruction.R(IsSignedIntegerType(instruction.Operands[0].Type) ? RVInstrKind.Sra : RVInstrKind.Srl,
                    ToRegister(GpScratch1), ToRegister(GpScratch1), ToRegister(GpScratch2)));
            }
            EmitJump(done);

            _owner._text.DefineLabel(largeShift);
            EmitImm(RVInstrKind.Andi, GpScratch2, GpScratch2, 31);
            if (instruction.Operator == "<<")
            {
                Emit(RVInstruction.R(RVInstrKind.Sll, ToRegister(GpScratch1), ToRegister(GpScratch0), ToRegister(GpScratch2)));
                MoveRegister(GpScratch0, MachineRegister.X0);
            }
            else if (IsSignedIntegerType(instruction.Operands[0].Type))
            {
                Emit(RVInstruction.R(RVInstrKind.Sra, ToRegister(GpScratch0), ToRegister(GpScratch1), ToRegister(GpScratch2)));
                EmitShiftImmediate(RVInstrKind.Srai, GpScratch1, GpScratch1, 31);
            }
            else
            {
                Emit(RVInstruction.R(RVInstrKind.Srl, ToRegister(GpScratch0), ToRegister(GpScratch1), ToRegister(GpScratch2)));
                MoveRegister(GpScratch1, MachineRegister.X0);
            }

            _owner._text.DefineLabel(done);
            StoreWideIntegerResult(instruction.Result!, GpScratch0, GpScratch1);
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
                    EmitShiftImmediate(RVInstrKind.Slli, GpScratch1, GpScratch0, count - 32);
                    MoveRegister(GpScratch0, MachineRegister.X0);
                    return;
                }

                EmitShiftImmediate(RVInstrKind.Srli, GpScratch2, GpScratch0, 32 - count);
                EmitShiftImmediate(RVInstrKind.Slli, GpScratch1, GpScratch1, count);
                Emit(RVInstruction.R(RVInstrKind.Or, ToRegister(GpScratch1), ToRegister(GpScratch1), ToRegister(GpScratch2)));
                EmitShiftImmediate(RVInstrKind.Slli, GpScratch0, GpScratch0, count);
                return;
            }

            var highShift = arithmetic ? RVInstrKind.Srai : RVInstrKind.Srli;
            if (count >= 32)
            {
                EmitShiftImmediate(highShift, GpScratch0, GpScratch1, count - 32);
                if (arithmetic)
                    EmitShiftImmediate(RVInstrKind.Srai, GpScratch1, GpScratch1, 31);
                else
                    MoveRegister(GpScratch1, MachineRegister.X0);
                return;
            }

            EmitShiftImmediate(RVInstrKind.Slli, GpScratch2, GpScratch1, 32 - count);
            EmitShiftImmediate(RVInstrKind.Srli, GpScratch0, GpScratch0, count);
            Emit(RVInstruction.R(RVInstrKind.Or, ToRegister(GpScratch0), ToRegister(GpScratch0), ToRegister(GpScratch2)));
            EmitShiftImmediate(highShift, GpScratch1, GpScratch1, count);
        }

        private void EmitWideIntegerMultiply(LirInstruction instruction)
        {
            LoadWideIntegerOperand(instruction.Operands[0], GpScratch0, GpScratch1, instruction);
            LoadWideIntegerOperand(instruction.Operands[1], GpScratch2, GpScratch3, instruction);
            Emit(RVInstruction.R(RVInstrKind.Mulhu, ToRegister(GpScratch5), ToRegister(GpScratch0), ToRegister(GpScratch2)));
            Emit(RVInstruction.R(RVInstrKind.Mul, ToRegister(GpScratch6), ToRegister(GpScratch0), ToRegister(GpScratch3)));
            Emit(RVInstruction.R(RVInstrKind.Add, ToRegister(GpScratch5), ToRegister(GpScratch5), ToRegister(GpScratch6)));
            Emit(RVInstruction.R(RVInstrKind.Mul, ToRegister(GpScratch6), ToRegister(GpScratch1), ToRegister(GpScratch2)));
            Emit(RVInstruction.R(RVInstrKind.Add, ToRegister(GpScratch5), ToRegister(GpScratch5), ToRegister(GpScratch6)));
            Emit(RVInstruction.R(RVInstrKind.Mul, ToRegister(GpScratch4), ToRegister(GpScratch0), ToRegister(GpScratch2)));
            StoreWideIntegerResult(instruction.Result!, GpScratch4, GpScratch5);
        }

        private void EmitWideIntegerDivide(LirInstruction instruction, bool wantRemainder)
        {
            LoadWideIntegerOperand(instruction.Operands[0], GpScratch0, GpScratch1, instruction);
            LoadWideIntegerOperand(instruction.Operands[1], GpScratch2, GpScratch3, instruction);

            var divisorReady = _owner.CreateLocalLabel(_functionLabel + "_i64_div_divisor_ready");
            var dividendReady = _owner.CreateLocalLabel(_functionLabel + "_i64_div_dividend_ready");
            var divisorAbsReady = _owner.CreateLocalLabel(_functionLabel + "_i64_div_divisor_abs_ready");
            var loop = _owner.CreateLocalLabel(_functionLabel + "_i64_div_loop");
            var subtract = _owner.CreateLocalLabel(_functionLabel + "_i64_div_subtract");
            var skipSubtract = _owner.CreateLocalLabel(_functionLabel + "_i64_div_skip_subtract");
            var quotientSignReady = _owner.CreateLocalLabel(_functionLabel + "_i64_div_quotient_sign_ready");
            var remainderSignReady = _owner.CreateLocalLabel(_functionLabel + "_i64_div_remainder_sign_ready");
            var zeroResult = _owner.CreateLocalLabel(_functionLabel + "_i64_div_zero");
            var done = _owner.CreateLocalLabel(_functionLabel + "_i64_div_done");

            Emit(RVInstruction.R(RVInstrKind.Or, ToRegister(GpScratch7), ToRegister(GpScratch2), ToRegister(GpScratch3)));
            EmitBranch(RVInstrKind.Bne, GpScratch7, MachineRegister.X0, divisorReady);
            Emit(new RVInstruction(RVInstrKind.Ebreak));
            EmitJump(zeroResult);

            _owner._text.DefineLabel(divisorReady);
            if (IsSignedIntegerType(instruction.Operands[0].Type))
            {
                EmitShiftImmediate(RVInstrKind.Srai, GpScratch9, GpScratch1, 31);
                MoveRegister(GpScratch10, GpScratch9);
                EmitShiftImmediate(RVInstrKind.Srai, GpScratch7, GpScratch3, 31);
                Emit(RVInstruction.R(RVInstrKind.Xor, ToRegister(GpScratch9), ToRegister(GpScratch9), ToRegister(GpScratch7)));
                EmitBranch(RVInstrKind.Bge, GpScratch1, MachineRegister.X0, dividendReady);
                Emit(RVInstruction.R(RVInstrKind.Sltu, ToRegister(GpScratch8), RVRegister.X0, ToRegister(GpScratch0)));
                Emit(RVInstruction.R(RVInstrKind.Sub, ToRegister(GpScratch0), RVRegister.X0, ToRegister(GpScratch0)));
                Emit(RVInstruction.R(RVInstrKind.Sub, ToRegister(GpScratch1), RVRegister.X0, ToRegister(GpScratch1)));
                Emit(RVInstruction.R(RVInstrKind.Sub, ToRegister(GpScratch1), ToRegister(GpScratch1), ToRegister(GpScratch8)));
                _owner._text.DefineLabel(dividendReady);
                EmitBranch(RVInstrKind.Bge, GpScratch3, MachineRegister.X0, divisorAbsReady);
                Emit(RVInstruction.R(RVInstrKind.Sltu, ToRegister(GpScratch8), RVRegister.X0, ToRegister(GpScratch2)));
                Emit(RVInstruction.R(RVInstrKind.Sub, ToRegister(GpScratch2), RVRegister.X0, ToRegister(GpScratch2)));
                Emit(RVInstruction.R(RVInstrKind.Sub, ToRegister(GpScratch3), RVRegister.X0, ToRegister(GpScratch3)));
                Emit(RVInstruction.R(RVInstrKind.Sub, ToRegister(GpScratch3), ToRegister(GpScratch3), ToRegister(GpScratch8)));
                _owner._text.DefineLabel(divisorAbsReady);
            }
            else
            {
                MoveRegister(GpScratch9, MachineRegister.X0);
                MoveRegister(GpScratch10, MachineRegister.X0);
            }

            var wideOperands = _owner.CreateLocalLabel(_functionLabel + "_i64_div_wide");
            var signs = _owner.CreateLocalLabel(_functionLabel + "_i64_div_signs");
            Emit(RVInstruction.R(RVInstrKind.Or, ToRegister(GpScratch7), ToRegister(GpScratch1), ToRegister(GpScratch3)));
            EmitBranch(RVInstrKind.Bne, GpScratch7, MachineRegister.X0, wideOperands);
            if (wantRemainder)
                Emit(RVInstruction.R(RVInstrKind.Remu, ToRegister(GpScratch4), ToRegister(GpScratch0), ToRegister(GpScratch2)));
            else
                Emit(RVInstruction.R(RVInstrKind.Divu, ToRegister(GpScratch0), ToRegister(GpScratch0), ToRegister(GpScratch2)));
            MoveRegister(GpScratch1, MachineRegister.X0);
            MoveRegister(GpScratch5, MachineRegister.X0);
            EmitJump(signs);

            _owner._text.DefineLabel(wideOperands);
            MoveRegister(GpScratch4, MachineRegister.X0);
            MoveRegister(GpScratch5, MachineRegister.X0);
            LoadImmediate(GpScratch6, 64);

            _owner._text.DefineLabel(loop);
            EmitShiftImmediate(RVInstrKind.Srli, GpScratch7, GpScratch1, 31);
            EmitShiftImmediate(RVInstrKind.Srli, GpScratch8, GpScratch0, 31);
            EmitShiftImmediate(RVInstrKind.Slli, GpScratch0, GpScratch0, 1);
            EmitShiftImmediate(RVInstrKind.Slli, GpScratch1, GpScratch1, 1);
            Emit(RVInstruction.R(RVInstrKind.Or, ToRegister(GpScratch1), ToRegister(GpScratch1), ToRegister(GpScratch8)));
            EmitShiftImmediate(RVInstrKind.Srli, GpScratch8, GpScratch4, 31);
            EmitShiftImmediate(RVInstrKind.Slli, GpScratch4, GpScratch4, 1);
            EmitShiftImmediate(RVInstrKind.Slli, GpScratch5, GpScratch5, 1);
            Emit(RVInstruction.R(RVInstrKind.Or, ToRegister(GpScratch5), ToRegister(GpScratch5), ToRegister(GpScratch8)));
            Emit(RVInstruction.R(RVInstrKind.Or, ToRegister(GpScratch4), ToRegister(GpScratch4), ToRegister(GpScratch7)));
            EmitBranch(RVInstrKind.Bltu, GpScratch5, GpScratch3, skipSubtract);
            EmitBranch(RVInstrKind.Bltu, GpScratch3, GpScratch5, subtract);
            EmitBranch(RVInstrKind.Bltu, GpScratch4, GpScratch2, skipSubtract);

            _owner._text.DefineLabel(subtract);
            MoveRegister(GpScratch7, GpScratch4);
            Emit(RVInstruction.R(RVInstrKind.Sub, ToRegister(GpScratch4), ToRegister(GpScratch4), ToRegister(GpScratch2)));
            Emit(RVInstruction.R(RVInstrKind.Sltu, ToRegister(GpScratch7), ToRegister(GpScratch7), ToRegister(GpScratch2)));
            Emit(RVInstruction.R(RVInstrKind.Sub, ToRegister(GpScratch5), ToRegister(GpScratch5), ToRegister(GpScratch3)));
            Emit(RVInstruction.R(RVInstrKind.Sub, ToRegister(GpScratch5), ToRegister(GpScratch5), ToRegister(GpScratch7)));
            EmitImm(RVInstrKind.Ori, GpScratch0, GpScratch0, 1);

            _owner._text.DefineLabel(skipSubtract);
            EmitImm(RVInstrKind.Addi, GpScratch6, GpScratch6, -1);
            EmitBranch(RVInstrKind.Bne, GpScratch6, MachineRegister.X0, loop);

            _owner._text.DefineLabel(signs);
            EmitBranch(RVInstrKind.Beq, GpScratch9, MachineRegister.X0, quotientSignReady);
            Emit(RVInstruction.R(RVInstrKind.Sltu, ToRegister(GpScratch7), RVRegister.X0, ToRegister(GpScratch0)));
            Emit(RVInstruction.R(RVInstrKind.Sub, ToRegister(GpScratch0), RVRegister.X0, ToRegister(GpScratch0)));
            Emit(RVInstruction.R(RVInstrKind.Sub, ToRegister(GpScratch1), RVRegister.X0, ToRegister(GpScratch1)));
            Emit(RVInstruction.R(RVInstrKind.Sub, ToRegister(GpScratch1), ToRegister(GpScratch1), ToRegister(GpScratch7)));
            _owner._text.DefineLabel(quotientSignReady);

            EmitBranch(RVInstrKind.Beq, GpScratch10, MachineRegister.X0, remainderSignReady);
            Emit(RVInstruction.R(RVInstrKind.Sltu, ToRegister(GpScratch7), RVRegister.X0, ToRegister(GpScratch4)));
            Emit(RVInstruction.R(RVInstrKind.Sub, ToRegister(GpScratch4), RVRegister.X0, ToRegister(GpScratch4)));
            Emit(RVInstruction.R(RVInstrKind.Sub, ToRegister(GpScratch5), RVRegister.X0, ToRegister(GpScratch5)));
            Emit(RVInstruction.R(RVInstrKind.Sub, ToRegister(GpScratch5), ToRegister(GpScratch5), ToRegister(GpScratch7)));
            _owner._text.DefineLabel(remainderSignReady);

            if (wantRemainder)
                StoreWideIntegerResult(instruction.Result!, GpScratch4, GpScratch5);
            else
                StoreWideIntegerResult(instruction.Result!, GpScratch0, GpScratch1);
            EmitJump(done);

            _owner._text.DefineLabel(zeroResult);
            MoveRegister(GpScratch0, MachineRegister.X0);
            MoveRegister(GpScratch1, MachineRegister.X0);
            StoreWideIntegerResult(instruction.Result!, GpScratch0, GpScratch1);
            _owner._text.DefineLabel(done);
        }

        private void EmitWideIntegerRelation(LirInstruction instruction)
        {
            var left = instruction.Operands[0];
            var right = instruction.Operands[1];
            var op = instruction.Operator;
            var signed = IsSignedIntegerType(left.Type) || IsSignedIntegerType(right.Type);
            var destination = GetWritableRegister(instruction.Result!, GpScratch0);

            if (op == "==" || op == "!=")
            {
                LoadWideIntegerOperand(left, GpScratch0, GpScratch1, instruction);
                LoadWideIntegerOperand(right, GpScratch2, GpScratch3, instruction);
                Emit(RVInstruction.R(RVInstrKind.Xor, ToRegister(GpScratch0), ToRegister(GpScratch0), ToRegister(GpScratch2)));
                Emit(RVInstruction.R(RVInstrKind.Xor, ToRegister(GpScratch1), ToRegister(GpScratch1), ToRegister(GpScratch3)));
                Emit(RVInstruction.R(RVInstrKind.Or, ToRegister(GpScratch0), ToRegister(GpScratch0), ToRegister(GpScratch1)));
                if (op == "==")
                    EmitImm(RVInstrKind.Sltiu, destination, GpScratch0, 1);
                else
                    Emit(RVInstruction.R(RVInstrKind.Sltu, ToRegister(destination), RVRegister.X0, ToRegister(GpScratch0)));
            }
            else
            {
                if (op == ">" || op == "<=")
                    EmitWideIntegerLessThan(right, left, destination, signed, instruction);
                else
                    EmitWideIntegerLessThan(left, right, destination, signed, instruction);

                if (op == "<=" || op == ">=")
                    EmitImm(RVInstrKind.Xori, destination, destination, 1);
            }

            StoreWritableRegisterIfSpilled(instruction.Result!, destination);
        }

        private void EmitWideIntegerLessThan(LirOperand left, LirOperand right, MachineRegister destination, bool signed, LirInstruction instruction)
        {
            LoadWideIntegerOperand(left, GpScratch0, GpScratch1, instruction);
            LoadWideIntegerOperand(right, GpScratch2, GpScratch3, instruction);
            Emit(RVInstruction.R(RVInstrKind.Sltu, ToRegister(GpScratch0), ToRegister(GpScratch0), ToRegister(GpScratch2)));
            Emit(RVInstruction.R(RVInstrKind.Xor, ToRegister(GpScratch2), ToRegister(GpScratch1), ToRegister(GpScratch3)));
            EmitImm(RVInstrKind.Sltiu, GpScratch2, GpScratch2, 1);
            Emit(RVInstruction.R(RVInstrKind.And, ToRegister(GpScratch0), ToRegister(GpScratch0), ToRegister(GpScratch2)));
            Emit(RVInstruction.R(signed ? RVInstrKind.Slt : RVInstrKind.Sltu, ToRegister(GpScratch1), ToRegister(GpScratch1), ToRegister(GpScratch3)));
            Emit(RVInstruction.R(RVInstrKind.Or, ToRegister(destination), ToRegister(GpScratch1), ToRegister(GpScratch0)));
        }

        private bool TryEmitSoftwareIntegerConvert(LirInstruction instruction)
        {
            if (instruction.Result is null || instruction.Operands.Length == 0)
                return false;

            var source = instruction.Operands[0];
            var sourceWide = IsRv32WideInteger(source.Type);
            var destinationWide = IsRv32WideInteger(instruction.Result.Type);
            if (!sourceWide && !destinationWide)
                return false;

            if ((!IsIntegerLike(source.Type) && !IsPointerLike(source.Type)) || (!IsIntegerLike(instruction.Result.Type) && !IsPointerLike(instruction.Result.Type)))
                return false;

            if (destinationWide)
            {
                if (source.Kind is LirOperandKind.Undefined or LirOperandKind.Void or LirOperandKind.None)
                {
                    var address = MaterializeVirtualRegisterStorageAddress(instruction.Result, GpScratch0);
                    ZeroMemory(address, SizeOf(instruction.Result.Type), BlockAlignment(instruction.Result.Type));
                    return true;
                }

                if (sourceWide)
                {
                    EmitStackBackedScalarCopy(instruction.Result, source, instruction);
                    return true;
                }

                var low = LoadOperand(source, GpScratch0);
                if (low != GpScratch0)
                    MoveRegister(GpScratch0, low);
                NormalizeIntegerRegister(GpScratch0, source.Type);
                if (IsSignedIntegerType(source.Type))
                    EmitShiftImmediate(RVInstrKind.Srai, GpScratch1, GpScratch0, 31);
                else
                    MoveRegister(GpScratch1, MachineRegister.X0);
                StoreWideIntegerResult(instruction.Result, GpScratch0, GpScratch1);
                return true;
            }

            if (sourceWide)
            {
                if (instruction.Result.Type.Type is BuiltinType builtin && builtin.BuiltinKind == BuiltinTypeKind.Bool)
                {
                    var destination = GetWritableRegister(instruction.Result, GpScratch0);
                    var nonZero = EmitStackBackedScalarNonZero(source, instruction);
                    MoveRegister(destination, nonZero);
                    StoreWritableRegisterIfSpilled(instruction.Result, destination);
                    return true;
                }
                {
                    var destination = GetWritableRegister(instruction.Result, GpScratch0);
                    LoadWideIntegerLowWord(source, destination, instruction);
                    NormalizeIntegerRegister(destination, instruction.Result.Type);
                    StoreWritableRegisterIfSpilled(instruction.Result, destination);
                    return true;
                }
            }

            return false;
        }

        private void LoadWideIntegerOperand(LirOperand operand, MachineRegister low, MachineRegister high, LirInstruction instruction)
        {
            if (SizeOf(operand.Type) <= _owner._target.RegisterSize && !IsRv32WideInteger(operand.Type))
            {
                var scalar = LoadOperand(operand, low);
                if (scalar != low)
                    MoveRegister(low, scalar);
                NormalizeIntegerRegister(low, operand.Type);
                if (IsSignedIntegerType(operand.Type))
                    EmitShiftImmediate(RVInstrKind.Srai, high, low, 31);
                else
                    MoveRegister(high, MachineRegister.X0);
                return;
            }

            if (operand.Kind == LirOperandKind.Immediate && !IsFloatType(operand.Type))
            {
                long value = ConvertIntegerConstant(operand.Immediate);
                LoadImmediate(low, unchecked((int)value));
                LoadImmediate(high, (int)(value >> 32));
                return;
            }

            if (operand.Kind == LirOperandKind.Register && operand.Register is not null && RequiresStackBackedScalar(operand.Type))
            {
                var home = VirtualRegisterHomeOffset(operand.Register);
                LoadFromMemory(low, FrameBase, home + WideIntegerLowOffset(), 4, signed: false);
                LoadFromMemory(high, FrameBase, home + WideIntegerHighOffset(), 4, signed: false);
                return;
            }

            var address = MaterializeScalarStorageAddress(operand, GpScratch3, instruction);
            LoadFromMemory(low, address, WideIntegerLowOffset(), 4, signed: false);
            LoadFromMemory(high, address, WideIntegerHighOffset(), 4, signed: false);
        }

        private void LoadWideIntegerLowWord(LirOperand operand, MachineRegister destination, LirInstruction instruction)
        {
            if (SizeOf(operand.Type) <= _owner._target.RegisterSize && !IsRv32WideInteger(operand.Type))
            {
                var scalar = LoadOperand(operand, destination);
                if (scalar != destination)
                    MoveRegister(destination, scalar);
                return;
            }

            if (operand.Kind == LirOperandKind.Register && operand.Register is not null && RequiresStackBackedScalar(operand.Type))
            {
                LoadFromMemory(destination, FrameBase, VirtualRegisterHomeOffset(operand.Register) + WideIntegerLowOffset(), 4, signed: false);
                return;
            }

            var address = MaterializeScalarStorageAddress(operand, GpScratch3, instruction);
            LoadFromMemory(destination, address, WideIntegerLowOffset(), 4, signed: false);
        }

        private void StoreWideIntegerResult(LirVirtualRegister destination, MachineRegister low, MachineRegister high)
        {
            var home = VirtualRegisterHomeOffset(destination);
            StoreToMemory(low, FrameBase, home + WideIntegerLowOffset(), 4);
            StoreToMemory(high, FrameBase, home + WideIntegerHighOffset(), 4);
        }

        private int WideIntegerLowOffset()
            => _owner._target.Endianness == TargetEndianness.Little ? 0 : 4;

        private int WideIntegerHighOffset()
            => _owner._target.Endianness == TargetEndianness.Little ? 4 : 0;

        private bool IsRv32WideInteger(QualifiedType type)
            => _owner._target.Is32Bit && IsIntegerLike(type) && SizeOf(type) == 8;

        private void EmitFloatingUnary(LirInstruction instruction)
        {
            var operandType = instruction.Operands[0].Type;
            RequireFloatingHardware(operandType, instruction);
            if (instruction.Operator == "!")
            {
                var dst = GetWritableRegister(instruction.Result!, GpScratch0);
                var src = LoadOperand(instruction.Operands[0], FpScratch1);
                LoadFloatingImmediate(FpScratch2, 0.0, operandType);
                EmitFloatingCompare(IsFloat32(operandType) ? RVInstrKind.FeqS : RVInstrKind.FeqD, dst, src, FpScratch2);
                StoreWritableRegisterIfSpilled(instruction.Result!, dst);
                return;
            }

            if (!IsFloatType(instruction.Result!.Type) || !IsFloatType(operandType))
                throw Unsupported(instruction, "Unsupported floating-point unary conversion shape.");

            var destination = GetWritableRegister(instruction.Result, FpScratch0);
            var source = LoadOperand(instruction.Operands[0], FpScratch1);
            switch (instruction.Operator)
            {
                case "+":
                    MoveRegister(destination, source);
                    break;
                case "-":
                    EmitFloatingR(IsFloat32(operandType) ? RVInstrKind.FsgnjnS : RVInstrKind.FsgnjnD, destination, source, source);
                    break;
                default:
                    throw Unsupported(instruction, $"Unsupported floating-point unary operator '{instruction.Operator}'.");
            }

            StoreWritableRegisterIfSpilled(instruction.Result, destination);
        }

        private void EmitBinary(LirInstruction instruction)
        {
            if (instruction.Result is null)
                throw Unsupported(instruction, "Binary instruction has no result.");
            if (instruction.Operands.Length != 2)
                throw Unsupported(instruction, "Binary instruction expects two operands.");
            if (IsFloatType(instruction.Result.Type) || IsFloatType(instruction.Operands[0].Type) || IsFloatType(instruction.Operands[1].Type))
            {
                EmitFloatingBinary(instruction);
                return;
            }

            if (TryEmitSoftwareIntegerBinary(instruction))
                return;

            if (RequiresSoftwareScalar(instruction.Result.Type)
                || RequiresSoftwareScalar(instruction.Operands[0].Type)
                || RequiresSoftwareScalar(instruction.Operands[1].Type))
                throw HelperRequired(instruction, SelectScalarMoveHelper(instruction.Result.Type),
                    "Binary operation for scalar wider than one machine register is not implemented yet.");

            if (TryEmitPointerBinary(instruction))
                return;

            var dst = GetWritableRegister(instruction.Result, GpScratch0);
            EmitIntegerBinary(instruction, dst);
            NormalizeResultRegister(dst, instruction.Result);
            StoreWritableRegisterIfSpilled(instruction.Result, dst);
        }

        private void EmitFloatingBinary(LirInstruction instruction)
        {
            var lhsType = instruction.Operands[0].Type;
            var rhsType = instruction.Operands[1].Type;
            var floatType = SelectFloatingOperationType(lhsType, rhsType, instruction.Result!.Type);
            RequireFloatingHardware(floatType, instruction);

            var left = LoadOperandAsFloating(instruction.Operands[0], floatType, FpScratch1, instruction);
            var right = LoadOperandAsFloating(instruction.Operands[1], floatType, FpScratch2, instruction);
            var op = instruction.Operator;

            if (op is "+" or "-" or "*" or "/")
            {
                if (!IsFloatType(instruction.Result.Type))
                    throw Unsupported(instruction, "Floating arithmetic result must be floating-point.");
                var dst = GetWritableRegister(instruction.Result, FpScratch0);
                EmitFloatingR(SelectFloatingArithmeticOpcode(op, floatType), dst, left, right);
                StoreWritableRegisterIfSpilled(instruction.Result, dst);
                return;
            }

            if (op is "==" or "!=" or "<" or ">" or "<=" or ">=")
            {
                var dst = GetWritableRegister(instruction.Result, GpScratch0);
                EmitFloatingRelation(op, floatType, dst, left, right);
                StoreWritableRegisterIfSpilled(instruction.Result, dst);
                return;
            }

            throw Unsupported(instruction, $"Unsupported floating-point binary operator '{op}'.");
        }

        private QualifiedType SelectFloatingOperationType(QualifiedType left, QualifiedType right, QualifiedType result)
        {
            if (IsFloat64(left) || IsFloat64(right) || IsFloat64(result))
                return IsFloat64(left) ? left : IsFloat64(right) ? right : result;
            if (IsFloat32(left) || IsFloat32(right) || IsFloat32(result))
                return IsFloat32(left) ? left : IsFloat32(right) ? right : result;
            throw new InvalidOperationException("Expected at least one floating-point operand.");
        }

        private MachineRegister LoadOperandAsFloating(LirOperand operand, QualifiedType floatType, MachineRegister destination, LirInstruction instruction)
        {
            if (IsFloatType(operand.Type))
            {
                var source = LoadOperand(operand, destination);
                if (SameBuiltinFloatingType(operand.Type, floatType))
                    return source;
                if (source != destination)
                    MoveRegister(destination, source);
                EmitFloatingPrecisionConversion(destination, destination, operand.Type, floatType, instruction);
                return destination;
            }

            if (IsIntegerLike(operand.Type))
            {
                var source = LoadOperand(operand, GpScratch0);
                EmitIntegerToFloat(destination, source, operand.Type, floatType, instruction);
                return destination;
            }

            throw Unsupported(instruction, "Cannot convert operand to floating-point for binary operation.");
        }

        private void EmitFloatingRelation(string op, QualifiedType type, MachineRegister destination, MachineRegister left, MachineRegister right)
        {
            switch (op)
            {
                case "==":
                    EmitFloatingCompare(IsFloat32(type) ? RVInstrKind.FeqS : RVInstrKind.FeqD, destination, left, right);
                    return;
                case "!=":
                    EmitFloatingCompare(IsFloat32(type) ? RVInstrKind.FeqS : RVInstrKind.FeqD, destination, left, right);
                    EmitImm(RVInstrKind.Xori, destination, destination, 1);
                    return;
                case "<":
                    EmitFloatingCompare(IsFloat32(type) ? RVInstrKind.FltS : RVInstrKind.FltD, destination, left, right);
                    return;
                case ">":
                    EmitFloatingCompare(IsFloat32(type) ? RVInstrKind.FltS : RVInstrKind.FltD, destination, right, left);
                    return;
                case "<=":
                    EmitFloatingCompare(IsFloat32(type) ? RVInstrKind.FleS : RVInstrKind.FleD, destination, left, right);
                    return;
                case ">=":
                    EmitFloatingCompare(IsFloat32(type) ? RVInstrKind.FleS : RVInstrKind.FleD, destination, right, left);
                    return;
                default:
                    throw new InvalidOperationException("Invalid floating-point relation operator.");
            }
        }

        private void EmitMultiplyAdd(LirInstruction instruction)
        {
            LirVirtualRegister result = instruction.Result!;
            RVRegister left = ToFloatRegister(LoadOperand(instruction.Operands[0], FpScratch0));
            RVRegister right = ToFloatRegister(LoadOperand(instruction.Operands[1], FpScratch1));
            RVRegister addend = ToFloatRegister(LoadOperand(instruction.Operands[2], FpScratch2));
            MachineRegister destination = GetWritableRegister(result, FpScratch0);
            // The names of the negated forms negate the whole of a * b + c and a * b - c
            RVInstrKind opcode = (instruction.TreeCode, IsFloat32(result.Type)) switch
            {
                (GimpleTreeCode.FmaExpr, true) => RVInstrKind.FmaddS,
                (GimpleTreeCode.FmaExpr, false) => RVInstrKind.FmaddD,
                (GimpleTreeCode.FmsExpr, true) => RVInstrKind.FmsubS,
                (GimpleTreeCode.FmsExpr, false) => RVInstrKind.FmsubD,
                (GimpleTreeCode.FnmaExpr, true) => RVInstrKind.FnmsubS,
                (GimpleTreeCode.FnmaExpr, false) => RVInstrKind.FnmsubD,
                (GimpleTreeCode.FnmsExpr, true) => RVInstrKind.FnmaddS,
                (GimpleTreeCode.FnmsExpr, false) => RVInstrKind.FnmaddD,
                _ => throw Unsupported(instruction, "Unsupported multiply-add"),
            };
            Emit(new RVInstruction(opcode, ToFloatRegister(destination), left, right, rs3: addend));
            StoreWritableRegisterIfSpilled(result, destination);
        }

        private static RVInstrKind SelectFloatingArithmeticOpcode(string op, QualifiedType type)
        {
            var single = IsFloat32(type);
            return op switch
            {
                "+" => single ? RVInstrKind.FaddS : RVInstrKind.FaddD,
                "-" => single ? RVInstrKind.FsubS : RVInstrKind.FsubD,
                "*" => single ? RVInstrKind.FmulS : RVInstrKind.FmulD,
                "/" => single ? RVInstrKind.FdivS : RVInstrKind.FdivD,
                _ => throw new InvalidOperationException("Invalid floating-point arithmetic operator."),
            };
        }

        private bool TryEmitPointerBinary(LirInstruction instruction)
        {
            var lhsType = instruction.Operands[0].Type;
            var rhsType = instruction.Operands[1].Type;
            var resultType = instruction.Result!.Type;
            var op = instruction.Operator;

            if (op == "+" && IsPointerLike(lhsType) && IsIntegerLike(rhsType))
            {
                var dst = GetWritableRegister(instruction.Result, GpScratch0);
                var ptr = LoadOperand(instruction.Operands[0], GpScratch1);
                if (TryGetScaledPointerImmediate(instruction.Operands[1], PointerScale(lhsType), negate: false, out var offset))
                {
                    EmitImm(RVInstrKind.Addi, dst, ptr, offset);
                }
                else
                {
                    EmitAddScaledIndex(dst, ptr, instruction.Operands[1], PointerScale(lhsType), GpScratch2, GpScratch3);
                }
                StoreWritableRegisterIfSpilled(instruction.Result, dst);
                return true;
            }

            if (op == "+" && IsIntegerLike(lhsType) && IsPointerLike(rhsType))
            {
                var dst = GetWritableRegister(instruction.Result, GpScratch0);
                var ptr = LoadOperand(instruction.Operands[1], GpScratch1);
                if (TryGetScaledPointerImmediate(instruction.Operands[0], PointerScale(rhsType), negate: false, out var offset))
                {
                    EmitImm(RVInstrKind.Addi, dst, ptr, offset);
                }
                else
                {
                    EmitAddScaledIndex(dst, ptr, instruction.Operands[0], PointerScale(rhsType), GpScratch2, GpScratch3);
                }
                StoreWritableRegisterIfSpilled(instruction.Result, dst);
                return true;
            }

            if (op == "-" && IsPointerLike(lhsType) && IsIntegerLike(rhsType))
            {
                var dst = GetWritableRegister(instruction.Result, GpScratch0);
                var ptr = LoadOperand(instruction.Operands[0], GpScratch1);
                if (TryGetScaledPointerImmediate(instruction.Operands[1], PointerScale(lhsType), negate: true, out var offset))
                {
                    EmitImm(RVInstrKind.Addi, dst, ptr, offset);
                }
                else
                {
                    var index = LoadPointerIndex(instruction.Operands[1], GpScratch2);
                    var scaled = ScaleIndex(GpScratch2, index, PointerScale(lhsType), GpScratch3);
                    Emit(RVInstruction.R(RVInstrKind.Sub, ToRegister(dst), ToRegister(ptr), ToRegister(scaled)));
                }
                StoreWritableRegisterIfSpilled(instruction.Result, dst);
                return true;
            }

            if (op == "-" && IsPointerLike(lhsType) && IsPointerLike(rhsType))
            {
                var dst = GetWritableRegister(instruction.Result, GpScratch0);
                var left = LoadOperand(instruction.Operands[0], GpScratch1);
                var right = LoadOperand(instruction.Operands[1], GpScratch2);
                Emit(RVInstruction.R(RVInstrKind.Sub, ToRegister(dst), ToRegister(left), ToRegister(right)));
                var scale = PointerScale(lhsType);
                if (scale > 1)
                    DivideRegisterByScale(dst, scale, GpScratch3);
                StoreWritableRegisterIfSpilled(instruction.Result, dst);
                return true;
            }

            if ((op == "==" || op == "!=") && IsPointerLike(lhsType) && IsPointerLike(rhsType))
            {
                var dst = GetWritableRegister(instruction.Result, GpScratch0);
                if (TryEmitPointerEqualityImmediate(instruction, dst))
                {
                    StoreWritableRegisterIfSpilled(instruction.Result, dst);
                    return true;
                }
                var left = LoadOperand(instruction.Operands[0], GpScratch1);
                var right = LoadOperand(instruction.Operands[1], GpScratch2);
                EmitEquality(dst, left, right, op == "==");
                StoreWritableRegisterIfSpilled(instruction.Result, dst);
                return true;
            }

            return false;
        }

        private bool TryGetScaledPointerImmediate(LirOperand operand, int scale, bool negate, out int immediate)
        {
            if (!IsIntegerImmediate(operand))
            {
                immediate = 0;
                return false;
            }

            var operationBits = _owner._target.RegisterSize * 8;
            var bits = GetIntegerImmediateBits(operand, operationBits);
            var scaled = MaskIntegerBits(unchecked(bits * (ulong)scale), operationBits);
            if (negate)
                scaled = MaskIntegerBits(unchecked(0UL - scaled), operationBits);
            return TryEncodeSignedImmediate12(scaled, operationBits, out immediate);
        }

        private bool TryEmitPointerEqualityImmediate(LirInstruction instruction, MachineRegister dst)
        {
            var leftOperand = instruction.Operands[0];
            var rightOperand = instruction.Operands[1];
            if (!IsIntegerImmediate(rightOperand) && IsIntegerImmediate(leftOperand))
                (leftOperand, rightOperand) = (rightOperand, leftOperand);
            if (!IsIntegerImmediate(rightOperand)
                || !TryGetSignedImmediate12(rightOperand, _owner._target.RegisterSize * 8, out var immediate))
                return false;

            EmitEqualityImmediate(dst, LoadOperand(leftOperand, GpScratch1), immediate, instruction.Operator == "==");
            return true;
        }

        private void EmitIntegerBinary(LirInstruction instruction, MachineRegister dst)
        {
            if (TryEmitIntegerBinaryImmediate(instruction, dst) || TryEmitShiftedOne(instruction, dst))
                return;

            var left = LoadIntegerSourceOperand(instruction.Operands[0], GpScratch1);
            var right = LoadIntegerSourceOperand(instruction.Operands[1], GpScratch2);
            EmitIntegerBinaryRegisters(instruction, dst, left, right);
        }

        private bool TryEmitShiftedOne(LirInstruction instruction, MachineRegister dst)
        {
            LirOperand one = instruction.Operands[0];
            LirOperand amount = instruction.Operands[1];
            if (!_owner._machineTarget.HasB || instruction.Operator != "<<" || !IsIntegerImmediate(one) || GetIntegerImmediateBits(one, 64) != 1 ||
                amount.Kind != LirOperandKind.Register || _owner._target.Is64Bit && SizeOf(one.Type) <= 4 && !_lowBits.IsLowBitsOnly(instruction.Result!))
            {
                return false;
            }
            Emit(RVInstruction.R(RVInstrKind.Bset, ToRegister(dst), RVRegister.X0, ToRegister(LoadOperand(amount, GpScratch2))));
            return true;
        }

        private bool TryEmitIntegerBinaryImmediate(LirInstruction instruction, MachineRegister dst)
        {
            var leftOperand = instruction.Operands[0];
            var rightOperand = instruction.Operands[1];
            var op = instruction.Operator;

            if (op is "/" or "%" && TryEmitMagicDivide(instruction, dst, leftOperand))
                return true;

            if (rightOperand.Kind != LirOperandKind.Immediate && leftOperand.Kind == LirOperandKind.Immediate)
            {
                if (op is "+" or "&" or "|" or "^" or "==" or "!=")
                {
                    (leftOperand, rightOperand) = (rightOperand, leftOperand);
                }
                else
                {
                    var swappedRelation = op switch
                    {
                        "<" => ">",
                        "<=" => ">=",
                        ">" => "<",
                        ">=" => "<=",
                        _ => null,
                    };
                    if (swappedRelation is null)
                        return false;
                    (leftOperand, rightOperand) = (rightOperand, leftOperand);
                    op = swappedRelation;
                }
            }

            if (!IsIntegerImmediate(rightOperand))
                return false;

            var signed = IsSignedIntegerType(instruction.Operands[0].Type) || IsSignedIntegerType(instruction.Operands[1].Type);
            bool wordOp = IsWordOperation(instruction);
            var operationBits = wordOp ? 32 : _owner._target.RegisterSize * 8;

            switch (op)
            {
                case "+":
                    if (!TryGetSignedImmediate12(rightOperand, operationBits, out var addImmediate))
                        return false;
                    EmitImm(wordOp ? RVInstrKind.Addiw : RVInstrKind.Addi, dst, LoadOperand(leftOperand, GpScratch1), addImmediate);
                    return true;
                case "-":
                    if (!TryGetNegatedSignedImmediate12(rightOperand, operationBits, out var subtractImmediate))
                        return false;
                    EmitImm(wordOp ? RVInstrKind.Addiw : RVInstrKind.Addi, dst, LoadOperand(leftOperand, GpScratch1), subtractImmediate);
                    return true;
                case "&":
                case "|":
                case "^":
                    if (!TryGetSignedImmediate12(rightOperand, operationBits, out var bitwiseImmediate))
                    {
                        ulong bitwiseBits = GetIntegerImmediateBits(rightOperand, operationBits);
                        return TryEmitSingleBit(op, dst, leftOperand, bitwiseBits, operationBits) ||
                               op == "&" && TryEmitBitMask(dst, leftOperand, bitwiseBits, wordOp, operationBits);
                    }
                    var bitwiseOpcode = op == "&" ? RVInstrKind.Andi : op == "|" ? RVInstrKind.Ori : RVInstrKind.Xori;
                    EmitImm(bitwiseOpcode, dst, LoadOperand(leftOperand, GpScratch1), bitwiseImmediate);
                    return true;
                case "*":
                    return TryEmitMultiplyByConstant(dst, leftOperand, unchecked((long)GetIntegerImmediateBits(rightOperand, operationBits)), wordOp, operationBits, instruction.Result!);
                case "<<":
                case ">>":
                    // A shift takes no usual arithmetic conversions: only the left operand decides
                    // its width and whether the right shift is arithmetic
                    var shiftWord = _owner._target.Is64Bit && SizeOf(instruction.Operands[0].Type) <= 4;
                    var shiftBits = shiftWord ? 32 : _owner._target.RegisterSize * 8;
                    var shiftAmount = GetShiftImmediate(rightOperand, shiftBits);
                    var shiftSigned = IsSignedIntegerType(instruction.Operands[0].Type);
                    var shiftOpcode = op == "<<"
                        ? (shiftWord ? RVInstrKind.Slliw : RVInstrKind.Slli)
                        : shiftSigned
                            ? (shiftWord ? RVInstrKind.Sraiw : RVInstrKind.Srai)
                            : (shiftWord ? RVInstrKind.Srliw : RVInstrKind.Srli);
                    EmitShiftImmediate(shiftOpcode, dst, LoadOperand(leftOperand, GpScratch1), shiftAmount);
                    return true;
                case "rotr":
                    // Only the rotated value decides the width, the count can be of any type
                    var rotateWord = _owner._target.Is64Bit && SizeOf(leftOperand.Type) <= 4;
                    EmitShiftImmediate(rotateWord ? RVInstrKind.Roriw : RVInstrKind.Rori, dst, LoadOperand(leftOperand, GpScratch1),
                        GetShiftImmediate(rightOperand, rotateWord ? 32 : _owner._target.RegisterSize * 8));
                    return true;
                case "==":
                case "!=":
                    if (!TryGetCanonicalImmediate12(rightOperand, out var equalityImmediate))
                        return false;
                    EmitEqualityImmediate(dst, LoadOperand(leftOperand, GpScratch1), equalityImmediate, op == "==");
                    return true;
                case "<":
                case ">=":
                    if (!TryGetCanonicalImmediate12(rightOperand, out var relationImmediate))
                        return false;
                    EmitImm(signed ? RVInstrKind.Slti : RVInstrKind.Sltiu, dst, LoadOperand(leftOperand, GpScratch1), relationImmediate);
                    if (op == ">=")
                        EmitImm(RVInstrKind.Xori, dst, dst, 1);
                    return true;
                case "<=":
                case ">":
                    if (!TryGetCanonicalImmediate12(rightOperand, out var boundImmediate)
                        || !TryGetComparisonSuccessorImmediate(boundImmediate, signed, out var successorImmediate))
                        return false;
                    EmitImm(signed ? RVInstrKind.Slti : RVInstrKind.Sltiu, dst, LoadOperand(leftOperand, GpScratch1), successorImmediate);
                    if (op == ">")
                        EmitImm(RVInstrKind.Xori, dst, dst, 1);
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>Replaces a division by a constant with a multiply by its reciprocal</summary>
        private bool TryEmitMagicDivide(LirInstruction instruction, MachineRegister dst, LirOperand leftOperand)
        {
            if (instruction.Operator is not "/" and not "%")
                return false;
            if (!LirStrengthReduction.TryGetMagicDivisor(instruction, _owner._target, out var magic))
                return false;

            RequireM(instruction);
            var signed = IsSignedIntegerType(instruction.Operands[0].Type);
            var wordOp = _owner._target.Is64Bit && SizeOf(instruction.Operands[0].Type) <= 4;
            var bits = wordOp ? 32 : _owner._target.RegisterSize * 8;

            // dst is written last, the dividend may share its register
            var dividend = LoadOperand(leftOperand, GpScratch1);
            if (wordOp)
                dividend = ExtendOperandToWidth(dividend, instruction.Operands[0].Type, 64, GpScratch1);

            var quotient = GpScratch2;
            LoadImmediate(GpScratch3, magic.Multiplier);
            if (wordOp)
            {
                // Both halves sit widened by their signedness in a full register, so one 64-bit multiply holds the product
                Emit(RVInstruction.R(RVInstrKind.Mul, ToRegister(quotient), ToRegister(dividend), ToRegister(GpScratch3)));
                EmitShiftImmediate(signed ? RVInstrKind.Srai : RVInstrKind.Srli, quotient, quotient, 32);
            }
            else
            {
                Emit(RVInstruction.R(signed ? RVInstrKind.Mulh : RVInstrKind.Mulhu, ToRegister(quotient), ToRegister(dividend), ToRegister(GpScratch3)));
            }

            var add = wordOp ? RVInstrKind.Addw : RVInstrKind.Add;
            var sub = wordOp ? RVInstrKind.Subw : RVInstrKind.Sub;
            if (signed)
            {
                if (magic.AddDividend)
                    Emit(RVInstruction.R(add, ToRegister(quotient), ToRegister(quotient), ToRegister(dividend)));
                else if (magic.SubtractDividend)
                    Emit(RVInstruction.R(sub, ToRegister(quotient), ToRegister(quotient), ToRegister(dividend)));
                if (magic.Shift != 0)
                    EmitShiftImmediate(wordOp ? RVInstrKind.Sraiw : RVInstrKind.Srai, quotient, quotient, magic.Shift);
                EmitShiftImmediate(wordOp ? RVInstrKind.Srliw : RVInstrKind.Srli, GpScratch3, quotient, bits - 1);
                Emit(RVInstruction.R(add, ToRegister(quotient), ToRegister(quotient), ToRegister(GpScratch3)));
            }
            else if (magic.AddDividend)
            {
                Emit(RVInstruction.R(sub, ToRegister(GpScratch3), ToRegister(dividend), ToRegister(quotient)));
                EmitShiftImmediate(wordOp ? RVInstrKind.Srliw : RVInstrKind.Srli, GpScratch3, GpScratch3, 1);
                Emit(RVInstruction.R(add, ToRegister(quotient), ToRegister(quotient), ToRegister(GpScratch3)));
                EmitShiftImmediate(wordOp ? RVInstrKind.Srliw : RVInstrKind.Srli, quotient, quotient, magic.Shift - 1);
            }
            else if (magic.Shift != 0)
            {
                EmitShiftImmediate(wordOp ? RVInstrKind.Srliw : RVInstrKind.Srli, quotient, quotient, magic.Shift);
            }

            if (instruction.Operator == "%")
            {
                LoadImmediate(GpScratch3, ConvertIntegerConstant(instruction.Operands[1].Immediate));
                Emit(RVInstruction.R(wordOp ? RVInstrKind.Mulw : RVInstrKind.Mul, ToRegister(quotient), ToRegister(quotient), ToRegister(GpScratch3)));
                Emit(RVInstruction.R(sub, ToRegister(dst), ToRegister(dividend), ToRegister(quotient)));
                return true;
            }

            Emit(RVInstruction.R(add, ToRegister(dst), ToRegister(quotient), RVRegister.X0));
            return true;
        }

        // Bit 31 of a word is left out, since the copies of it above would go stale
        // A word product ends in a *w form, or in a shNadd the result normalization sign-extends, one operation more than two shNadd may take
        private bool TryEmitMultiplyByConstant(MachineRegister dst, LirOperand leftOperand, long multiplier, bool wordOp, int bits, LirVirtualRegister result)
        {
            if (bits == 32 && multiplier >= 1L << 31 || !TryPlanMultiply(multiplier, _owner._machineTarget.HasB, out MultiplyPlan plan) ||
                wordOp && plan.SecondShift != 0 && !_lowBits.IsLowBitsOnly(result))
            {
                return false;
            }
            EmitMultiply(dst, LoadOperand(leftOperand, GpScratch1), plan, wordOp, GpScratch2);
            return true;
        }

        private void EmitMultiply(MachineRegister destination, MachineRegister source, MultiplyPlan plan, bool wordOp, MachineRegister scratch)
        {
            bool hasB = _owner._machineTarget.HasB;
            if (plan.Odd != 1)
            {
                bool single = plan.SecondShift == 0;
                MachineRegister first = single ? destination : scratch;
                if (hasB && plan.FirstShift <= 3 && !plan.FirstSubtracts)
                {
                    Emit(RVInstruction.R(ShiftAddOpcode(plan.FirstShift), ToRegister(first), ToRegister(source), ToRegister(source)));
                }
                else
                {
                    EmitShiftImmediate(RVInstrKind.Slli, scratch, source, plan.FirstShift);
                    RVInstrKind opcode = plan.FirstSubtracts ? wordOp && single ? RVInstrKind.Subw : RVInstrKind.Sub : wordOp && single ? RVInstrKind.Addw : RVInstrKind.Add;
                    Emit(RVInstruction.R(opcode, ToRegister(first), ToRegister(scratch), ToRegister(source)));
                }
                if (!single)
                    Emit(RVInstruction.R(ShiftAddOpcode(plan.SecondShift), ToRegister(destination), ToRegister(scratch), ToRegister(plan.SecondFromFirst ? scratch : source)));
                source = destination;
            }
            if (plan.FinalShift != 0)
                EmitShiftImmediate(wordOp ? RVInstrKind.Slliw : RVInstrKind.Slli, destination, source, plan.FinalShift);
        }

        private static RVInstrKind ShiftAddOpcode(int shift)
            => shift switch
            {
                1 => RVInstrKind.Sh1Add,
                2 => RVInstrKind.Sh2Add,
                _ => RVInstrKind.Sh3Add,
            };

        private bool TryEmitSingleBit(string op, MachineRegister dst, LirOperand leftOperand, ulong immediate, int bits)
        {
            ulong bit = op == "&" ? MaskIntegerBits(~immediate, bits) : immediate;
            if (!_owner._machineTarget.HasB || !BitOperations.IsPow2(bit) || bits == 32 && _owner._target.Is64Bit && bit == 1UL << 31)
                return false;

            RVInstrKind opcode = op == "&" ? RVInstrKind.Bclri : op == "|" ? RVInstrKind.Bseti : RVInstrKind.Binvi;
            EmitShiftImmediate(opcode, dst, LoadOperand(leftOperand, GpScratch1), BitOperations.TrailingZeroCount(bit));
            return true;
        }

        private bool TryEmitBitMask(MachineRegister dst, LirOperand leftOperand, ulong mask, bool wordOp, int bits)
        {
            if (!TryGetBitRun(mask, bits, out int shift, out bool keepsLow))
                return false;

            if (keepsLow)
                ExtendIntegerRegister(dst, LoadOperand(leftOperand, GpScratch1), IntegerRepresentationFact.ZeroExtended(shift));
            else
                EmitClearLowBits(dst, LoadOperand(leftOperand, GpScratch1), shift, wordOp, bits);
            return true;
        }

        private void EmitClearLowBits(MachineRegister destination, MachineRegister source, int shift, bool wordOp, int bits)
        {
            var mask = -(1L << shift);
            if (FitsSignedImmediate(mask, 12))
            {
                EmitImm(RVInstrKind.Andi, destination, source, (int)mask);
                return;
            }
            EmitShiftImmediate(wordOp ? RVInstrKind.Srliw : RVInstrKind.Srli, destination, source, shift);
            EmitShiftImmediate(wordOp ? RVInstrKind.Slliw : RVInstrKind.Slli, destination, destination, shift);
        }

        private bool IsWordOperation(LirInstruction instruction)
            => _owner._target.Is64Bit &&
               (Math.Max(SizeOf(instruction.Operands[0].Type), SizeOf(instruction.Operands[1].Type)) <= 4 ||
                instruction.Operator is "+" or "-" or "*" && instruction.Result is LirVirtualRegister result && _lowBits.Of(result) <= 32);

        private void EmitIntegerBinaryRegisters(LirInstruction instruction, MachineRegister dst, MachineRegister left, MachineRegister right)
        {
            var signed = IsSignedIntegerType(instruction.Operands[0].Type) || IsSignedIntegerType(instruction.Operands[1].Type);
            bool wordOp = IsWordOperation(instruction);
            var shiftWord = _owner._target.Is64Bit && SizeOf(instruction.Operands[0].Type) <= 4;
            switch (instruction.Operator)
            {
                case "+": Emit(RVInstruction.R(wordOp ? RVInstrKind.Addw : RVInstrKind.Add, ToRegister(dst), ToRegister(left), ToRegister(right))); return;
                case "-": Emit(RVInstruction.R(wordOp ? RVInstrKind.Subw : RVInstrKind.Sub, ToRegister(dst), ToRegister(left), ToRegister(right))); return;
                case "*": RequireM(instruction); Emit(RVInstruction.R(wordOp ? RVInstrKind.Mulw : RVInstrKind.Mul, ToRegister(dst), ToRegister(left), ToRegister(right))); return;
                case "h*": RequireM(instruction); Emit(RVInstruction.R(signed ? RVInstrKind.Mulh : RVInstrKind.Mulhu, ToRegister(dst), ToRegister(left), ToRegister(right))); return;
                case "/":
                    RequireM(instruction); Emit(RVInstruction.R(signed
                    ? (wordOp ? RVInstrKind.Divw : RVInstrKind.Div)
                    : (wordOp ? RVInstrKind.Divuw : RVInstrKind.Divu), ToRegister(dst), ToRegister(left), ToRegister(right))); return;
                case "%":
                    RequireM(instruction); Emit(RVInstruction.R(signed
                    ? (wordOp ? RVInstrKind.Remw : RVInstrKind.Rem)
                    : (wordOp ? RVInstrKind.Remuw : RVInstrKind.Remu), ToRegister(dst), ToRegister(left), ToRegister(right))); return;
                case "&": Emit(RVInstruction.R(RVInstrKind.And, ToRegister(dst), ToRegister(left), ToRegister(right))); return;
                case "|": Emit(RVInstruction.R(RVInstrKind.Or, ToRegister(dst), ToRegister(left), ToRegister(right))); return;
                case "^": Emit(RVInstruction.R(RVInstrKind.Xor, ToRegister(dst), ToRegister(left), ToRegister(right))); return;
                case "<<": Emit(RVInstruction.R(shiftWord ? RVInstrKind.Sllw : RVInstrKind.Sll, ToRegister(dst), ToRegister(left), ToRegister(right))); return;
                case ">>":
                    // Only the left operand decides whether the right shift is arithmetic
                    Emit(RVInstruction.R(IsSignedIntegerType(instruction.Operands[0].Type)
                    ? (shiftWord ? RVInstrKind.Sraw : RVInstrKind.Sra)
                    : (shiftWord ? RVInstrKind.Srlw : RVInstrKind.Srl), ToRegister(dst), ToRegister(left), ToRegister(right))); return;
                case "rotl":
                case "rotr":
                    var rotateWord = _owner._target.Is64Bit && SizeOf(instruction.Operands[0].Type) <= 4;
                    Emit(RVInstruction.R(instruction.Operator == "rotl"
                    ? (rotateWord ? RVInstrKind.Rolw : RVInstrKind.Rol)
                    : (rotateWord ? RVInstrKind.Rorw : RVInstrKind.Ror), ToRegister(dst), ToRegister(left), ToRegister(right))); return;
                case "==": EmitEquality(dst, left, right, equal: true); return;
                case "!=": EmitEquality(dst, left, right, equal: false); return;
                case "<": EmitLessThan(dst, left, right, signed); return;
                case ">": EmitLessThan(dst, right, left, signed); return;
                case "<=": EmitLessThan(dst, right, left, signed); EmitImm(RVInstrKind.Xori, dst, dst, 1); return;
                case ">=": EmitLessThan(dst, left, right, signed); EmitImm(RVInstrKind.Xori, dst, dst, 1); return;
                default: throw Unsupported(instruction, $"Unsupported binary operator '{instruction.Operator}'.");
            }
        }

        private void EmitEqualityImmediate(MachineRegister dst, MachineRegister left, int immediate, bool equal)
        {
            if (immediate == 0)
            {
                if (equal)
                    EmitImm(RVInstrKind.Sltiu, dst, left, 1);
                else
                    Emit(RVInstruction.R(RVInstrKind.Sltu, ToRegister(dst), RVRegister.X0, ToRegister(left)));
                return;
            }

            EmitImm(RVInstrKind.Xori, dst, left, immediate);
            if (equal)
                EmitImm(RVInstrKind.Sltiu, dst, dst, 1);
            else
                Emit(RVInstruction.R(RVInstrKind.Sltu, ToRegister(dst), RVRegister.X0, ToRegister(dst)));
        }

        private static bool IsIntegerImmediate(LirOperand operand)
            => operand.Kind == LirOperandKind.Immediate && operand.Immediate is not string && !IsFloatType(operand.Type);

        private bool IsZeroIntegerImmediate(LirOperand operand)
            => IsIntegerImmediate(operand) && GetIntegerImmediateBits(operand, 64) == 0;

        private bool TryGetSignedImmediate12(LirOperand operand, int operationBits, out int immediate)
            => TryEncodeSignedImmediate12(GetIntegerImmediateBits(operand, operationBits), operationBits, out immediate);

        private bool TryGetNegatedSignedImmediate12(LirOperand operand, int operationBits, out int immediate)
        {
            var bits = GetIntegerImmediateBits(operand, operationBits);
            var negated = MaskIntegerBits(unchecked(0UL - bits), operationBits);
            return TryEncodeSignedImmediate12(negated, operationBits, out immediate);
        }

        private ulong GetIntegerImmediateBits(LirOperand operand, int operationBits)
        {
            if (!IsIntegerImmediate(operand))
                throw new InvalidOperationException("Expected integer immediate operand.");

            var registerBits = _owner._target.RegisterSize * 8;
            var raw = unchecked((ulong)ConvertIntegerConstant(operand.Immediate));
            if (IsIntegerLike(operand.Type))
            {
                var typeBits = checked(SizeOf(operand.Type) * 8);
                if (typeBits > 0 && typeBits < registerBits)
                {
                    var typeMask = (1UL << typeBits) - 1;
                    raw &= typeMask;
                    if (IsSignedIntegerType(operand.Type) && (raw & (1UL << (typeBits - 1))) != 0)
                        raw |= ~typeMask;
                }
            }

            return MaskIntegerBits(raw, operationBits);
        }

        private int GetShiftImmediate(LirOperand operand, int operationBits)
            => (int)(GetIntegerImmediateBits(operand, operationBits) & (ulong)(operationBits - 1));

        private static bool TryEncodeSignedImmediate12(ulong bits, int operationBits, out int immediate)
        {
            bits = MaskIntegerBits(bits, operationBits);
            var low = (int)(bits & 0xfffUL);
            immediate = (low & 0x800) != 0 ? low - 0x1000 : low;
            return MaskIntegerBits(unchecked((ulong)(long)immediate), operationBits) == bits;
        }

        private static bool TryGetComparisonSuccessorImmediate(int immediate, bool signed, out int successor)
        {
            if (!signed && immediate == -1)
            {
                successor = 0;
                return false;
            }

            var candidate = (long)immediate + 1;
            if (!FitsSignedImmediate(candidate, 12))
            {
                successor = 0;
                return false;
            }

            successor = (int)candidate;
            return true;
        }

        private static ulong MaskIntegerBits(ulong value, int bits)
            => bits >= 64 ? value : value & ((1UL << bits) - 1);

        private void EmitEquality(MachineRegister dst, MachineRegister left, MachineRegister right, bool equal)
        {
            Emit(RVInstruction.R(RVInstrKind.Xor, ToRegister(dst), ToRegister(left), ToRegister(right)));
            if (equal)
                EmitImm(RVInstrKind.Sltiu, dst, dst, 1);
            else
                Emit(RVInstruction.R(RVInstrKind.Sltu, ToRegister(dst), RVRegister.X0, ToRegister(dst)));
        }

        private void EmitLessThan(MachineRegister dst, MachineRegister left, MachineRegister right, bool signed)
            => Emit(RVInstruction.R(signed ? RVInstrKind.Slt : RVInstrKind.Sltu, ToRegister(dst), ToRegister(left), ToRegister(right)));

        private void RequireM(LirInstruction instruction)
        {
            if (!_owner._machineTarget.HasM)
                throw Unsupported(instruction, "Integer multiply/divide/remainder requires M extension.");
        }

        private void EmitConvert(LirInstruction instruction)
        {
            if (instruction.Result is null)
                return;
            if (instruction.Operands.Length == 0)
                throw Unsupported(instruction, "Conversion instruction has no source operand.");
            if (TryEmitBitcast(instruction))
                return;
            if (IsFloatType(instruction.Result.Type) || IsFloatType(instruction.Operands[0].Type))
            {
                EmitFloatingOrMixedConvert(instruction);
                return;
            }

            if (TryEmitSoftwareIntegerConvert(instruction))
                return;

            if (RequiresSoftwareScalar(instruction.Result.Type) || RequiresSoftwareScalar(instruction.Operands[0].Type))
                throw HelperRequired(instruction, SelectConversionHelper(instruction.Operands[0].Type, instruction.Result.Type),
                    "Scalar conversion wider than one machine register is not implemented yet.");

            var dst = GetWritableRegister(instruction.Result, GpScratch0);
            var src = LoadOperand(instruction.Operands[0], GpScratch1);
            if (!_lowBits.PassesLowBits(instruction))
                src = ExtendOperandToWidth(src, instruction.Operands[0].Type, SizeOfRegisterType(instruction.Result.Type) * 8, dst);
            IntegerRepresentationFact required = CanonicalIntegerRepresentation(instruction.Result.Type);
            if (src != dst && !_lowBits.IsLowBitsOnly(instruction.Result) && required.IsKnown &&
                !IntegerRepresentationSatisfies(GetIntegerRepresentation(src), required))
            {
                ExtendIntegerRegister(dst, src, required);
            }
            else
            {
                MoveRegister(dst, src);
                NormalizeResultRegister(dst, instruction.Result);
            }
            StoreWritableRegisterIfSpilled(instruction.Result, dst);
        }

        private void EmitFloatingOrMixedConvert(LirInstruction instruction)
        {
            var srcType = instruction.Operands[0].Type;
            var dstType = instruction.Result!.Type;

            if (IsFloatType(srcType) && IsFloatType(dstType))
            {
                var dst = GetWritableRegister(instruction.Result, FpScratch0);
                var src = LoadOperand(instruction.Operands[0], FpScratch1);
                if (SameBuiltinFloatingType(srcType, dstType))
                    MoveRegister(dst, src);
                else
                    EmitFloatingPrecisionConversion(dst, src, srcType, dstType, instruction);
                StoreWritableRegisterIfSpilled(instruction.Result, dst);
                return;
            }

            if ((IsIntegerLike(srcType) || IsPointerLike(srcType)) && IsFloatType(dstType))
            {
                if (RequiresSoftwareScalar(srcType))
                    throw HelperRequired(instruction, SelectConversionHelper(srcType, dstType),
                        "Integer-to-floating conversion from scalar wider than one machine register is not implemented yet.");
                var dst = GetWritableRegister(instruction.Result, FpScratch0);
                var src = LoadOperand(instruction.Operands[0], GpScratch1);
                EmitIntegerToFloat(dst, src, srcType, dstType, instruction);
                StoreWritableRegisterIfSpilled(instruction.Result, dst);
                return;
            }

            if (IsFloatType(srcType) && (IsIntegerLike(dstType) || IsPointerLike(dstType)))
            {
                if (RequiresSoftwareScalar(dstType))
                    throw HelperRequired(instruction, SelectConversionHelper(srcType, dstType),
                        "Floating-to-integer conversion to scalar wider than one machine register is not implemented yet.");
                var dst = GetWritableRegister(instruction.Result, GpScratch0);
                var src = LoadOperand(instruction.Operands[0], FpScratch1);
                EmitFloatToInteger(dst, src, srcType, dstType, instruction);
                NormalizeIntegerRegister(dst, dstType);
                StoreWritableRegisterIfSpilled(instruction.Result, dst);
                return;
            }

            throw Unsupported(instruction, "Unsupported mixed floating-point conversion.");
        }

        private void EmitFloatingPrecisionConversion(MachineRegister destination, MachineRegister source, QualifiedType sourceType, QualifiedType destinationType, LirInstruction instruction)
        {
            RequireFloatingHardware(destinationType, instruction);
            RequireFloatingHardware(sourceType, instruction);
            if (IsFloat32(sourceType) && IsFloat64(destinationType))
            {
                EmitFloatingConvert(RVInstrKind.FcvtDS, destination, source);
                return;
            }
            if (IsFloat64(sourceType) && IsFloat32(destinationType))
            {
                EmitFloatingConvert(RVInstrKind.FcvtSD, destination, source);
                return;
            }
            throw Unsupported(instruction, "Unsupported floating-point precision conversion.");
        }

        private void EmitIntegerToFloat(MachineRegister destination, MachineRegister source, QualifiedType sourceType, QualifiedType destinationType, LirInstruction instruction)
        {
            RequireFloatingHardware(destinationType, instruction);
            var unsigned = IsUnsignedIntegerType(sourceType) || IsPointerLike(sourceType);
            var sourceSize = IsPointerLike(sourceType) ? _owner._target.PointerSize : SizeOf(sourceType);
            RVInstrKind opcode;
            if (IsFloat32(destinationType))
                opcode = sourceSize <= 4 ? (unsigned ? RVInstrKind.FcvtSWu : RVInstrKind.FcvtSW) : (unsigned ? RVInstrKind.FcvtSLu : RVInstrKind.FcvtSL);
            else if (IsFloat64(destinationType))
                opcode = sourceSize <= 4 ? (unsigned ? RVInstrKind.FcvtDWu : RVInstrKind.FcvtDW) : (unsigned ? RVInstrKind.FcvtDLu : RVInstrKind.FcvtDL);
            else
                throw HelperRequired(instruction, SelectConversionHelper(sourceType, destinationType), "Unsupported floating-point conversion.");

            if (sourceSize > _owner._target.RegisterSize)
                throw HelperRequired(instruction, SelectConversionHelper(sourceType, destinationType),
                    "Integer-to-floating conversion from scalar wider than one machine register is not implemented yet.");
            EmitFloatingConvertFromInteger(opcode, destination, source);
        }

        private void EmitFloatToInteger(MachineRegister destination, MachineRegister source, QualifiedType sourceType, QualifiedType destinationType, LirInstruction instruction)
        {
            RequireFloatingHardware(sourceType, instruction);
            var unsigned = IsUnsignedIntegerType(destinationType) || IsPointerLike(destinationType);
            var destinationSize = IsPointerLike(destinationType) ? _owner._target.PointerSize : SizeOf(destinationType);
            RVInstrKind opcode;
            if (IsFloat32(sourceType))
                opcode = destinationSize <= 4 ? (unsigned ? RVInstrKind.FcvtWuS : RVInstrKind.FcvtWS) : (unsigned ? RVInstrKind.FcvtLuS : RVInstrKind.FcvtLS);
            else if (IsFloat64(sourceType))
                opcode = destinationSize <= 4 ? (unsigned ? RVInstrKind.FcvtWuD : RVInstrKind.FcvtWD) : (unsigned ? RVInstrKind.FcvtLuD : RVInstrKind.FcvtLD);
            else
                throw HelperRequired(instruction, SelectConversionHelper(sourceType, destinationType), "Unsupported floating-point conversion.");

            if (destinationSize > _owner._target.RegisterSize)
                throw HelperRequired(instruction, SelectConversionHelper(sourceType, destinationType),
                    "Floating-to-integer conversion to scalar wider than one machine register is not implemented yet.");
            EmitFloatingConvertToInteger(opcode, destination, source);
        }

        private void EmitAddressOf(LirInstruction instruction)
        {
            if (instruction.Result is null || instruction.Address is null)
                throw Unsupported(instruction, "Invalid addressof instruction.");

            var dst = GetWritableRegister(instruction.Result, GpScratch0);
            if (instruction.IsScaledSum)
            {
                LirAddress sum = instruction.Address;
                EmitAddScaledIndex(dst, LoadOperand(sum.BaseAddress!.BaseOperand!, GpScratch1), sum.Index!, sum.Scale, GpScratch2, GpScratch3);
            }
            else
            {
                MaterializeAddress(instruction.Address, dst);
            }
            StoreWritableRegisterIfSpilled(instruction.Result, dst);
        }

        private void EmitLoad(LirInstruction instruction)
        {
            if (instruction.Result is null || instruction.Address is null)
                throw Unsupported(instruction, "Invalid load instruction.");

            if (IsAggregateType(instruction.Result.Type))
            {
                var destinationAddress = MaterializeVirtualRegisterStorageAddress(instruction.Result, GpScratch0);
                MaterializeAddress(instruction.Address, GpScratch1);
                CopyMemory(destinationAddress, GpScratch1, SizeOf(instruction.Result.Type), BlockAlignment(instruction.Result.Type));
                return;
            }

            if (RequiresStackBackedScalar(instruction.Result.Type))
            {
                var destinationAddress = MaterializeVirtualRegisterStorageAddress(instruction.Result, GpScratch0);
                var sourceAddress = BuildAddress(instruction.Address, GpScratch1, GpScratch2);
                if (sourceAddress.Offset != 0)
                {
                    AddImmediate(GpScratch1, sourceAddress.BaseRegister, sourceAddress.Offset);
                    CopyMemory(destinationAddress, GpScratch1, SizeOf(instruction.Result.Type), BlockAlignment(instruction.Result.Type));
                }
                else
                {
                    CopyMemory(destinationAddress, sourceAddress.BaseRegister, SizeOf(instruction.Result.Type), BlockAlignment(instruction.Result.Type));
                }
                return;
            }

            var dst = GetWritableRegister(instruction.Result, PreferredScratch(instruction.Result.Type, GpScratch0, FpScratch0, VecScratch0));
            var address = BuildAddress(instruction.Address, GpScratch1, GpScratch2, pcrelAccess: !IsVectorRegister(dst));
            var size = SizeOfRegisterType(instruction.Result.Type);
            bool zeroExtended = _lowBits.LoadsZeroExtended(instruction);
            bool signed = IsCanonicallySignExtended(instruction.Result.Type) && !zeroExtended;
            if (address.PcrelSymbol is not null)
                EmitPcrelAccess(IsFloatRegister(dst) ? FloatingLoadOpcode(size) : LoadOpcode(size, signed), dst, address, isStore: false);
            else
                LoadFromMemory(dst, address.BaseRegister, address.Offset, size, signed);
            if (!zeroExtended)
                NormalizeScalarRegister(dst, instruction.Result.Type);
            StoreWritableRegisterIfSpilled(instruction.Result, dst);
        }

        private void EmitAtomic(LirInstruction instruction)
        {
            LirAtomic atomic = instruction.Atomic;
            bool isSequential = atomic.Order == MemoryOrder.SequentiallyConsistent;
            switch (atomic.Operation)
            {
                case AtomicOperation.ThreadFence:
                    EmitFence(atomic.Order);
                    return;
                case AtomicOperation.Load:
                    if (isSequential)
                        EmitFence(atomic.Order);
                    EmitLoad(instruction);
                    EmitFence(MemoryOrder.Acquire);
                    return;
                case AtomicOperation.Store:
                    EmitFence(MemoryOrder.Release);
                    EmitStore(instruction);
                    if (isSequential)
                        EmitFence(atomic.Order);
                    return;
            }

            LirAddress address = instruction.Address ?? throw Unsupported(instruction, "Atomic instruction expects an address.");
            QualifiedType type = address.ElementType;
            bool isWord = SizeOf(type) == 4;
            AddressParts parts = BuildAddress(address, GpScratch0, GpScratch1);
            MachineRegister pointer = parts.BaseRegister;
            if (parts.Offset != 0)
            {
                pointer = GpScratch0;
                AddImmediate(pointer, parts.BaseRegister, parts.Offset, GpScratch1);
            }

            LirOperand operand = instruction.Operands[^1];
            MachineRegister value = IsZeroIntegerImmediate(operand) ? MachineRegister.X0 : LoadOperandAs(operand, type, GpScratch1, instruction);
            MachineRegister result = instruction.Result is null ? GpScratch2 : GetWritableRegister(instruction.Result, GpScratch2);
            bool isCompareExchange = atomic.Operation == AtomicOperation.CompareExchange;
            const TargetArchitectureFeatures Amo = TargetArchitectureFeatures.RiscVA | TargetArchitectureFeatures.RiscVZaamo | TargetArchitectureFeatures.RiscVZacas;
            if (!isCompareExchange && (_owner._target.ArchitectureFeatures & Amo) != 0)
            {
                RVInstrKind opcode = atomic.Operation switch
                {
                    AtomicOperation.Exchange => isWord ? RVInstrKind.AmoSwapW : RVInstrKind.AmoSwapD,
                    AtomicOperation.And => isWord ? RVInstrKind.AmoAndW : RVInstrKind.AmoAndD,
                    AtomicOperation.Or => isWord ? RVInstrKind.AmoOrW : RVInstrKind.AmoOrD,
                    AtomicOperation.Xor => isWord ? RVInstrKind.AmoXorW : RVInstrKind.AmoXorD,
                    _ => isWord ? RVInstrKind.AmoAddW : RVInstrKind.AmoAddD,
                };
                Emit(RVInstruction.Amo(opcode, instruction.Result is null ? RVRegister.X0 : ToRegister(result), ToRegister(pointer), ToRegister(value), atomic.IsAcquire, atomic.IsRelease));
            }
            else if (isCompareExchange && _owner._target.HasFeature(TargetArchitectureFeatures.RiscVZacas))
            {
                LoadOperandIntoAs(instruction.Operands[0], result, type, instruction);
                Emit(RVInstruction.Amo(isWord ? RVInstrKind.AmocasW : RVInstrKind.AmocasD, ToRegister(result), ToRegister(pointer), ToRegister(value), atomic.IsAcquire, atomic.IsRelease));
            }
            else
            {
                MachineRegister expected = !isCompareExchange || IsZeroIntegerImmediate(instruction.Operands[0]) ? MachineRegister.X0 : LoadOperandAs(instruction.Operands[0], type, GpScratch3, instruction);
                string retry = _owner.CreateLocalLabel(_functionLabel + "_atomic");
                string done = _owner.CreateLocalLabel(_functionLabel + "_atomic_done");
                _owner._text.DefineLabel(retry);
                Emit(RVInstruction.Amo(isWord ? RVInstrKind.LrW : RVInstrKind.LrD, ToRegister(result), ToRegister(pointer), RVRegister.X0, atomic.IsAcquire, isSequential));
                MachineRegister stored = value;
                if (isCompareExchange)
                {
                    EmitBranch(RVInstrKind.Bne, result, expected, done);
                }
                else if (atomic.Operation != AtomicOperation.Exchange)
                {
                    stored = GpScratch3;
                    RVInstrKind opcode = atomic.Operation switch
                    {
                        AtomicOperation.And => RVInstrKind.And,
                        AtomicOperation.Or => RVInstrKind.Or,
                        AtomicOperation.Xor => RVInstrKind.Xor,
                        _ => RVInstrKind.Add,
                    };
                    Emit(RVInstruction.R(opcode, ToRegister(stored), ToRegister(result), ToRegister(value)));
                }
                Emit(RVInstruction.Amo(isWord ? RVInstrKind.ScW : RVInstrKind.ScD, ToRegister(GpScratch4), ToRegister(pointer), ToRegister(stored), acquire: false, atomic.IsRelease));
                EmitBranch(RVInstrKind.Bne, GpScratch4, MachineRegister.X0, retry);
                _owner._text.DefineLabel(done);
            }

            if (instruction.Result is null)
                return;
            NormalizeIntegerRegister(result, type);
            StoreWritableRegisterIfSpilled(instruction.Result, result);
        }

        private void EmitFence(MemoryOrder order)
        {
            const int Read = 2, Write = 1;
            (int before, int after) = order switch
            {
                MemoryOrder.Acquire or MemoryOrder.Consume => (Read, Read | Write),
                MemoryOrder.Release => (Read | Write, Write),
                _ => (Read | Write, Read | Write),
            };
            Emit(new RVInstruction(RVInstrKind.Fence, immediate: before << 4 | after));
        }

        private void EmitStore(LirInstruction instruction)
        {
            if (instruction.Address is null)
                throw Unsupported(instruction, "Invalid store instruction.");
            if (instruction.Operands.Length == 0)
                throw Unsupported(instruction, "Store instruction has no source operand.");

            var storeType = instruction.Address.ElementType;
            if (IsAggregateType(storeType))
            {
                MaterializeAddress(instruction.Address, GpScratch0);
                MaterializeOperandStorageAddress(instruction.Operands[0], GpScratch1, instruction);
                CopyMemory(GpScratch0, GpScratch1, SizeOf(storeType), BlockAlignment(storeType));
                return;
            }

            if (RequiresStackBackedScalar(storeType))
            {
                var destinationAddress = BuildAddress(instruction.Address, GpScratch0, GpScratch2);
                var sourceAddress = MaterializeScalarStorageAddress(instruction.Operands[0], GpScratch1, instruction);
                if (destinationAddress.Offset != 0)
                {
                    AddImmediate(GpScratch0, destinationAddress.BaseRegister, destinationAddress.Offset);
                    CopyMemory(GpScratch0, sourceAddress, SizeOf(storeType), BlockAlignment(storeType));
                }
                else
                {
                    CopyMemory(destinationAddress.BaseRegister, sourceAddress, SizeOf(storeType), BlockAlignment(storeType));
                }
                return;
            }

            var storeSize = Math.Min(SizeOfRegisterType(storeType), SizeOf(storeType));
            var scratch = PreferredScratch(storeType, GpScratch0, FpScratch0, VecScratch0);
            var src = IsZeroIntegerImmediate(instruction.Operands[0]) && !IsFloatType(storeType) && !IsRiscVVectorType(storeType)
                ? MachineRegister.X0
                : TryLoadOperandForStore(instruction.Operands[0], storeType, storeSize, scratch, out var narrowed)
                    ? narrowed
                    : LoadOperandAs(instruction.Operands[0], storeType, scratch, instruction);
            var address = BuildAddress(instruction.Address, GpScratch1, GpScratch2, pcrelAccess: !IsVectorRegister(src));
            if (address.PcrelSymbol is not null)
                EmitPcrelAccess(IsFloatRegister(src) ? FloatingStoreOpcode(storeSize) : StoreOpcode(storeSize), src, address, isStore: true);
            else
                StoreToMemory(src, address.BaseRegister, address.Offset, storeSize);
        }

        /// <summary>Loads a value widened only as far as the store reads, since it keeps no more</summary>
        private bool TryLoadOperandForStore(
            LirOperand operand,
            QualifiedType storeType,
            int storeSize,
            MachineRegister scratch,
            out MachineRegister source)
        {
            source = default;
            if (!IsIntegerLike(operand.Type) || IsPointerLike(operand.Type) || IsFloatType(operand.Type))
                return false;
            if (!IsIntegerLike(storeType) || IsPointerLike(storeType) || IsFloatType(storeType))
                return false;
            if (RequiresSoftwareScalar(operand.Type) || RequiresSoftwareScalar(storeType))
                return false;
            if (storeSize <= 0 || storeSize > _owner._target.RegisterSize)
                return false;

            source = ExtendOperandToWidth(LoadOperand(operand, scratch), operand.Type, storeSize * 8, scratch);
            return true;
        }

        private void EmitZeroMemory(LirInstruction instruction)
        {
            if (instruction.Address is null)
                throw Unsupported(instruction, "Invalid zeromem instruction.");
            var size = instruction.Operands.Length == 0 ? SizeOf(instruction.Address.ElementType) : ImmediateToInt32(instruction.Operands[0]);
            MaterializeAddress(instruction.Address, GpScratch0);
            ZeroMemory(GpScratch0, size, BlockAlignment(instruction.Address.ElementType));
        }

        private void EmitCall(LirInstruction instruction)
        {
            if (instruction.Operands.Length == 0)
                throw Unsupported(instruction, "Call has no callee operand.");
            if (TryEmitRiscVVectorIntrinsic(instruction))
                return;

            var preservations = _allocation.GetCallPreservations(_currentInstructionPosition);
            SaveCallPreservations(preservations);
            _useCallPreservationSources = preservations.Length != 0;
            try
            {
                MarshalCallArguments(instruction, 1);
                var callee = instruction.Operands[0];
                if (instruction.IsTailCall)
                {
                    EmitTailJump(callee);
                }
                else if (TryResolveDirectCallLabel(callee, out var label))
                {
                    EmitCall(label);
                }
                else
                {
                    var target = LoadOperand(callee, GpScratch0);
                    Emit(RVInstruction.I(RVInstrKind.Jalr, RVRegister.X1, ToRegister(target), 0));
                }
                _owner.RecordUnwindCall(instruction, instruction.Target is null ? null : LabelOf(instruction.Target));
            }
            finally
            {
                _useCallPreservationSources = false;
            }

            EmitCallResult(instruction);
            RestoreCallPreservations(preservations);
        }

        // The teardown builds large offsets in t0 and t3 as the shared epilogue does, so an indirect target waits in t1 as the psABI tail sequence has it
        private void EmitTailJump(LirOperand callee)
        {
            bool direct = TryResolveDirectCallLabel(callee, out var label);
            if (!direct)
                MoveRegister(MachineRegister.X6, LoadOperand(callee, GpScratch1));
            if (_owner._text.ScratchBorrowed)
                RestoreBorrowedScratch(null);

            LirInstruction? call = _currentInstruction;
            _currentInstruction = null;
            EmitFrameTeardown();
            _currentInstruction = call;
            if (direct)
                EmitRelocatedJal(RVRegister.X0, label);
            else
                Emit(RVInstruction.I(RVInstrKind.Jalr, RVRegister.X0, RVRegister.X6, 0));
        }

        // A tail call hands its stack arguments over in the area this function's own arguments came in
        private (MachineRegister Base, int Offset) OutgoingArgument(AbiLocation location)
        {
            int offset = location.StackByteOffset(_allocationOptions.StackArgumentSlotSize);
            return _currentInstruction is LirInstruction call && call.IsTailCall
                ? (FrameBase, IncomingStackOffset(offset))
                : (Sp, _allocation.Frame.OutgoingArgumentAreaOffset + offset);
        }

        private void SaveCallPreservations(ImmutableArray<CallPreservation> preservations)
        {
            foreach (var preservation in preservations)
            {
                if (!preservation.NeedsSave)
                    continue;
                if (preservation.UsesRegister)
                {
                    MoveRegister(preservation.PreservationRegister, preservation.PhysicalRegister, VectorGroupOf(preservation.Register.Type));
                    continue;
                }

                StoreRegisterToFrame(preservation.PhysicalRegister, preservation.StackOffset, preservation.Register.Type);
            }
        }

        private void RestoreCallPreservations(ImmutableArray<CallPreservation> preservations)
        {
            foreach (var preservation in preservations)
            {
                if (!preservation.NeedsRestore)
                    continue;
                if (preservation.UsesRegister)
                {
                    MoveRegister(preservation.PhysicalRegister, preservation.PreservationRegister, VectorGroupOf(preservation.Register.Type));
                    continue;
                }

                LoadRegisterFromFrame(preservation.PhysicalRegister, preservation.StackOffset, preservation.Register.Type);
                NormalizeScalarRegister(preservation.PhysicalRegister, preservation.Register.Type);
            }
        }

        private void EmitVector(LirInstruction instruction)
        {
            VectorType type = instruction.VectorType ?? throw Unsupported(instruction, "Vector operation requires a shape");
            var shape = new VectorShape(type.ElementSize * 8, type.RegisterScaleLog2, GimpleTypes.IsFloating(type.ElementType));
            // One policy throughout the loop lets loads and arithmetic share its length configuration
            VectorPolicy policy = type.KeepsTail ? VectorPolicy.Undisturbed : VectorPolicy.Agnostic;
            if (instruction.VectorOperation == VectorOperation.Store)
            {
                var address = LoadOperand(instruction.Operands[0], GpScratch0);
                var source = LoadOperand(instruction.Operands[1], VecScratch0);
                var length = LoadOperand(instruction.Operands[2], GpScratch1);
                EmitVectorConfiguration(MachineRegister.X0, length, shape, policy);
                Emit(RVInstruction.Vs(VectorStoreOpcode(shape.ElementWidth), ToVectorRegister(source), ToRegister(address)));
                return;
            }
            LirVirtualRegister result = instruction.Result ?? throw Unsupported(instruction, "Vector operation requires a result");
            if (instruction.VectorOperation == VectorOperation.Length)
            {
                var destination = GetWritableRegister(result, GpScratch0);
                // x0 as the requested length of a register result asks for the maximum, and five bits of it fit the instruction
                if (IsIntegerImmediate(instruction.Operands[0]) && ScalarEvolution.TryGetInteger(instruction.Operands[0].Immediate, out long requested) &&
                    (requested == -1 || requested is >= 0 and <= 31))
                {
                    if (requested == -1)
                        EmitVectorConfiguration(destination, MachineRegister.X0, shape, policy);
                    else
                        EmitImmediateVectorConfiguration(destination, (int)requested, shape, policy);
                }
                else
                {
                    EmitVectorConfiguration(destination, LoadOperand(instruction.Operands[0], GpScratch1), shape, policy);
                }
                StoreWritableRegisterIfSpilled(result, destination);
                return;
            }
            if (instruction.VectorOperation == VectorOperation.Extract)
            {
                var source = LoadOperand(instruction.Operands[0], VecScratch0);
                var index = LoadOperand(instruction.Operands[1], GpScratch0);
                var length = LoadOperand(instruction.Operands[2], GpScratch1);
                var lane = ToVectorRegister(VectorScratchAt(1));
                EmitVectorConfiguration(MachineRegister.X0, length, shape, policy);
                Emit(RVInstruction.Vx(RVInstrKind.VslidedownVx, lane, ToVectorRegister(source), ToRegister(index)));
                var destination = GetWritableRegister(result, shape.IsFloating ? FpScratch0 : GpScratch0);
                Emit(RVInstruction.Vx(shape.IsFloating ? RVInstrKind.VfmvFS : RVInstrKind.VmvXs,
                    shape.IsFloating ? ToFloatRegister(destination) : ToRegister(destination), lane, RVRegister.X0));
                if (!shape.IsFloating)
                {
                    SetIntegerRepresentation(destination, IntegerRepresentationFact.SignExtended(Math.Min(shape.ElementWidth, _owner._target.RegisterSize * 8)));
                    NormalizeScalarRegister(destination, result.Type);
                }
                StoreWritableRegisterIfSpilled(result, destination);
                return;
            }
            if (instruction.VectorOperation == VectorOperation.Reduce)
            {
                var source = LoadOperand(instruction.Operands[0], VecScratch0);
                var seed = LoadOperand(instruction.Operands[1], GpScratch0);
                var length = LoadOperand(instruction.Operands[2], GpScratch1);
                var accumulator = ToVectorRegister(VectorScratchAt(1));
                EmitVectorConfiguration(MachineRegister.X0, length, shape, policy);
                Emit(RVInstruction.Vx(RVInstrKind.VmvSx, accumulator, RVRegister.V0, ToRegister(seed)));
                RVInstrKind opcode = instruction.TreeCode switch
                {
                    GimpleTreeCode.PlusExpr => RVInstrKind.VredsumVs,
                    GimpleTreeCode.BitAndExpr => RVInstrKind.VredandVs,
                    GimpleTreeCode.BitIorExpr => RVInstrKind.VredorVs,
                    GimpleTreeCode.BitXorExpr => RVInstrKind.VredxorVs,
                    _ => throw Unsupported(instruction, "Unsupported vector reduction"),
                };
                Emit(RVInstruction.Vv(opcode, accumulator, ToVectorRegister(source), accumulator));
                var destination = GetWritableRegister(result, GpScratch0);
                Emit(RVInstruction.Vx(RVInstrKind.VmvXs, ToRegister(destination), accumulator, RVRegister.X0));
                SetIntegerRepresentation(destination, IntegerRepresentationFact.SignExtended(Math.Min(shape.ElementWidth, _owner._target.RegisterSize * 8)));
                NormalizeScalarRegister(destination, result.Type);
                StoreWritableRegisterIfSpilled(result, destination);
                return;
            }
            var dst = GetWritableRegister(result, VectorScratchAt(2));
            switch (instruction.VectorOperation)
            {
                case VectorOperation.Load:
                    var address = LoadOperand(instruction.Operands[0], GpScratch0);
                    var loadLength = LoadOperand(instruction.Operands[1], GpScratch1);
                    EmitVectorConfiguration(MachineRegister.X0, loadLength, shape, policy);
                    Emit(RVInstruction.Vl(VectorLoadOpcode(shape.ElementWidth), ToVectorRegister(dst), ToRegister(address)));
                    break;
                case VectorOperation.Convert:
                    var inputType = (VectorType)instruction.Operands[0].Type.Type;
                    var input = LoadOperand(instruction.Operands[0], VecScratch0);
                    var conversionLength = LoadOperand(instruction.Operands[1], GpScratch1);
                    var converted = VectorScratchAt(2);
                    if (type.IsMask || inputType.ElementSize == type.ElementSize)
                    {
                        MoveVectorRegister(dst, input);
                        break;
                    }
                    if (inputType.ElementSize < type.ElementSize)
                    {
                        bool extendSigned = GimpleTypes.IsSigned(inputType.ElementType, _owner._target);
                        RVInstrKind extend = (type.ElementSize / inputType.ElementSize, extendSigned) switch
                        {
                            (2, true) => RVInstrKind.VsextVf2, (2, false) => RVInstrKind.VzextVf2,
                            (4, true) => RVInstrKind.VsextVf4, (4, false) => RVInstrKind.VzextVf4,
                            (8, true) => RVInstrKind.VsextVf8, (8, false) => RVInstrKind.VzextVf8,
                            _ => throw Unsupported(instruction, "Unsupported vector extension"),
                        };
                        EmitVectorConfiguration(MachineRegister.X0, conversionLength, shape, policy);
                        Emit(RVInstruction.Vv(extend, ToVectorRegister(converted), ToVectorRegister(input), RVRegister.V0));
                    }
                    else
                    {
                        int scale = inputType.RegisterScaleLog2;
                        for (int width = inputType.ElementSize / 2; width >= type.ElementSize; width /= 2)
                        {
                            EmitVectorConfiguration(MachineRegister.X0, conversionLength, new VectorShape(width * 8, --scale, false), policy);
                            Emit(RVInstruction.Vi(RVInstrKind.VnsrlWi, ToVectorRegister(converted), ToVectorRegister(input), 0));
                            input = converted;
                        }
                    }
                    MoveVectorRegister(dst, converted);
                    break;
                case VectorOperation.MaskedLoad:
                    var maskedAddress = LoadOperand(instruction.Operands[0], GpScratch0);
                    MoveVectorRegister(MaskRegister, LoadOperand(instruction.Operands[1], MaskRegister));
                    var maskedLength = LoadOperand(instruction.Operands[2], GpScratch1);
                    EmitVectorConfiguration(MachineRegister.X0, maskedLength, shape, policy);
                    Emit(RVInstruction.Vl(VectorLoadOpcode(shape.ElementWidth), ToVectorRegister(dst), ToRegister(maskedAddress), unmasked: false));
                    break;
                case VectorOperation.Compare:
                    var compareLeft = LoadOperand(instruction.Operands[0], VecScratch0);
                    var compareRight = LoadOperand(instruction.Operands[1], VectorScratchAt(1));
                    var compareLength = LoadOperand(instruction.Operands[2], GpScratch1);
                    GimpleTreeCode code = instruction.TreeCode;
                    if (code is GimpleTreeCode.GtExpr or GimpleTreeCode.GeExpr)
                        (compareLeft, compareRight) = (compareRight, compareLeft);
                    bool signed = GimpleTypes.IsSigned(type.ElementType, _owner._target);
                    RVInstrKind compare = code switch
                    {
                        GimpleTreeCode.EqExpr => shape.IsFloating ? RVInstrKind.VmfeqVv : RVInstrKind.VmseqVv,
                        GimpleTreeCode.NeExpr => shape.IsFloating ? RVInstrKind.VmfneVv : RVInstrKind.VmsneVv,
                        GimpleTreeCode.LtExpr or GimpleTreeCode.GtExpr => shape.IsFloating ? RVInstrKind.VmfltVv : signed ? RVInstrKind.VmsltVv : RVInstrKind.VmsltuVv,
                        GimpleTreeCode.LeExpr or GimpleTreeCode.GeExpr => shape.IsFloating ? RVInstrKind.VmfleVv : signed ? RVInstrKind.VmsleVv : RVInstrKind.VmsleuVv,
                        _ => throw Unsupported(instruction, "Unsupported vector comparison"),
                    };
                    EmitVectorConfiguration(MachineRegister.X0, compareLength, shape, policy);
                    Emit(RVInstruction.Vv(compare, ToVectorRegister(dst), ToVectorRegister(compareLeft), ToVectorRegister(compareRight)));
                    break;
                case VectorOperation.Select:
                    MoveVectorRegister(MaskRegister, LoadOperand(instruction.Operands[0], MaskRegister));
                    var whenTrue = LoadOperand(instruction.Operands[1], VecScratch0);
                    var whenFalse = LoadOperand(instruction.Operands[2], VectorScratchAt(1));
                    var selectLength = LoadOperand(instruction.Operands[3], GpScratch1);
                    EmitVectorConfiguration(MachineRegister.X0, selectLength, shape, policy);
                    Emit(RVInstruction.Vv(RVInstrKind.VmergeVvm, ToVectorRegister(dst), ToVectorRegister(whenFalse), ToVectorRegister(whenTrue), unmasked: false));
                    break;
                case VectorOperation.Broadcast:
                    var scalar = LoadOperand(instruction.Operands[0], shape.IsFloating ? FpScratch0 : GpScratch0);
                    var broadcastLength = LoadOperand(instruction.Operands[1], GpScratch1);
                    EmitVectorConfiguration(MachineRegister.X0, broadcastLength, shape, policy);
                    Emit(RVInstruction.Vx(shape.IsFloating ? RVInstrKind.VfmvVF : RVInstrKind.VmvVx,
                        ToVectorRegister(dst), RVRegister.V0, shape.IsFloating ? ToFloatRegister(scalar) : ToRegister(scalar)));
                    break;
                case VectorOperation.Binary:
                    var left = LoadOperand(instruction.Operands[0], VecScratch0);
                    var right = LoadOperand(instruction.Operands[1], VectorScratchAt(1));
                    MachineRegister computed = dst;
                    if (instruction.Operands.Length == 4)
                    {
                        // A reduction keeps earlier partial sums in lanes beyond this iteration's vl
                        var passthrough = LoadOperand(instruction.Operands[3], VectorScratchAt(2));
                        if (dst != passthrough && (dst == left || dst == right))
                            computed = VectorScratchAt(2);
                        MoveVectorRegister(computed, passthrough);
                    }
                    var binaryLength = LoadOperand(instruction.Operands[2], GpScratch1);
                    EmitVectorConfiguration(MachineRegister.X0, binaryLength, shape, policy);
                    RVInstrKind opcode = instruction.TreeCode switch
                    {
                        GimpleTreeCode.PlusExpr => shape.IsFloating ? RVInstrKind.VfaddVv : RVInstrKind.VaddVv,
                        GimpleTreeCode.MinusExpr => shape.IsFloating ? RVInstrKind.VfsubVv : RVInstrKind.VsubVv,
                        GimpleTreeCode.MultExpr => shape.IsFloating ? RVInstrKind.VfmulVv : RVInstrKind.VmulVv,
                        GimpleTreeCode.BitAndExpr => RVInstrKind.VandVv,
                        GimpleTreeCode.BitIorExpr => RVInstrKind.VorVv,
                        GimpleTreeCode.BitXorExpr => RVInstrKind.VxorVv,
                        _ => throw Unsupported(instruction, "Unsupported vector arithmetic"),
                    };
                    if (type.IsMask)
                        opcode = instruction.TreeCode switch
                        {
                            GimpleTreeCode.BitAndExpr => RVInstrKind.VmandMm,
                            GimpleTreeCode.BitIorExpr => RVInstrKind.VmorMm,
                            GimpleTreeCode.BitXorExpr => RVInstrKind.VmxorMm,
                            _ => throw Unsupported(instruction, "Unsupported mask arithmetic"),
                        };
                    Emit(RVInstruction.Vv(opcode, ToVectorRegister(computed), ToVectorRegister(left), ToVectorRegister(right)));
                    MoveVectorRegister(dst, computed);
                    break;
                case VectorOperation.MultiplyAdd:
                    var multiplicand = LoadOperand(instruction.Operands[0], VecScratch0);
                    var multiplier = LoadOperand(instruction.Operands[1], VectorScratchAt(1));
                    var addend = LoadOperand(instruction.Operands[2], VectorScratchAt(2));
                    MachineRegister sum = dst != addend && (dst == multiplicand || dst == multiplier) ? VectorScratchAt(2) : dst;
                    MoveVectorRegister(sum, addend);
                    var sumLength = LoadOperand(instruction.Operands[3], GpScratch1);
                    EmitVectorConfiguration(MachineRegister.X0, sumLength, shape, policy);
                    Emit(RVInstruction.Vv(instruction.TreeCode switch
                    {
                        GimpleTreeCode.FmaExpr => RVInstrKind.VfmaccVv,
                        GimpleTreeCode.FmsExpr => RVInstrKind.VfmsacVv,
                        GimpleTreeCode.FnmaExpr => RVInstrKind.VfnmsacVv,
                        GimpleTreeCode.FnmsExpr => RVInstrKind.VfnmaccVv,
                        _ => throw Unsupported(instruction, "Unsupported vector multiply-add"),
                    }, ToVectorRegister(sum), ToVectorRegister(multiplicand), ToVectorRegister(multiplier)));
                    MoveVectorRegister(dst, sum);
                    break;
                case VectorOperation.Unary:
                    var source = LoadOperand(instruction.Operands[0], VecScratch0);
                    var unaryLength = LoadOperand(instruction.Operands[1], GpScratch1);
                    EmitVectorConfiguration(MachineRegister.X0, unaryLength, shape, policy);
                    if (type.IsMask)
                        Emit(RVInstruction.Vv(RVInstrKind.VmnandMm, ToVectorRegister(dst), ToVectorRegister(source), ToVectorRegister(source)));
                    else if (instruction.TreeCode == GimpleTreeCode.BitNotExpr)
                        Emit(RVInstruction.Vi(RVInstrKind.VxorVi, ToVectorRegister(dst), ToVectorRegister(source), -1));
                    else
                        Emit(RVInstruction.Vx(RVInstrKind.VrsubVx, ToVectorRegister(dst), ToVectorRegister(source), RVRegister.X0));
                    break;
                default:
                    throw Unsupported(instruction, "Unsupported scalable vector operation");
            }
            StoreWritableRegisterIfSpilled(result, dst);
        }

        private bool TryEmitRiscVVectorIntrinsic(LirInstruction instruction)
        {
            if (!IsRiscVVectorIntrinsicCall(instruction))
                return false;

            if (!_owner._machineTarget.HasV)
                throw Unsupported(instruction, "RISC-V vector intrinsic requires the V extension.");

            var function = (FunctionSymbol)instruction.Operands[0].Symbol!;
            var name = function.Name.Substring("__riscv_".Length);

            // A reshaping intrinsic renames a value rather than computing one
            if (name.StartsWith("vreinterpret_", StringComparison.Ordinal) ||
                name.StartsWith("vlmul_ext_", StringComparison.Ordinal) ||
                name.StartsWith("vlmul_trunc_", StringComparison.Ordinal) ||
                name.StartsWith("vundefined_", StringComparison.Ordinal))
            {
                EmitVectorReshapeIntrinsic(instruction);
                return true;
            }

            if (!TryGetRiscVVectorShape(name, out var shape))
                throw Unsupported(instruction, $"Cannot determine the vector shape for intrinsic '{function.Name}'.");
            ValidateVectorFloatingPointSupport(instruction, shape);

            if (name.StartsWith("vsetvlmax_", StringComparison.Ordinal))
            {
                RequireIntrinsicOperandCount(instruction, 1);
                if (instruction.Result is null)
                    throw Unsupported(instruction, "vsetvlmax intrinsic has no result.");
                var destination = GetWritableRegister(instruction.Result, GpScratch0);
                EmitVectorConfiguration(destination, MachineRegister.X0, shape);
                StoreWritableRegisterIfSpilled(instruction.Result, destination);
                return true;
            }

            if (name.StartsWith("vsetvl_", StringComparison.Ordinal))
            {
                RequireIntrinsicOperandCount(instruction, 2);
                if (instruction.Result is null)
                    throw Unsupported(instruction, "vsetvl intrinsic has no result.");
                var avl = LoadOperand(instruction.Operands[1], GpScratch1);
                var destination = GetWritableRegister(instruction.Result, GpScratch0);
                EmitVectorConfiguration(destination, avl, shape);
                StoreWritableRegisterIfSpilled(instruction.Result, destination);
                return true;
            }

            if (name.StartsWith("vmv_v_", StringComparison.Ordinal))
            {
                EmitVectorMoveIntrinsic(instruction, name, shape);
                return true;
            }

            if (name.StartsWith("vmv_x_s_", StringComparison.Ordinal))
            {
                EmitVectorExtractIntrinsic(instruction, shape);
                return true;
            }

            if (name.StartsWith("vmv_s_x_", StringComparison.Ordinal))
            {
                EmitVectorInsertIntrinsic(instruction, shape);
                return true;
            }

            if (name.StartsWith("vfmv_f_s_", StringComparison.Ordinal))
            {
                RequireIntrinsicOperandCount(instruction, 2);
                if (instruction.Result is null)
                    throw Unsupported(instruction, "vfmv.f.s intrinsic has no result.");
                var element = LoadOperand(instruction.Operands[1], VecScratch0);
                var scalar = GetWritableRegister(instruction.Result, FpScratch0);
                EmitVectorMaxConfiguration(shape);
                Emit(RVInstruction.Vx(RVInstrKind.VfmvFS, ToFloatRegister(scalar), ToVectorRegister(element), RVRegister.X0));
                StoreWritableRegisterIfSpilled(instruction.Result, scalar);
                return true;
            }

            if (name.StartsWith("vfmv_s_f_", StringComparison.Ordinal) || name.StartsWith("vfmv_v_f_", StringComparison.Ordinal))
            {
                RequireIntrinsicOperandCount(instruction, 3);
                if (instruction.Result is null)
                    throw Unsupported(instruction, "Float vector move intrinsic has no result.");
                var scalar = LoadOperand(instruction.Operands[1], FpScratch0);
                var vl = LoadOperand(instruction.Operands[2], GpScratch1);
                var destination = GetWritableRegister(instruction.Result, VecScratch0);
                var splat = name[5] == 's' ? RVInstrKind.VfmvSF : RVInstrKind.VfmvVF;
                EmitVectorConfiguration(MachineRegister.X0, vl, shape);
                Emit(RVInstruction.Vx(splat, ToVectorRegister(destination), RVRegister.V0, ToFloatRegister(scalar)));
                StoreWritableRegisterIfSpilled(instruction.Result, destination);
                return true;
            }

            var policy = VectorPolicy.Parse(ref name);

            // The extension spellings the vector API defines in terms of an add or a shift
            if (name.StartsWith("vwcvt_x_x_v_", StringComparison.Ordinal) ||
                name.StartsWith("vwcvtu_x_x_v_", StringComparison.Ordinal) ||
                name.StartsWith("vncvt_x_x_w_", StringComparison.Ordinal))
            {
                var head = name.Substring(0, name.IndexOf('_'));
                EmitVectorUnaryIntrinsic(instruction, head switch
                {
                    "vwcvt" => RVInstrKind.VwaddVx,
                    "vwcvtu" => RVInstrKind.VwadduVx,
                    _ => RVInstrKind.VnsrlWx,
                }, head, "v", head == "vncvt" ? shape : NarrowVectorShape(instruction, shape), policy, VectorAliasOperand.Zero);
                return true;
            }

            // A float conversion spells its direction over several pieces, so it splits differently
            bool wideningConvert = name.StartsWith("vfwcvt_", StringComparison.Ordinal);
            bool narrowingConvert = name.StartsWith("vfncvt_", StringComparison.Ordinal);
            if (wideningConvert || narrowingConvert || name.StartsWith("vfcvt_", StringComparison.Ordinal))
            {
                var tail = name.LastIndexOf(narrowingConvert ? "_w_" : "_v_", StringComparison.Ordinal);
                if (tail < 0)
                    throw Unsupported(instruction, $"Invalid RISC-V vector intrinsic name '{function.Name}'.");
                EmitVectorUnaryIntrinsic(instruction, VectorIntrinsicOpcode(name.Substring(0, tail + 2)), "vfcvt", "v",
                    wideningConvert ? NarrowVectorShape(instruction, shape) : shape, policy);
                return true;
            }

            var firstSeparator = name.IndexOf('_');
            var secondSeparator = firstSeparator < 0 ? -1 : name.IndexOf('_', firstSeparator + 1);
            if (firstSeparator <= 0 || secondSeparator <= firstSeparator + 1)
                throw Unsupported(instruction, $"Invalid RISC-V vector intrinsic name '{function.Name}'.");

            var mnemonic = name.Substring(0, firstSeparator);
            var form = name.Substring(firstSeparator + 1, secondSeparator - firstSeparator - 1);

            if (mnemonic.Length > 4 && mnemonic.StartsWith("vle", StringComparison.Ordinal) &&
                mnemonic.EndsWith("ff", StringComparison.Ordinal))
            {
                EmitVectorFaultOnlyFirstIntrinsic(instruction, mnemonic, shape);
                return true;
            }

            if (IsVectorMemoryMnemonic(mnemonic, "vle"))
            {
                RequireIntrinsicOperandCount(instruction, 3);
                if (instruction.Result is null)
                    throw Unsupported(instruction, "Vector load intrinsic has no result.");
                var address = LoadOperand(instruction.Operands[1], GpScratch0);
                var vl = LoadOperand(instruction.Operands[2], GpScratch1);
                var destination = GetWritableRegister(instruction.Result, VecScratch0);
                EmitVectorConfiguration(MachineRegister.X0, vl, shape);
                Emit(RVInstruction.Vl(VectorLoadOpcode(shape.ElementWidth), ToVectorRegister(destination), ToRegister(address)));
                StoreWritableRegisterIfSpilled(instruction.Result, destination);
                return true;
            }

            if (IsVectorMemoryMnemonic(mnemonic, "vlse") || IsVectorMemoryMnemonic(mnemonic, "vsse"))
            {
                EmitVectorStridedIntrinsic(instruction, mnemonic[1] == 'l', shape);
                return true;
            }

            if (mnemonic.Contains("seg", StringComparison.Ordinal))
            {
                EmitVectorSegmentIntrinsic(instruction, mnemonic, shape);
                return true;
            }

            if (mnemonic is "vcreate" or "vget" or "vset")
            {
                EmitVectorTupleIntrinsic(instruction, mnemonic);
                return true;
            }

            if (mnemonic.StartsWith("vluxei", StringComparison.Ordinal) || mnemonic.StartsWith("vloxei", StringComparison.Ordinal) ||
                mnemonic.StartsWith("vsuxei", StringComparison.Ordinal) || mnemonic.StartsWith("vsoxei", StringComparison.Ordinal))
            {
                EmitVectorIndexedIntrinsic(instruction, mnemonic, mnemonic[1] == 'l', shape);
                return true;
            }

            if (IsWholeRegisterMnemonic(mnemonic))
            {
                EmitVectorWholeRegisterIntrinsic(instruction, mnemonic);
                return true;
            }

            if (mnemonic == "vlm" || mnemonic == "vsm")
            {
                EmitVectorMaskMemoryIntrinsic(instruction, mnemonic == "vlm", shape);
                return true;
            }

            if (IsVectorMemoryMnemonic(mnemonic, "vse"))
            {
                RequireIntrinsicOperandCount(instruction, 4);
                var address = LoadOperand(instruction.Operands[1], GpScratch0);
                var source = LoadOperand(instruction.Operands[2], VecScratch0);
                var vl = LoadOperand(instruction.Operands[3], GpScratch1);
                EmitVectorConfiguration(MachineRegister.X0, vl, shape);
                Emit(RVInstruction.Vs(VectorStoreOpcode(shape.ElementWidth), ToVectorRegister(source), ToRegister(address)));
                return true;
            }

            if (TryEmitVectorAliasIntrinsic(instruction, mnemonic, form, shape, policy))
                return true;

            var opcode = VectorIntrinsicOpcode($"{mnemonic}_{form}");
            // A widening operation names its destination but runs at the shape of its sources
            var configuration = IsWideningVectorMnemonic(mnemonic)
                ? NarrowVectorShape(instruction, shape)
                : shape;
            if (form is "vvm" or "vxm" or "vim" or "vfm")
                EmitVectorMergeIntrinsic(instruction, opcode, mnemonic, form, shape);
            else if (form is "v" or "vf2" or "vf4" or "vf8" or "m")
                EmitVectorUnaryIntrinsic(instruction, opcode, mnemonic, form, shape, policy);
            else if (form == "vm")
                EmitVectorCompressIntrinsic(instruction, opcode, shape);
            else if (mnemonic == "vslideup")
                EmitVectorSlideUpIntrinsic(instruction, opcode, form, shape);
            else if (IsVectorAccumulator(mnemonic))
                EmitVectorAccumulatorIntrinsic(instruction, opcode, form, configuration);
            else
                EmitVectorArithmeticIntrinsic(instruction, opcode, mnemonic, form, shape, policy, configuration);
            return true;
        }

        /// <summary>An operation whose third operand is the destination it accumulates onto</summary>
        private static bool IsVectorAccumulator(string mnemonic)
            => mnemonic is "vmadd" or "vnmsub" or "vmacc" or "vnmsac"
                or "vfmadd" or "vfnmadd" or "vfmsub" or "vfnmsub"
                or "vfmacc" or "vfnmacc" or "vfmsac" or "vfnmsac"
                or "vwmacc" or "vwmaccu" or "vwmaccsu" or "vwmaccus"
                or "vfwmacc" or "vfwnmacc" or "vfwmsac" or "vfwnmsac";

        /// <summary>A widening operation names its destination but runs at the shape of its sources</summary>
        private static bool IsWideningVectorMnemonic(string mnemonic)
            => (mnemonic.StartsWith("vw", StringComparison.Ordinal) && !mnemonic.StartsWith("vwred", StringComparison.Ordinal)) ||
                (mnemonic.StartsWith("vfw", StringComparison.Ordinal) && !mnemonic.StartsWith("vfwred", StringComparison.Ordinal));

        private static bool IsWholeRegisterMnemonic(string mnemonic)
            => mnemonic.Length > 4 && mnemonic[0] == 'v' && mnemonic[1] == 'l' && char.IsAsciiDigit(mnemonic[2]) &&
                    mnemonic[3] == 'r' && mnemonic[4] == 'e' ||
                mnemonic.Length == 4 && mnemonic[0] == 'v' && mnemonic[1] == 's' && char.IsAsciiDigit(mnemonic[2]) &&
                    mnemonic[3] == 'r';

        private VectorShape NarrowVectorShape(LirInstruction instruction, VectorShape shape)
        {
            if (shape.ElementWidth <= 8 || shape.LengthMultiplierLog2 <= -3)
                throw Unsupported(instruction, "A widening vector intrinsic has no narrower source shape.");
            return new VectorShape(shape.ElementWidth / 2, shape.LengthMultiplierLog2 - 1, shape.IsFloating);
        }

        /// <summary>vmv.v.x, vmv.v.v and vmv.v.i take no second source: the encoding reads v0 as their vs2.</summary>
        private void EmitVectorMoveIntrinsic(LirInstruction instruction, string name, VectorShape shape)
        {
            RequireIntrinsicOperandCount(instruction, 3);
            if (instruction.Result is null)
                throw Unsupported(instruction, "Vector move intrinsic has no result.");

            var vl = LoadOperand(instruction.Operands[2], GpScratch1);
            var destination = GetWritableRegister(instruction.Result, VecScratch0);
            if (name.StartsWith("vmv_v_i_", StringComparison.Ordinal))
            {
                var immediate = ImmediateToInt32(instruction.Operands[1]);
                EmitVectorConfiguration(MachineRegister.X0, vl, shape);
                Emit(RVInstruction.Vi(RVInstrKind.VmvVi, ToVectorRegister(destination), RVRegister.V0, immediate));
            }
            else if (name.StartsWith("vmv_v_v_", StringComparison.Ordinal))
            {
                var source = LoadOperandOrVectorScratch(instruction.Operands[1], 1);
                EmitVectorConfiguration(MachineRegister.X0, vl, shape);
                Emit(RVInstruction.Vv(RVInstrKind.VmvVv, ToVectorRegister(destination), RVRegister.V0, ToVectorRegister(source)));
            }
            else
            {
                var source = LoadVectorIntegerScalarOperand(instruction.Operands[1], GpScratch0, instruction);
                EmitVectorConfiguration(MachineRegister.X0, vl, shape);
                Emit(RVInstruction.Vx(RVInstrKind.VmvVx, ToVectorRegister(destination), RVRegister.V0, ToRegister(source)));
            }
            StoreWritableRegisterIfSpilled(instruction.Result, destination);
        }

        /// <summary>vmv.x.s reads element zero into an integer register whatever vl says.</summary>
        private void EmitVectorExtractIntrinsic(LirInstruction instruction, VectorShape shape)
        {
            RequireIntrinsicOperandCount(instruction, 2);
            if (instruction.Result is null)
                throw Unsupported(instruction, "vmv.x.s intrinsic has no result.");

            var source = LoadOperand(instruction.Operands[1], VecScratch0);
            var destination = GetWritableRegister(instruction.Result, GpScratch0);
            EmitVectorMaxConfiguration(shape);
            Emit(RVInstruction.Vx(RVInstrKind.VmvXs, ToRegister(destination), ToVectorRegister(source), RVRegister.X0));
            SetIntegerRepresentation(destination, IntegerRepresentationFact.SignExtended(Math.Min(shape.ElementWidth, _owner._target.RegisterSize * 8)));
            NormalizeScalarRegister(destination, instruction.Result.Type);
            StoreWritableRegisterIfSpilled(instruction.Result, destination);
        }

        /// <summary>vmv.s.x writes element zero; every other element of the group is a tail element.</summary>
        private void EmitVectorInsertIntrinsic(LirInstruction instruction, VectorShape shape)
        {
            RequireIntrinsicOperandCount(instruction, 3);
            if (instruction.Result is null)
                throw Unsupported(instruction, "vmv.s.x intrinsic has no result.");

            var source = LoadVectorIntegerScalarOperand(instruction.Operands[1], GpScratch0, instruction);
            var vl = LoadOperand(instruction.Operands[2], GpScratch1);
            var destination = GetWritableRegister(instruction.Result, VecScratch0);
            EmitVectorConfiguration(MachineRegister.X0, vl, shape);
            Emit(RVInstruction.Vx(RVInstrKind.VmvSx, ToVectorRegister(destination), RVRegister.V0, ToRegister(source)));
            StoreWritableRegisterIfSpilled(instruction.Result, destination);
        }

        /// <summary>A merge reads its mask from v0 and writes every element, so it is never masked off.</summary>
        private void EmitVectorMergeIntrinsic(LirInstruction instruction, RVInstrKind opcode, string mnemonic, string form, VectorShape shape)
        {
            RequireIntrinsicOperandCount(instruction, 5);
            if (instruction.Result is null)
                throw Unsupported(instruction, "Vector merge intrinsic has no result.");

            var vs2 = LoadOperandOrVectorScratch(instruction.Operands[1], 1);
            var second = form == "vvm"
                ? LoadOperandOrVectorScratch(instruction.Operands[2], 2)
                : form == "vxm"
                    ? LoadVectorIntegerScalarOperand(instruction.Operands[2], GpScratch0, instruction)
                    : form == "vfm"
                        ? LoadOperand(instruction.Operands[2], FpScratch0)
                        : MachineRegister.Invalid;
            var immediate = form == "vim" ? ImmediateToInt32(instruction.Operands[2]) : 0;
            var mask = LoadOperand(instruction.Operands[3], MaskRegister);
            var vl = LoadOperand(instruction.Operands[4], GpScratch1);

            MoveVectorRegister(MaskRegister, mask);
            EmitVectorConfiguration(MachineRegister.X0, vl, shape);
            var destination = GetWritableRegister(instruction.Result, VecScratch0);
            var written = RequiresIsolatedVectorDestination(mnemonic) ? VecScratch0 : destination;
            Emit(form switch
            {
                "vvm" => RVInstruction.Vv(opcode, ToVectorRegister(written), ToVectorRegister(vs2), ToVectorRegister(second), unmasked: false),
                "vfm" => RVInstruction.Vx(opcode, ToVectorRegister(written), ToVectorRegister(vs2), ToFloatRegister(second), unmasked: false),
                "vxm" => RVInstruction.Vx(opcode, ToVectorRegister(written), ToVectorRegister(vs2), ToRegister(second), unmasked: false),
                _ => RVInstruction.Vi(opcode, ToVectorRegister(written), ToVectorRegister(vs2), immediate, unmasked: false),
            });
            if (written != destination)
                MoveVectorRegister(destination, written, VectorGroupOf(instruction.Result.Type));
            StoreWritableRegisterIfSpilled(instruction.Result, destination);
        }

        private void EmitVectorArithmeticIntrinsic(LirInstruction instruction, RVInstrKind opcode, string mnemonic, string form, VectorShape shape, VectorPolicy policy, VectorShape configuration,
            bool swapped = false)
        {
            if (instruction.Result is null)
                throw Unsupported(instruction, "Vector intrinsic has no result.");

            var index = 1;
            var mask = MachineRegister.Invalid;
            if (policy.Masked)
                mask = LoadOperand(instruction.Operands[index++], MaskRegister);
            var undisturbed = MachineRegister.Invalid;
            if (policy.KeepsDestination)
                undisturbed = LoadOperand(instruction.Operands[index++], VecScratch0);

            var vs2 = LoadOperandOrVectorScratch(instruction.Operands[index++], 1);
            if (form is "vx" or "wx" && TryGetVectorImmediateTwin(mnemonic, form, instruction.Operands[index], out RVInstrKind twin))
            {
                opcode = twin;
                form = form == "vx" ? "vi" : "wi";
            }
            MachineRegister second;
            if (form is "vv" or "vs" or "mm")
                second = LoadOperandOrVectorScratch(instruction.Operands[index], 2);
            else if (form is "vf" or "wf")
                second = LoadOperand(instruction.Operands[index], FpScratch0);
            else if (form == "vx")
                second = LoadVectorIntegerScalarOperand(instruction.Operands[index], GpScratch0, instruction);
            else if (form == "wv")
                second = LoadOperandOrVectorScratch(instruction.Operands[index], 2);
            else if (form == "wx")
                second = LoadVectorIntegerScalarOperand(instruction.Operands[index], GpScratch0, instruction);
            else if (form is "vi" or "wi")
                second = MachineRegister.Invalid;
            else
                throw Unsupported(instruction, $"Unsupported vector intrinsic operand form '{form}'.");
            var immediate = form is "vi" or "wi" ? ImmediateToInt32(instruction.Operands[index]) : 0;
            index++;
            var vl = LoadOperand(instruction.Operands[index++], GpScratch1);
            RequireIntrinsicOperandCount(instruction, index);

            if (policy.Masked)
                MoveVectorRegister(MaskRegister, mask);

            var group = VectorGroupOf(instruction.Result.Type);
            var destination = GetWritableRegister(instruction.Result, VecScratch0);
            var isolated = policy.KeepsDestination || RequiresIsolatedVectorDestination(mnemonic) &&
                !MayCompareInto(mnemonic, policy, destination, vs2, form == "vv" ? second : MachineRegister.Invalid, configuration);
            var written = isolated ? VecScratch0 : destination;
            if (policy.KeepsDestination)
                MoveVectorRegister(written, undisturbed, group);

            if (form == "mm")
                EmitMaskConfiguration(vl, configuration, policy);
            else
                EmitVectorConfiguration(MachineRegister.X0, vl, configuration, policy);
            var unmasked = !policy.Masked;
            if (swapped)
                Emit(RVInstruction.Vv(opcode, ToVectorRegister(written), ToVectorRegister(second), ToVectorRegister(vs2), unmasked));
            else if (form is "vv" or "vs" or "wv" or "mm")
                Emit(RVInstruction.Vv(opcode, ToVectorRegister(written), ToVectorRegister(vs2), ToVectorRegister(second), unmasked));
            else if (form is "vf" or "wf")
                Emit(RVInstruction.Vx(opcode, ToVectorRegister(written), ToVectorRegister(vs2), ToFloatRegister(second), unmasked));
            else if (form is "vi" or "wi")
                Emit(RVInstruction.Vi(opcode, ToVectorRegister(written), ToVectorRegister(vs2), immediate, unmasked));
            else
                Emit(RVInstruction.Vx(opcode, ToVectorRegister(written), ToVectorRegister(vs2), ToRegister(second), unmasked));

            if (written != destination)
                MoveVectorRegister(destination, written, VectorGroupOf(instruction.Result.Type));
            StoreWritableRegisterIfSpilled(instruction.Result, destination);
        }

        private void EmitVectorAccumulatorIntrinsic(LirInstruction instruction, RVInstrKind opcode, string form, VectorShape shape)
        {
            RequireIntrinsicOperandCount(instruction, 5);
            if (instruction.Result is null)
                throw Unsupported(instruction, "Vector accumulator intrinsic has no result.");

            var oldDestination = LoadOperand(instruction.Operands[1], VecScratch0);
            MachineRegister vs1;
            if (form == "vv")
                vs1 = LoadOperandOrVectorScratch(instruction.Operands[2], 1);
            else if (form == "vf")
                vs1 = LoadOperand(instruction.Operands[2], FpScratch0);
            else if (form == "vx")
                vs1 = LoadVectorIntegerScalarOperand(instruction.Operands[2], GpScratch0, instruction);
            else
                throw Unsupported(instruction, $"Unsupported vector accumulator operand form '{form}'.");
            var vs2 = LoadOperandOrVectorScratch(instruction.Operands[3], 2);
            var vl = LoadOperand(instruction.Operands[4], GpScratch1);

            var group = VectorGroupOf(instruction.Result.Type);
            MoveVectorRegister(VecScratch0, oldDestination, group);
            EmitVectorConfiguration(MachineRegister.X0, vl, shape);
            if (form == "vv")
                Emit(RVInstruction.Vv(opcode, ToVectorRegister(VecScratch0), ToVectorRegister(vs2), ToVectorRegister(vs1)));
            else if (form == "vf")
                Emit(RVInstruction.Vx(opcode, ToVectorRegister(VecScratch0), ToVectorRegister(vs2), ToFloatRegister(vs1)));
            else
                Emit(RVInstruction.Vx(opcode, ToVectorRegister(VecScratch0), ToVectorRegister(vs2), ToRegister(vs1)));

            var destination = GetWritableRegister(instruction.Result, VecScratch0);
            MoveVectorRegister(destination, VecScratch0, group);
            StoreWritableRegisterIfSpilled(instruction.Result, destination);
        }

        /// <summary>The spellings the vector API defines in terms of another instruction</summary>
        private bool TryEmitVectorAliasIntrinsic(LirInstruction instruction, string mnemonic, string form, VectorShape shape, VectorPolicy policy)
        {
            // A comparison the other way round is the same instruction reading its sources swapped
            if (form == "vv")
            {
                var reversed = mnemonic switch
                {
                    "vmsgt" => RVInstrKind.VmsltVv,
                    "vmsgtu" => RVInstrKind.VmsltuVv,
                    "vmsge" => RVInstrKind.VmsleVv,
                    "vmsgeu" => RVInstrKind.VmsleuVv,
                    "vmfgt" => RVInstrKind.VmfltVv,
                    "vmfge" => RVInstrKind.VmfleVv,
                    _ => default(RVInstrKind?),
                };
                if (reversed is not null)
                {
                    EmitVectorArithmeticIntrinsic(instruction, reversed.Value, mnemonic, form, shape, policy, shape, swapped: true);
                    return true;
                }
            }

            // A signed comparison with no encoding of its own is the opposite one, negated
            if (form == "vx" && mnemonic is "vmsge" or "vmsgeu")
            {
                EmitVectorArithmeticIntrinsic(instruction, mnemonic == "vmsge" ? RVInstrKind.VmsltVx : RVInstrKind.VmsltuVx,
                    mnemonic, form, shape, policy, shape);
                var negated = ToVectorRegister(GetWritableRegister(instruction.Result!, VecScratch0));
                Emit(RVInstruction.Vv(RVInstrKind.VmnandMm, negated, negated, negated));
                return true;
            }

            (RVInstrKind Opcode, VectorAliasOperand Second, bool Widening)? alias = (mnemonic, form) switch
            {
                ("vneg", "v") => (RVInstrKind.VrsubVx, VectorAliasOperand.Zero, false),
                ("vnot", "v") => (RVInstrKind.VxorVi, VectorAliasOperand.AllOnes, false),
                ("vfneg", "v") => (RVInstrKind.VfsgnjnVv, VectorAliasOperand.SameSource, false),
                ("vfabs", "v") => (RVInstrKind.VfsgnjxVv, VectorAliasOperand.SameSource, false),
                ("vmmv", "m") => (RVInstrKind.VmandMm, VectorAliasOperand.SameSource, false),
                ("vmnot", "m") => (RVInstrKind.VmnandMm, VectorAliasOperand.SameSource, false),
                ("vmclr", "m") => (RVInstrKind.VmxorMm, VectorAliasOperand.SameSource, false),
                ("vmset", "m") => (RVInstrKind.VmxnorMm, VectorAliasOperand.SameSource, false),
                _ => null,
            };
            if (alias is null)
                return false;

            EmitVectorUnaryIntrinsic(instruction, alias.Value.Opcode, mnemonic, form,
                alias.Value.Widening ? NarrowVectorShape(instruction, shape) : shape, policy, alias.Value.Second);
            return true;
        }

        /// <summary>A segment access moves one field of every element before the next one</summary>
        private void EmitVectorSegmentIntrinsic(LirInstruction instruction, string mnemonic, VectorShape shape)
        {
            bool load = mnemonic[1] == 'l';
            bool strided = mnemonic.StartsWith("vlsseg", StringComparison.Ordinal) || mnemonic.StartsWith("vssseg", StringComparison.Ordinal);
            bool indexed = mnemonic.Contains("ei", StringComparison.Ordinal);
            bool faultOnlyFirst = mnemonic.EndsWith("ff", StringComparison.Ordinal);
            var opcode = VectorIntrinsicOpcode(mnemonic + "_v");

            var address = LoadOperand(instruction.Operands[1], GpScratch0);
            var second = strided
                ? LoadOperand(instruction.Operands[2], GpVectorConfigScratch)
                : indexed
                    ? LoadOperandOrVectorScratch(instruction.Operands[2], 1)
                    : MachineRegister.Invalid;
            var index = strided || indexed || faultOnlyFirst ? 3 : 2;
            var report = faultOnlyFirst ? LoadOperand(instruction.Operands[2], GpScratch2) : MachineRegister.Invalid;

            if (load)
            {
                RequireIntrinsicOperandCount(instruction, index + 1);
                if (instruction.Result is null)
                    throw Unsupported(instruction, "Segment vector load intrinsic has no result.");
                var vl = LoadOperand(instruction.Operands[index], GpScratch1);
                var destination = GetWritableRegister(instruction.Result, VecScratch0);
                EmitVectorConfiguration(MachineRegister.X0, vl, shape);
                Emit(strided
                    ? RVInstruction.Vls(opcode, ToVectorRegister(VecScratch0), ToRegister(address), ToRegister(second))
                    : indexed
                        ? RVInstruction.Vx(opcode, ToVectorRegister(VecScratch0), ToVectorRegister(second), ToRegister(address))
                        : RVInstruction.Vl(opcode, ToVectorRegister(VecScratch0), ToRegister(address)));
                if (faultOnlyFirst)
                {
                    Emit(new RVInstruction(RVInstrKind.Csrrs, ToRegister(GpScratch3), RVRegister.X0, RVRegister.Invalid, (int)RVCsr.VL));
                    Emit(RVInstruction.S(_owner._target.Is64Bit ? RVInstrKind.Sd : RVInstrKind.Sw,
                        ToRegister(GpScratch3), ToRegister(report), 0));
                    _vectorConfigType = -1;
                }
                if (VecScratch0 != destination)
                    MoveVectorRegister(destination, VecScratch0, VectorGroupOf(instruction.Result.Type));
                StoreWritableRegisterIfSpilled(instruction.Result, destination);
                return;
            }

            RequireIntrinsicOperandCount(instruction, index + 2);
            var source = LoadOperand(instruction.Operands[index], VecScratch0);
            var length = LoadOperand(instruction.Operands[index + 1], GpScratch1);
            EmitVectorConfiguration(MachineRegister.X0, length, shape);
            Emit(strided
                ? RVInstruction.Vls(opcode, ToVectorRegister(source), ToRegister(address), ToRegister(second))
                : indexed
                    ? RVInstruction.Vx(opcode, ToVectorRegister(source), ToVectorRegister(second), ToRegister(address))
                    : RVInstruction.Vs(opcode, ToVectorRegister(source), ToRegister(address)));
        }

        /// <summary>Building a tuple, reading a field out of one and writing a field into one</summary>
        private void EmitVectorTupleIntrinsic(LirInstruction instruction, string mnemonic)
        {
            if (instruction.Result is null)
                throw Unsupported(instruction, "Vector tuple intrinsic has no result.");

            if (mnemonic == "vget")
            {
                RequireIntrinsicOperandCount(instruction, 3);
                var tuple = LoadOperandOrVectorScratch(instruction.Operands[1], 1);
                var field = VectorGroupOf(instruction.Result.Type);
                var slot = ImmediateToInt32(instruction.Operands[2]);
                var picked = GetWritableRegister(instruction.Result, VecScratch0);
                MoveVectorRegister(picked, (MachineRegister)((int)tuple + slot * field), field);
                StoreWritableRegisterIfSpilled(instruction.Result, picked);
                return;
            }

            // A source may live where the tuple is going, so the tuple is built in the scratch group first
            var registers = VectorGroupOf(instruction.Result.Type);
            if (mnemonic == "vcreate")
            {
                var field = VectorGroupOf(instruction.Operands[1].Type);
                RequireIntrinsicOperandCount(instruction, 1 + registers / field);
                for (var i = 1; i < instruction.Operands.Length; i++)
                {
                    var source = LoadOperandOrVectorScratch(instruction.Operands[i], 1);
                    MoveVectorRegister((MachineRegister)((int)VecScratch0 + (i - 1) * field), source, field);
                }
            }
            else
            {
                RequireIntrinsicOperandCount(instruction, 4);
                var whole = LoadOperandOrVectorScratch(instruction.Operands[1], 1);
                MoveVectorRegister(VecScratch0, whole, registers);
                var written = LoadOperandOrVectorScratch(instruction.Operands[3], 1);
                var width = VectorGroupOf(instruction.Operands[3].Type);
                MoveVectorRegister((MachineRegister)((int)VecScratch0 + ImmediateToInt32(instruction.Operands[2]) * width), written, width);
            }

            var destination = GetWritableRegister(instruction.Result, VecScratch0);
            MoveVectorRegister(destination, VecScratch0, registers);
            StoreWritableRegisterIfSpilled(instruction.Result, destination);
        }

        /// <summary>An indexed access reads its byte offsets out of a second vector</summary>
        private void EmitVectorIndexedIntrinsic(LirInstruction instruction, string mnemonic, bool load, VectorShape shape)
        {
            RequireIntrinsicOperandCount(instruction, load ? 4 : 5);
            var opcode = VectorIntrinsicOpcode(mnemonic + "_v");
            var address = LoadOperand(instruction.Operands[1], GpScratch0);
            var indices = LoadOperandOrVectorScratch(instruction.Operands[2], 1);
            if (load)
            {
                if (instruction.Result is null)
                    throw Unsupported(instruction, "Indexed vector load intrinsic has no result.");
                var vl = LoadOperand(instruction.Operands[3], GpScratch1);
                var destination = GetWritableRegister(instruction.Result, VecScratch0);
                EmitVectorConfiguration(MachineRegister.X0, vl, shape);
                Emit(RVInstruction.Vx(opcode, ToVectorRegister(VecScratch0), ToVectorRegister(indices), ToRegister(address)));
                if (VecScratch0 != destination)
                    MoveVectorRegister(destination, VecScratch0, VectorGroupOf(instruction.Result.Type));
                StoreWritableRegisterIfSpilled(instruction.Result, destination);
                return;
            }

            var source = LoadOperand(instruction.Operands[3], VecScratch0);
            var length = LoadOperand(instruction.Operands[4], GpScratch1);
            EmitVectorConfiguration(MachineRegister.X0, length, shape);
            Emit(RVInstruction.Vx(opcode, ToVectorRegister(source), ToVectorRegister(indices), ToRegister(address)));
        }

        /// <summary>A fault only first load shortens vl itself, and hands the new one back</summary>
        private void EmitVectorFaultOnlyFirstIntrinsic(LirInstruction instruction, string mnemonic, VectorShape shape)
        {
            RequireIntrinsicOperandCount(instruction, 4);
            if (instruction.Result is null)
                throw Unsupported(instruction, "Fault only first vector load intrinsic has no result.");

            var address = LoadOperand(instruction.Operands[1], GpScratch0);
            var report = LoadOperand(instruction.Operands[2], GpScratch2);
            var vl = LoadOperand(instruction.Operands[3], GpScratch1);
            var destination = GetWritableRegister(instruction.Result, VecScratch0);
            EmitVectorConfiguration(MachineRegister.X0, vl, shape);
            Emit(RVInstruction.Vl(VectorIntrinsicOpcode(mnemonic + "_v"), ToVectorRegister(destination), ToRegister(address)));
            Emit(new RVInstruction(RVInstrKind.Csrrs, ToRegister(GpScratch3), RVRegister.X0, RVRegister.Invalid, (int)RVCsr.VL));
            Emit(RVInstruction.S(_owner._target.Is64Bit ? RVInstrKind.Sd : RVInstrKind.Sw,
                ToRegister(GpScratch3), ToRegister(report), 0));
            // The load decided vl for itself, so what the cache remembers no longer holds
            _vectorConfigType = -1;
            StoreWritableRegisterIfSpilled(instruction.Result, destination);
        }

        /// <summary>A whole register access moves a fixed count of registers and reads no vtype</summary>
        private void EmitVectorWholeRegisterIntrinsic(LirInstruction instruction, string mnemonic)
        {
            if (mnemonic[1] == 'l')
            {
                RequireIntrinsicOperandCount(instruction, 2);
                if (instruction.Result is null)
                    throw Unsupported(instruction, "Whole register vector load intrinsic has no result.");
                var address = LoadOperand(instruction.Operands[1], GpScratch0);
                var destination = GetWritableRegister(instruction.Result, VecScratch0);
                Emit(RVInstruction.Vl(VectorIntrinsicOpcode(mnemonic + "_v"), ToVectorRegister(destination), ToRegister(address)));
                StoreWritableRegisterIfSpilled(instruction.Result, destination);
                return;
            }

            RequireIntrinsicOperandCount(instruction, 3);
            var target = LoadOperand(instruction.Operands[1], GpScratch0);
            var source = LoadOperand(instruction.Operands[2], VecScratch0);
            Emit(RVInstruction.Vs(VectorIntrinsicOpcode(mnemonic + "_v"), ToVectorRegister(source), ToRegister(target)));
        }

        /// <summary>A reshaping intrinsic renames registers: it reads one value and calls it another</summary>
        private void EmitVectorReshapeIntrinsic(LirInstruction instruction)
        {
            if (instruction.Result is null)
                throw Unsupported(instruction, "Vector reshaping intrinsic has no result.");

            var destination = GetWritableRegister(instruction.Result, VecScratch0);
            if (instruction.Operands.Length > 1)
            {
                var source = LoadOperandOrVectorScratch(instruction.Operands[1], 1);
                var carried = Math.Min(VectorGroupOf(instruction.Result.Type), VectorGroupOf(instruction.Operands[1].Type));
                MoveVectorRegister(destination, source, carried);
            }
            StoreWritableRegisterIfSpilled(instruction.Result, destination);
        }




        private static bool IsVectorMemoryMnemonic(string mnemonic, string prefix)
            => mnemonic.Length > prefix.Length && mnemonic.StartsWith(prefix, StringComparison.Ordinal) &&
                char.IsAsciiDigit(mnemonic[prefix.Length]);

        /// <summary>The unary forms, whose one source may be shaped unlike the destination</summary>
        /// <summary>What an aliased operation puts where the instruction it stands for reads its second source</summary>
        private enum VectorAliasOperand
        {
            None,
            Zero,
            AllOnes,
            SameSource,
        }

        private void EmitVectorUnaryIntrinsic(LirInstruction instruction, RVInstrKind opcode, string mnemonic, string form, VectorShape shape, VectorPolicy policy,
            VectorAliasOperand second = VectorAliasOperand.None)
        {
            if (instruction.Result is null)
                throw Unsupported(instruction, "Vector unary intrinsic has no result.");

            var index = 1;
            var mask = MachineRegister.Invalid;
            if (policy.Masked)
                mask = LoadOperand(instruction.Operands[index++], MaskRegister);
            var undisturbed = MachineRegister.Invalid;
            if (policy.KeepsDestination)
                undisturbed = LoadOperandOrVectorScratch(instruction.Operands[index++], 1);
            var source = mnemonic is "vid" or "vmclr" or "vmset"
                ? MachineRegister.Invalid
                : LoadOperandOrVectorScratch(instruction.Operands[index++], 2);
            var vl = LoadOperand(instruction.Operands[index++], GpScratch1);
            RequireIntrinsicOperandCount(instruction, index);

            if (policy.Masked)
                MoveVectorRegister(MaskRegister, mask);

            // A count over a mask lands in an integer register rather than a vector one
            if (form == "m" && mnemonic is "vcpop" or "vfirst")
            {
                var counted = GetWritableRegister(instruction.Result, GpScratch0);
                EmitMaskConfiguration(vl, shape, policy);
                Emit(RVInstruction.Vx(opcode, ToRegister(counted), ToVectorRegister(source), RVRegister.X0, !policy.Masked));
                NormalizeScalarRegister(counted, instruction.Result.Type);
                StoreWritableRegisterIfSpilled(instruction.Result, counted);
                return;
            }

            var destination = GetWritableRegister(instruction.Result, VecScratch0);
            var written = VecScratch0;
            if (policy.KeepsDestination)
                MoveVectorRegister(written, undisturbed, VectorGroupOf(instruction.Result.Type));
            EmitVectorConfiguration(MachineRegister.X0, vl, shape, policy);
            var sourceRegister = source == MachineRegister.Invalid ? RVRegister.V0 : ToVectorRegister(source);
            Emit(second switch
            {
                VectorAliasOperand.Zero => RVInstruction.Vx(opcode, ToVectorRegister(written), sourceRegister, RVRegister.X0, !policy.Masked),
                VectorAliasOperand.AllOnes => RVInstruction.Vi(opcode, ToVectorRegister(written), sourceRegister, -1, !policy.Masked),
                VectorAliasOperand.SameSource => RVInstruction.Vv(opcode, ToVectorRegister(written), sourceRegister, sourceRegister, !policy.Masked),
                _ => RVInstruction.Vv(opcode, ToVectorRegister(written), sourceRegister, RVRegister.V0, !policy.Masked),
            });
            if (written != destination)
                MoveVectorRegister(destination, written, VectorGroupOf(instruction.Result.Type));
            StoreWritableRegisterIfSpilled(instruction.Result, destination);
        }

        /// <summary>vcompress packs the elements its own mask operand names, which is never v0</summary>
        private void EmitVectorCompressIntrinsic(LirInstruction instruction, RVInstrKind opcode, VectorShape shape)
        {
            RequireIntrinsicOperandCount(instruction, 4);
            if (instruction.Result is null)
                throw Unsupported(instruction, "vcompress intrinsic has no result.");

            var vs2 = LoadOperandOrVectorScratch(instruction.Operands[1], 1);
            var selector = LoadOperandOrVectorScratch(instruction.Operands[2], 2);
            var vl = LoadOperand(instruction.Operands[3], GpScratch1);
            var destination = GetWritableRegister(instruction.Result, VecScratch0);
            EmitVectorConfiguration(MachineRegister.X0, vl, shape);
            Emit(RVInstruction.Vv(opcode, ToVectorRegister(VecScratch0), ToVectorRegister(vs2), ToVectorRegister(selector)));
            if (VecScratch0 != destination)
                MoveVectorRegister(destination, VecScratch0, VectorGroupOf(instruction.Result.Type));
            StoreWritableRegisterIfSpilled(instruction.Result, destination);
        }

        /// <summary>A slide up leaves the elements below the offset alone, so it carries its destination</summary>
        private void EmitVectorSlideUpIntrinsic(LirInstruction instruction, RVInstrKind opcode, string form, VectorShape shape)
        {
            RequireIntrinsicOperandCount(instruction, 5);
            if (instruction.Result is null)
                throw Unsupported(instruction, "vslideup intrinsic has no result.");

            var undisturbed = LoadOperand(instruction.Operands[1], VecScratch0);
            var vs2 = LoadOperandOrVectorScratch(instruction.Operands[2], 1);
            var offset = form == "vx"
                ? LoadVectorIntegerScalarOperand(instruction.Operands[3], GpScratch0, instruction)
                : MachineRegister.Invalid;
            var immediate = form == "vi" ? ImmediateToInt32(instruction.Operands[3]) : 0;
            var vl = LoadOperand(instruction.Operands[4], GpScratch1);

            var group = VectorGroupOf(instruction.Result.Type);
            MoveVectorRegister(VecScratch0, undisturbed, group);
            EmitVectorConfiguration(MachineRegister.X0, vl, shape);
            Emit(form == "vx"
                ? RVInstruction.Vx(opcode, ToVectorRegister(VecScratch0), ToVectorRegister(vs2), ToRegister(offset))
                : RVInstruction.Vi(opcode, ToVectorRegister(VecScratch0), ToVectorRegister(vs2), immediate));

            var destination = GetWritableRegister(instruction.Result, VecScratch0);
            MoveVectorRegister(destination, VecScratch0, group);
            StoreWritableRegisterIfSpilled(instruction.Result, destination);
        }

        /// <summary>A strided access steps by a byte count the second register carries</summary>
        private void EmitVectorStridedIntrinsic(LirInstruction instruction, bool load, VectorShape shape)
        {
            RequireIntrinsicOperandCount(instruction, load ? 4 : 5);
            var address = LoadOperand(instruction.Operands[1], GpScratch0);
            var stride = LoadOperand(instruction.Operands[2], GpVectorConfigScratch);
            if (load)
            {
                if (instruction.Result is null)
                    throw Unsupported(instruction, "Strided vector load intrinsic has no result.");
                var vl = LoadOperand(instruction.Operands[3], GpScratch1);
                var destination = GetWritableRegister(instruction.Result, VecScratch0);
                EmitVectorConfiguration(MachineRegister.X0, vl, shape);
                Emit(RVInstruction.Vls(VectorStridedLoadOpcode(shape.ElementWidth), ToVectorRegister(destination), ToRegister(address), ToRegister(stride)));
                StoreWritableRegisterIfSpilled(instruction.Result, destination);
                return;
            }

            var source = LoadOperand(instruction.Operands[3], VecScratch0);
            var length = LoadOperand(instruction.Operands[4], GpScratch1);
            EmitVectorConfiguration(MachineRegister.X0, length, shape);
            Emit(RVInstruction.Vls(VectorStridedStoreOpcode(shape.ElementWidth), ToVectorRegister(source), ToRegister(address), ToRegister(stride)));
        }

        /// <summary>A mask access moves one bit per element and reads no mask of its own</summary>
        private void EmitVectorMaskMemoryIntrinsic(LirInstruction instruction, bool load, VectorShape shape)
        {
            RequireIntrinsicOperandCount(instruction, load ? 3 : 4);
            var address = LoadOperand(instruction.Operands[1], GpScratch0);
            if (load)
            {
                if (instruction.Result is null)
                    throw Unsupported(instruction, "vlm intrinsic has no result.");
                var vl = LoadOperand(instruction.Operands[2], GpScratch1);
                var destination = GetWritableRegister(instruction.Result, VecScratch0);
                EmitVectorConfiguration(MachineRegister.X0, vl, shape);
                Emit(RVInstruction.Vl(RVInstrKind.VlmV, ToVectorRegister(destination), ToRegister(address)));
                StoreWritableRegisterIfSpilled(instruction.Result, destination);
                return;
            }

            var source = LoadOperand(instruction.Operands[2], VecScratch0);
            var length = LoadOperand(instruction.Operands[3], GpScratch1);
            EmitVectorConfiguration(MachineRegister.X0, length, shape);
            Emit(RVInstruction.Vs(RVInstrKind.VsmV, ToVectorRegister(source), ToRegister(address)));
        }

        private bool TryGetVectorImmediateTwin(string mnemonic, string form, LirOperand operand, out RVInstrKind twin)
        {
            twin = default;
            return IsIntegerImmediate(operand) && VectorImmediateTwin(mnemonic, form, CanonicalImmediate(operand), out twin);
        }

        // A mask may land on the lowest register of a source group, never inside one
        private static bool MayCompareInto(string mnemonic, VectorPolicy policy, MachineRegister destination, MachineRegister left, MachineRegister right,
            VectorShape shape)
        {
            if (policy.Masked || !(mnemonic.StartsWith("vms", StringComparison.Ordinal) || mnemonic.StartsWith("vmf", StringComparison.Ordinal)))
                return false;
            int written = ToVectorRegister(destination) - RVRegister.V0;
            foreach (MachineRegister source in new[] { left, right })
            {
                if (source == MachineRegister.Invalid)
                    continue;
                int first = ToVectorRegister(source) - RVRegister.V0;
                if (written > first && written < first + shape.GroupRegisters)
                    return false;
            }

            return true;
        }

        // A mask logical operation or count reads only vl, so a configuration of the same VLMAX serves whatever its element width
        private void EmitMaskConfiguration(MachineRegister avl, VectorShape shape, VectorPolicy policy)
        {
            RVRegister length = ToRegister(avl);
            int requested = VectorTypeImmediate(shape, policy);
            if (!policy.Masked && _vectorConfigType >= 0 && (length == _vectorConfigLength || length == _vectorConfigResult) &&
                LengthRatioLog2(_vectorConfigType) == LengthRatioLog2(requested))
                return;

            EmitVectorConfiguration(MachineRegister.X0, avl, shape, policy);
        }

        private static int LengthRatioLog2(int vectorType)
        {
            int multiplier = vectorType & 7;
            return 3 + ((vectorType >> 3) & 7) - (multiplier >= 4 ? multiplier - 8 : multiplier);
        }

        /// <summary>An operation whose destination is not shaped like its sources may not overlap them</summary>
        private static bool RequiresIsolatedVectorDestination(string mnemonic)
        {
            if (mnemonic is "vnmsub" or "vnmsac")
                return false;
            return mnemonic.StartsWith("vms", StringComparison.Ordinal) ||
                mnemonic.StartsWith("vmf", StringComparison.Ordinal) ||
                mnemonic.StartsWith("vred", StringComparison.Ordinal) ||
                mnemonic.StartsWith("vfred", StringComparison.Ordinal) ||
                mnemonic.StartsWith("vn", StringComparison.Ordinal) ||
                mnemonic.StartsWith("vw", StringComparison.Ordinal) ||
                mnemonic.StartsWith("vfw", StringComparison.Ordinal) ||
                mnemonic.StartsWith("vrgather", StringComparison.Ordinal) ||
                mnemonic is "vmadc" or "vzext" or "vsext";
        }

        private static RVInstrKind VectorStridedLoadOpcode(int elementWidth)
            => elementWidth switch
            {
                8 => RVInstrKind.Vlse8V,
                16 => RVInstrKind.Vlse16V,
                32 => RVInstrKind.Vlse32V,
                64 => RVInstrKind.Vlse64V,
                _ => throw new ArgumentOutOfRangeException(nameof(elementWidth)),
            };

        private static RVInstrKind VectorStridedStoreOpcode(int elementWidth)
            => elementWidth switch
            {
                8 => RVInstrKind.Vsse8V,
                16 => RVInstrKind.Vsse16V,
                32 => RVInstrKind.Vsse32V,
                64 => RVInstrKind.Vsse64V,
                _ => throw new ArgumentOutOfRangeException(nameof(elementWidth)),
            };

        private MachineRegister LoadVectorIntegerScalarOperand(LirOperand operand, MachineRegister scratch, LirInstruction instruction)
        {
            if (IsIntegerImmediate(operand) && CanonicalImmediate(operand) == 0)
                return MachineRegister.X0;
            if (IsRv32WideInteger(operand.Type))
            {
                LoadWideIntegerLowWord(operand, scratch, instruction);
                return scratch;
            }
            return LoadOperand(operand, scratch);
        }

        private void ValidateVectorFloatingPointSupport(LirInstruction instruction, VectorShape shape)
        {
            if (!shape.IsFloating)
                return;
            if (shape.ElementWidth == 32 && !_owner._machineTarget.HasF)
                throw Unsupported(instruction, "32-bit floating-point vector intrinsic requires the F extension.");
            if (shape.ElementWidth == 64 && !_owner._machineTarget.HasD)
                throw Unsupported(instruction, "64-bit floating-point vector intrinsic requires the D extension.");
        }

        /// <summary>Reads the element width and length multiplier out of an intrinsic name such as vadd_vv_i32m2</summary>
        private static bool TryGetRiscVVectorShape(string name, out VectorShape shape)
        {
            for (var i = 1; i < name.Length - 1; i++)
            {
                if (name[i] != 'm' || !char.IsDigit(name[i - 1]))
                    continue;

                var digits = i;
                while (digits > 0 && char.IsDigit(name[digits - 1]))
                    digits--;
                var elementWidth = int.Parse(name.AsSpan(digits, i - digits), provider: System.Globalization.CultureInfo.InvariantCulture);
                if (elementWidth is not (8 or 16 or 32 or 64))
                    continue;

                var scaleIndex = i + 1;
                var fractional = name[scaleIndex] == 'f';
                if (fractional)
                    scaleIndex++;
                if (scaleIndex >= name.Length || !char.IsDigit(name[scaleIndex]))
                    continue;
                var scale = name[scaleIndex] - '0';
                if (scale is not (1 or 2 or 4 or 8) || (fractional && scale == 1))
                    continue;

                var log2 = System.Numerics.BitOperations.Log2((uint)scale);
                shape = new VectorShape(elementWidth, fractional ? -log2 : log2, digits > 0 && name[digits - 1] == 'f');
                return true;
            }

            // A mask intrinsic names the ratio it works at rather than an element width
            var mask = name.LastIndexOf("_b", StringComparison.Ordinal);
            if (mask > 0 && int.TryParse(name.AsSpan(mask + 2), provider: System.Globalization.CultureInfo.InvariantCulture, out var ratio) &&
                ratio is 1 or 2 or 4 or 8 or 16 or 32 or 64)
            {
                shape = new VectorShape(8, 3 - System.Numerics.BitOperations.Log2((uint)ratio), false);
                return true;
            }

            shape = default;
            return false;
        }

        private void RequireIntrinsicOperandCount(LirInstruction instruction, int count)
        {
            if (instruction.Operands.Length != count)
                throw Unsupported(instruction, $"RISC-V vector intrinsic '{((FunctionSymbol)instruction.Operands[0].Symbol!).Name}' takes {instruction.Operands.Length - 1} arguments where {count - 1} were expected.");
        }

        private void EmitVectorConfiguration(MachineRegister destination, MachineRegister avl, VectorShape shape)
            => EmitVectorConfiguration(destination, avl, shape, VectorPolicy.Agnostic);

        /// <summary>A repeated configuration is dead: vl and vtype already hold what it would set</summary>
        private void EmitVectorConfiguration(MachineRegister destination, MachineRegister avl, VectorShape shape, VectorPolicy policy)
        {
            var vectorType = VectorTypeImmediate(shape, policy);
            var result = ToRegister(destination);
            var length = ToRegister(avl);
            if (vectorType == _vectorConfigType &&
                (result == RVRegister.X0
                    ? length == RVRegister.X0 || length == _vectorConfigLength || length == _vectorConfigResult
                    : result == _vectorConfigResult && length == _vectorConfigLength))
            {
                return;
            }

            Emit(RVInstruction.Vsetvli(result, length, vectorType));
            _vectorConfigType = vectorType;
            _vectorConfigLength = length;
            _vectorConfigResult = result;
        }

        private void EmitImmediateVectorConfiguration(MachineRegister destination, int length, VectorShape shape, VectorPolicy policy)
        {
            RVRegister result = ToRegister(destination);
            Emit(RVInstruction.Vsetivli(result, length, VectorTypeImmediate(shape, policy)));
            _vectorConfigType = VectorTypeImmediate(shape, policy);
            _vectorConfigLength = RVRegister.Invalid;
            _vectorConfigResult = result;
        }

        private void EmitVectorMaxConfiguration(VectorShape shape)
            => EmitVectorConfiguration(GpVectorConfigScratch, MachineRegister.X0, shape);

        private static int VectorTypeImmediate(VectorShape shape, VectorPolicy policy)
        {
            var vsew = shape.ElementWidth switch
            {
                8 => 0,
                16 => 1,
                32 => 2,
                64 => 3,
                _ => throw new ArgumentOutOfRangeException(nameof(shape)),
            };
            return (shape.LengthMultiplierLog2 & 7)
                | (vsew << 3)
                | (policy.TailAgnostic ? 1 << 6 : 0)
                | (policy.MaskAgnostic ? 1 << 7 : 0);
        }

        private static RVInstrKind VectorLoadOpcode(int elementWidth)
            => elementWidth switch
            {
                8 => RVInstrKind.Vle8V,
                16 => RVInstrKind.Vle16V,
                32 => RVInstrKind.Vle32V,
                64 => RVInstrKind.Vle64V,
                _ => throw new ArgumentOutOfRangeException(nameof(elementWidth)),
            };

        private static RVInstrKind VectorStoreOpcode(int elementWidth)
            => elementWidth switch
            {
                8 => RVInstrKind.Vse8V,
                16 => RVInstrKind.Vse16V,
                32 => RVInstrKind.Vse32V,
                64 => RVInstrKind.Vse64V,
                _ => throw new ArgumentOutOfRangeException(nameof(elementWidth)),
            };

        /// <summary>An intrinsic names its instruction, with underscores where the mnemonic has dots</summary>
        private static RVInstrKind VectorIntrinsicOpcode(string key)
            => RVEncodedInstructions.TryGetOpcode(key.Replace('_', '.'), out var opcode)
                ? opcode
                : throw new NotSupportedException($"Unsupported vector intrinsic opcode '{key}'.");

        private void MarshalCallArguments(LirInstruction instruction, int startOperand)
        {
            var cursor = new AbiCursor();
            CollectCallOperandRegisters(instruction);
            MarshalHiddenReturnBufferArgument(instruction, ref cursor);
            for (var i = startOperand; i < instruction.Operands.Length; i++)
                MarshalCallArgument(instruction, instruction.Operands[i], ref cursor, i - startOperand);
            _callOperandRegisters.Clear();
        }

        /// <summary>
        /// Records the physical registers the call reads, so a materialized argument can be built
        /// straight in its ABI register without clobbering a value another argument still needs.
        /// </summary>
        private void CollectCallOperandRegisters(LirInstruction instruction)
        {
            _callOperandRegisters.Clear();
            foreach (var operand in instruction.Operands)
            {
                if (TryGetPhysicalRegister(operand, out var physicalRegister))
                    _callOperandRegisters.Add(physicalRegister);
                foreach (var part in operand.Parts)
                {
                    if (TryGetPhysicalRegister(part, out var partRegister))
                        _callOperandRegisters.Add(partRegister);
                }
            }
        }

        /// <summary>Picks the ABI register itself as the materialization target when that is safe</summary>
        private MachineRegister PreferredArgumentScratch(LirOperand operand, AbiLocation location, MachineRegister fallback)
        {
            if (operand.Kind == LirOperandKind.Register ||
                location.Kind != AbiLocationKind.Register ||
                _callOperandRegisters.Contains(location.Register) ||
                IsFloatRegister(location.Register) != IsFloatRegister(fallback) ||
                IsVectorRegister(location.Register) != IsVectorRegister(fallback))
            {
                return fallback;
            }

            return location.Register;
        }

        private void MarshalHiddenReturnBufferArgument(LirInstruction instruction, ref AbiCursor cursor)
        {
            if (instruction.Result is null || !CAbi.RequiresHiddenReturnBuffer(_owner._target, instruction.Result.Type))
                return;

            var location = CAbi.AssignHiddenReturnBufferLocation(_owner._target, ref cursor, _allocationOptions.StackArgumentSlotSize);
            var address = MaterializeVirtualRegisterStorageAddress(instruction.Result, GpScratch0);
            StoreArgumentValue(address, location, _owner._target.PointerSize);
        }

        private void MarshalCallArgument(LirInstruction instruction, LirOperand operand, ref AbiCursor cursor, int sourceArgumentIndex)
        {
            var isVariadicUnnamed = instruction.CallSignature is not null && instruction.CallSignature.IsVariadic && sourceArgumentIndex >= instruction.CallSignature.Parameters.Length;
            var classified = CAbi.ClassifyValue(_owner._target, operand.Type, isReturn: false, isVariadicUnnamed);
            var placement = CAbi.PlaceArgument(classified, ref cursor, _allocationOptions.StackArgumentSlotSize);
            var value = placement.Value;
            if (operand.Kind == LirOperandKind.Segments)
            {
                if (!placement.KeepsClassification(classified))
                    throw Unsupported(instruction, "Aggregate argument segments do not match where the argument travels.");
                for (var i = 0; i < value.Segments.Length; i++)
                {
                    var part = operand.Parts[i];
                    var partSource = LoadOperandForArgument(part, value.Segments[i].RegisterClass, placement.Locations[i], instruction);
                    StoreArgumentValue(partSource, placement.Locations[i], SizeOfRegisterType(part.Type));
                }
                return;
            }

            if (value.PassingKind == AbiPassingKind.Indirect)
            {
                MaterializeOperandStorageAddress(operand, GpScratch0, instruction);
                StoreArgumentValue(GpScratch0, placement.Locations[0], _owner._target.PointerSize);
                return;
            }

            if (value.PassingKind == AbiPassingKind.MultiRegister)
            {
                MachineRegister storageBase;
                if (IsAggregateType(operand.Type))
                {
                    MaterializeOperandStorageAddress(operand, GpScratch0, instruction);
                    storageBase = GpScratch0;
                }
                else
                {
                    storageBase = MaterializeScalarBitsAddress(operand, GpScratch0, instruction);
                }
                for (var i = 0; i < value.Segments.Length; i++)
                {
                    var segment = value.Segments[i];
                    var loc = placement.Locations[i];
                    // A floating segment loads straight into its register, since the bits have no integer detour to it
                    if (loc.Kind == AbiLocationKind.Register)
                    {
                        LoadRawBitsFromMemory(loc.Register, storageBase, segment.Offset, segment.Size, BlockAlignment(operand.Type));
                        continue;
                    }
                    LoadRawBitsFromMemory(GpScratch1, storageBase, segment.Offset, segment.Size, BlockAlignment(operand.Type));
                    StoreArgumentValue(GpScratch1, loc, segment.Size);
                }
                return;
            }

            if (value.PassingKind == AbiPassingKind.Stack && IsAggregateType(operand.Type))
            {
                MaterializeOperandStorageAddress(operand, GpScratch0, instruction);
                (MachineRegister destinationBase, int destinationOffset) = OutgoingArgument(placement.Locations[0]);
                AddImmediate(GpScratch1, destinationBase, destinationOffset);
                CopyMemory(GpScratch1, GpScratch0, value.Size, BlockAlignment(operand.Type));
                return;
            }

            var scalarLoc = placement.Locations[0];
            var segmentClass = value.Segments.Length != 0 ? value.Segments[0].RegisterClass : AbiRegisterClass.General;
            var source = LoadOperandForArgument(operand, segmentClass, scalarLoc, instruction);
            var size = Math.Min(SizeOfRegisterType(operand.Type), Math.Max(1, value.Size));
            // A canonical integer is already widened the way the psABI wants its stack slot filled
            if (IsIntegerLike(operand.Type) && !IsPointerLike(operand.Type))
                size = Math.Max(size, _owner._target.RegisterSize);
            StoreArgumentValue(source, scalarLoc, size);
        }

        private MachineRegister MaterializeScalarBitsAddress(LirOperand operand, MachineRegister destination, LirInstruction instruction)
        {
            if (RequiresStackBackedScalar(operand.Type))
                return MaterializeScalarStorageAddress(operand, destination, instruction);

            var offset = _allocation.Frame.FloatingImmediateTempOffset;
            var source = LoadOperand(operand, UsesHardwareFloating(operand.Type) ? FpScratch0 : GpScratch0);
            StoreToMemory(source, FrameBase, offset, Math.Min(SizeOfRegisterType(operand.Type), SizeOf(operand.Type)));
            AddImmediate(destination, FrameBase, offset);
            return destination;
        }

        private MachineRegister LoadOperandForArgument(LirOperand operand, AbiRegisterClass registerClass, AbiLocation location, LirInstruction instruction)
        {
            if (!IsFloatType(operand.Type))
                return LoadOperand(operand, PreferredArgumentScratch(operand, location, GpScratch0));

            if (registerClass == AbiRegisterClass.Floating || location.Kind == AbiLocationKind.Stack)
            {
                var scratch = UsesHardwareFloating(operand.Type) ? FpScratch0 : GpScratch0;
                return LoadOperand(operand, PreferredArgumentScratch(operand, location, scratch));
            }

            return LoadFloatingOperandBitsToInteger(operand, instruction);
        }

        private MachineRegister LoadFloatingOperandBitsToInteger(LirOperand operand, LirInstruction instruction)
        {
            if (!UsesHardwareFloating(operand.Type))
                return LoadOperand(operand, GpScratch0);

            var source = LoadOperand(operand, FpScratch0);
            if (IsFloat32(operand.Type))
            {
                EmitFloatingMoveToInteger(RVInstrKind.FmvXW, GpScratch0, source);
                return GpScratch0;
            }

            if (IsFloat64(operand.Type) && _owner._target.Is64Bit)
            {
                EmitFloatingMoveToInteger(RVInstrKind.FmvXD, GpScratch0, source);
                return GpScratch0;
            }

            throw HelperRequired(instruction, SelectScalarMoveHelper(operand.Type),
                "Floating-point argument bit move to an integer ABI register requires a runtime helper.");
        }

        private void StoreArgumentValue(MachineRegister source, AbiLocation location, int size)
        {
            if (location.Kind == AbiLocationKind.Register)
            {
                MoveRegister(location.Register, source);
                return;
            }

            if (location.Kind == AbiLocationKind.Stack)
            {
                (MachineRegister destinationBase, int destinationOffset) = OutgoingArgument(location);
                StoreToMemory(source, destinationBase, destinationOffset, size);
                return;
            }

            throw new InvalidOperationException("Invalid argument ABI location.");
        }

        // No value lives in a caller-saved register across an unwind, so any of them can hold the selector while the exception moves into its register
        private void EmitLandingPad(LirInstruction instruction)
        {
            MachineRegister selector = CAbi.LandingPadSelectorRegister(_owner._target);
            SetIntegerRepresentation(selector, CanonicalIntegerRepresentation(new QualifiedType(TypeCatalog.Instance.Int)));
            if (instruction.Result is not null && GetWritableRegister(instruction.Result, GpScratch0) == selector)
            {
                MoveRegister(GpScratch0, selector);
                selector = GpScratch0;
            }

            EmitCallResult(instruction);
            if (instruction.ParallelCopies is [LirParallelCopy copy])
            {
                MachineRegister destination = GetWritableRegister(copy.Destination, selector);
                MoveRegister(destination, selector);
                StoreWritableRegisterIfSpilled(copy.Destination, destination);
            }
        }

        private void EmitCallResult(LirInstruction instruction)
        {
            if (instruction.Result is null)
                return;

            var value = CAbi.ClassifyValue(_owner._target, instruction.Result.Type, isReturn: true, isVariadicUnnamedArgument: false);
            if (value.PassingKind == AbiPassingKind.Indirect)
                return;

            if (IsAggregateType(instruction.Result.Type))
            {
                if (value.PassingKind == AbiPassingKind.Indirect)
                    return;

                var destinationAddress = MaterializeVirtualRegisterStorageAddress(instruction.Result, GpScratch0);
                for (var i = 0; i < value.Segments.Length; i++)
                {
                    var segment = value.Segments[i];
                    StoreRawBitsToAddress(CAbi.SegmentReturnRegister(value, i), destinationAddress, segment.Offset, segment.Size, BlockAlignment(instruction.Result.Type));
                }
                return;
            }

            if (value.PassingKind == AbiPassingKind.MultiRegister)
            {
                var destinationAddress = MaterializeVirtualRegisterStorageAddress(instruction.Result, GpScratch0);
                for (var i = 0; i < value.Segments.Length; i++)
                {
                    var segment = value.Segments[i];
                    StoreRawBitsToAddress(CAbi.SegmentReturnRegister(value, i), destinationAddress, segment.Offset, segment.Size, BlockAlignment(instruction.Result.Type));
                }
                return;
            }

            var returnsFloating = value.Segments.Length != 0 && value.Segments[0].RegisterClass == AbiRegisterClass.Floating;
            var dst = GetWritableRegister(instruction.Result, returnsFloating ? FpScratch0 : GpScratch0);
            if (!returnsFloating)
                SetIntegerRepresentation(MachineRegister.X10, CanonicalIntegerRepresentation(instruction.Result.Type));
            MoveRegister(dst, returnsFloating ? MachineRegister.F10 : MachineRegister.X10);
            NormalizeScalarRegister(dst, instruction.Result.Type);
            StoreWritableRegisterIfSpilled(instruction.Result, dst);
        }

        private bool TryResolveDirectCallLabel(LirOperand callee, out string label)
        {
            label = string.Empty;
            if (callee.Kind != LirOperandKind.Symbol || callee.Symbol is not FunctionSymbol function)
                return false;

            if (_owner._functionLabels.TryGetValue(function, out label!))
                return true;
            if (_owner._functionLabelsByName.TryGetValue(function.Name, out label!))
                return true;
            if (_owner._fileScopeLinkage.IsInternal(function))
                throw new InvalidOperationException($"Undefined internal function '{function.Name}'.");

            label = _owner.CreateExternalLabel(function.Name);
            _owner._symbols.Add(new RVObjectSymbol(label, string.Empty, 0, 0, RVObjectSymbolBinding.External, RVObjectSymbolKind.Function));
            return true;
        }

        private void EmitVaStart(LirInstruction instruction)
        {
            if (instruction.Operands.Length == 1)
            {
                var ap = LoadOperand(instruction.Operands[0], GpScratch0);
                if (_allocation.Frame.HasVarArgsPointer)
                    LoadFromMemory(GpScratch1, FrameBase, _allocation.Frame.VarArgsPointerOffset, _owner._target.PointerSize, signed: false);
                else
                    MoveRegister(GpScratch1, MachineRegister.X0);
                StoreRegister(GpScratch1, ap, 0, _owner._target.PointerSize);
                return;
            }

            if (instruction.Result is null)
                return;
            var destination = GetWritableRegister(instruction.Result, GpScratch0);
            if (_allocation.Frame.HasVarArgsPointer)
                LoadFromMemory(destination, FrameBase, _allocation.Frame.VarArgsPointerOffset, _owner._target.PointerSize, signed: false);
            else
                MoveRegister(destination, MachineRegister.X0);
            StoreWritableRegisterIfSpilled(instruction.Result, destination);
        }

        private void EmitVaArg(LirInstruction instruction)
        {
            if (instruction.Operands.Length != 4)
                throw Unsupported(instruction, "VaArg expects a va_list pointer, kind, size, and alignment.");
            if (instruction.Result is null)
                return;

            var size = Math.Max(1, ImmediateToInt32(instruction.Operands[2]));
            var align = Math.Max(1, ImmediateToInt32(instruction.Operands[3]));
            var ap = LoadOperand(instruction.Operands[0], GpScratch0);
            LoadFromMemory(GpScratch1, ap, 0, _owner._target.PointerSize, signed: false);
            bool indirect = CAbi.PassesVariadicByReference(_owner._target, size);
            AlignPointerRegister(GpScratch1, indirect ? 1 : Math.Min(align, CAbi.MaxArgumentAlignment(_owner._target)));
            MachineRegister destination = GetWritableRegister(instruction.Result, GpScratch2);
            MoveRegister(destination, GpScratch1);
            AddImmediate(GpScratch1, GpScratch1, indirect ? _owner._target.PointerSize : AlignUp(size, _owner._target.PointerSize), GpScratch3);
            StoreRegister(GpScratch1, ap, 0, _owner._target.PointerSize);
            if (indirect)
                LoadFromMemory(destination, destination, 0, _owner._target.PointerSize, signed: false);
            StoreWritableRegisterIfSpilled(instruction.Result, destination);
        }

        private void AlignPointerRegister(MachineRegister register, int alignment)
        {
            if (alignment <= 1)
                return;
            AddImmediate(register, register, alignment - 1, GpScratch2);
            LoadImmediate(GpScratch2, -alignment);
            Emit(RVInstruction.R(RVInstrKind.And, ToRegister(register), ToRegister(register), ToRegister(GpScratch2)));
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
            var trueFallsThrough = IsFallthroughTarget(instruction.TrueTarget);
            var falseFallsThrough = IsFallthroughTarget(instruction.FalseTarget);
            MachineRegister cond;
            if (IsFloatType(instruction.Operands[0].Type))
            {
                RequireFloatingHardware(instruction.Operands[0].Type, instruction);
                var fcond = LoadOperand(instruction.Operands[0], FpScratch0);
                LoadFloatingImmediate(FpScratch1, 0.0, instruction.Operands[0].Type);
                EmitFloatingCompare(IsFloat32(instruction.Operands[0].Type) ? RVInstrKind.FeqS : RVInstrKind.FeqD, GpScratch0, fcond, FpScratch1);
                EmitImm(RVInstrKind.Xori, GpScratch0, GpScratch0, 1);
                cond = GpScratch0;
            }
            else if (RequiresStackBackedScalar(instruction.Operands[0].Type))
            {
                cond = EmitStackBackedScalarNonZero(instruction.Operands[0], instruction);
            }
            else
            {
                cond = LoadIntegerSourceOperand(instruction.Operands[0], GpScratch0);
            }

            if (trueFallsThrough && !falseFallsThrough)
            {
                EmitBranch(RVInstrKind.Beq, cond, MachineRegister.X0, LabelOf(instruction.FalseTarget));
                return;
            }

            EmitBranch(RVInstrKind.Bne, cond, MachineRegister.X0, LabelOf(instruction.TrueTarget));
            if (!falseFallsThrough)
                EmitJump(LabelOf(instruction.FalseTarget));
        }

        private void EmitComparisonBranch(LirInstruction instruction)
        {
            var left = instruction.Operands[0];
            var right = instruction.Operands[1];

            if (IsFloatType(left.Type) || IsFloatType(right.Type))
            {
                var floatType = SelectFloatingOperationType(left.Type, right.Type, IsFloatType(left.Type) ? left.Type : right.Type);
                RequireFloatingHardware(floatType, instruction);
                var leftRegister = LoadOperandAsFloating(left, floatType, FpScratch1, instruction);
                var rightRegister = LoadOperandAsFloating(right, floatType, FpScratch2, instruction);
                EmitFloatingRelation(instruction.Operator, floatType, GpScratch0, leftRegister, rightRegister);
                if (PrefersInvertedBranch(instruction))
                {
                    EmitBranch(RVInstrKind.Beq, GpScratch0, MachineRegister.X0, LabelOf(instruction.FalseTarget));
                    return;
                }

                EmitBranch(RVInstrKind.Bne, GpScratch0, MachineRegister.X0, LabelOf(instruction.TrueTarget));
                if (!IsFallthroughTarget(instruction.FalseTarget))
                    EmitJump(LabelOf(instruction.FalseTarget));
                return;
            }

            if (IsRv32WideInteger(left.Type) || IsRv32WideInteger(right.Type))
            {
                EmitWideComparisonBranch(instruction);
                return;
            }

            if (RequiresStackBackedScalar(left.Type) || RequiresStackBackedScalar(right.Type))
                throw HelperRequired(instruction, SelectScalarMoveHelper(left.Type), "Comparison branch on a scalar wider than one machine register is not implemented yet.");

            var leftRegisterInteger = LoadIntegerSourceOperand(left, GpScratch1);
            var rightRegisterInteger = LoadIntegerSourceOperand(right, GpScratch2);
            var signed = IsSignedIntegerType(left.Type) || IsSignedIntegerType(right.Type);
            var opcode = SelectIntegerBranchOpcode(instruction.Operator, signed, out var swapOperands);
            var first = swapOperands ? rightRegisterInteger : leftRegisterInteger;
            var second = swapOperands ? leftRegisterInteger : rightRegisterInteger;

            if (PrefersInvertedBranch(instruction))
            {
                EmitBranch(InvertBranchOpcode(opcode), first, second, LabelOf(instruction.FalseTarget));
                return;
            }

            EmitBranch(opcode, first, second, LabelOf(instruction.TrueTarget));
            if (!IsFallthroughTarget(instruction.FalseTarget))
                EmitJump(LabelOf(instruction.FalseTarget));
        }

        /// <summary>Reports whether the true target falls through, so branching on the negated condition removes the jump</summary>
        private bool PrefersInvertedBranch(LirInstruction instruction)
            => IsFallthroughTarget(instruction.TrueTarget) && !IsFallthroughTarget(instruction.FalseTarget);

        private static RVInstrKind InvertBranchOpcode(RVInstrKind opcode)
            => opcode switch
            {
                RVInstrKind.Beq => RVInstrKind.Bne,
                RVInstrKind.Bne => RVInstrKind.Beq,
                RVInstrKind.Blt => RVInstrKind.Bge,
                RVInstrKind.Bge => RVInstrKind.Blt,
                RVInstrKind.Bltu => RVInstrKind.Bgeu,
                RVInstrKind.Bgeu => RVInstrKind.Bltu,
                _ => throw new ArgumentOutOfRangeException(nameof(opcode)),
            };

        private void EmitWideComparisonBranch(LirInstruction instruction)
        {
            var left = instruction.Operands[0];
            var right = instruction.Operands[1];
            LoadWideIntegerBranchOperand(left, GpScratch0, GpScratch1, instruction, out var leftLow, out var leftHigh);
            LoadWideIntegerBranchOperand(right, GpScratch2, GpScratch3, instruction, out var rightLow, out var rightHigh);
            var trueLabel = LabelOf(instruction.TrueTarget);
            var falseLabel = LabelOf(instruction.FalseTarget);

            if (instruction.Operator == "==")
            {
                EmitBranch(RVInstrKind.Bne, leftHigh, rightHigh, falseLabel);
                EmitBranch(RVInstrKind.Beq, leftLow, rightLow, trueLabel);
            }
            else if (instruction.Operator == "!=")
            {
                EmitBranch(RVInstrKind.Bne, leftHigh, rightHigh, trueLabel);
                EmitBranch(RVInstrKind.Bne, leftLow, rightLow, trueLabel);
            }
            else
            {
                var signed = IsSignedIntegerType(left.Type) || IsSignedIntegerType(right.Type);
                var highLess = signed ? RVInstrKind.Blt : RVInstrKind.Bltu;
                switch (instruction.Operator)
                {
                    case "<":
                        EmitBranch(highLess, leftHigh, rightHigh, trueLabel);
                        EmitBranch(highLess, rightHigh, leftHigh, falseLabel);
                        EmitBranch(RVInstrKind.Bltu, leftLow, rightLow, trueLabel);
                        break;
                    case "<=":
                        EmitBranch(highLess, leftHigh, rightHigh, trueLabel);
                        EmitBranch(highLess, rightHigh, leftHigh, falseLabel);
                        EmitBranch(RVInstrKind.Bgeu, rightLow, leftLow, trueLabel);
                        break;
                    case ">":
                        EmitBranch(highLess, rightHigh, leftHigh, trueLabel);
                        EmitBranch(highLess, leftHigh, rightHigh, falseLabel);
                        EmitBranch(RVInstrKind.Bltu, rightLow, leftLow, trueLabel);
                        break;
                    case ">=":
                        EmitBranch(highLess, rightHigh, leftHigh, trueLabel);
                        EmitBranch(highLess, leftHigh, rightHigh, falseLabel);
                        EmitBranch(RVInstrKind.Bgeu, leftLow, rightLow, trueLabel);
                        break;
                    default:
                        throw Unsupported(instruction, $"Unsupported comparison branch operator '{instruction.Operator}'.");
                }
            }

            if (!IsFallthroughTarget(instruction.FalseTarget))
                EmitJump(falseLabel);
        }

        private MachineRegister LoadIntegerSourceOperand(LirOperand operand, MachineRegister preferred)
        {
            if (IsZeroIntegerImmediate(operand))
                return MachineRegister.X0;
            return LoadOperand(operand, preferred);
        }

        private void LoadWideIntegerBranchOperand(
            LirOperand operand,
            MachineRegister lowScratch,
            MachineRegister highScratch,
            LirInstruction instruction,
            out MachineRegister low,
            out MachineRegister high)
        {
            if (IsZeroIntegerImmediate(operand))
            {
                low = MachineRegister.X0;
                high = MachineRegister.X0;
                return;
            }

            LoadWideIntegerOperand(operand, lowScratch, highScratch, instruction);
            low = lowScratch;
            high = highScratch;
        }

        private static RVInstrKind SelectIntegerBranchOpcode(string op, bool signed, out bool swapOperands)
        {
            swapOperands = false;
            switch (op)
            {
                case "==": return RVInstrKind.Beq;
                case "!=": return RVInstrKind.Bne;
                case "<": return signed ? RVInstrKind.Blt : RVInstrKind.Bltu;
                case ">=": return signed ? RVInstrKind.Bge : RVInstrKind.Bgeu;
                case ">":
                    swapOperands = true;
                    return signed ? RVInstrKind.Blt : RVInstrKind.Bltu;
                case "<=":
                    swapOperands = true;
                    return signed ? RVInstrKind.Bge : RVInstrKind.Bgeu;
                default:
                    throw new ArgumentOutOfRangeException(nameof(op));
            }
        }

        private static bool IsComparisonOperator(string op)
            => op is "==" or "!=" or "<" or "<=" or ">" or ">=";

        private void EmitStackBackedScalarIsZero(LirVirtualRegister destinationRegister, LirOperand operand, LirInstruction instruction)
        {
            var destination = GetWritableRegister(destinationRegister, GpScratch0);
            var nonZero = EmitStackBackedScalarNonZero(operand, instruction);
            EmitImm(RVInstrKind.Sltiu, destination, nonZero, 1);
            StoreWritableRegisterIfSpilled(destinationRegister, destination);
        }

        private MachineRegister EmitStackBackedScalarNonZero(LirOperand operand, LirInstruction instruction)
        {
            var sourceAddress = MaterializeScalarStorageAddress(operand, GpScratch1, instruction);
            MoveRegister(GpScratch0, MachineRegister.X0);
            var size = SizeOf(operand.Type);
            var registerSize = Math.Max(1, _owner._target.RegisterSize);
            for (var offset = 0; offset < size; offset += registerSize)
            {
                var segmentSize = Math.Min(registerSize, size - offset);
                LoadRawBitsFromMemory(GpScratch2, sourceAddress, offset, segmentSize, _owner._target.RegisterSize);
                Emit(RVInstruction.R(RVInstrKind.Or, ToRegister(GpScratch0), ToRegister(GpScratch0), ToRegister(GpScratch2)));
            }
            return GpScratch0;
        }

        private void EmitSwitch(LirInstruction instruction)
        {
            if (instruction.Operands.Length != 1)
                throw Unsupported(instruction, "Switch expects one key operand.");
            if (IsRv32WideInteger(instruction.Operands[0].Type))
            {
                LoadWideIntegerBranchOperand(instruction.Operands[0], GpScratch0, GpScratch1, instruction, out var keyLow, out var keyHigh);
                foreach (var @case in instruction.SwitchCases)
                {
                    var next = _owner.CreateLocalLabel(_functionLabel + "_i64_switch_next");
                    var value = unchecked((ulong)ImmediateToInt64(@case.Value));
                    var lowValue = unchecked((int)value);
                    var highValue = unchecked((int)(value >> 32));
                    var lowRegister = lowValue == 0 ? MachineRegister.X0 : GpScratch2;
                    var highRegister = highValue == 0 ? MachineRegister.X0 : GpScratch3;
                    if (lowRegister != MachineRegister.X0)
                        LoadImmediate(lowRegister, lowValue);
                    if (highRegister != MachineRegister.X0)
                        LoadImmediate(highRegister, highValue);
                    EmitBranch(RVInstrKind.Bne, keyHigh, highRegister, next);
                    EmitBranch(RVInstrKind.Beq, keyLow, lowRegister, LabelOf(@case.Target));
                    _owner._text.DefineLabel(next);
                }

                if (!IsFallthroughTarget(instruction.Target))
                    EmitJump(LabelOf(instruction.Target));
                return;
            }
            if (RequiresStackBackedScalar(instruction.Operands[0].Type))
                throw HelperRequired(instruction, SelectScalarMoveHelper(instruction.Operands[0].Type), "Switch on scalar wider than one machine register is not implemented yet.");

            if (TryEmitSwitchTable(instruction, SizeOf(instruction.Operands[0].Type)))
                return;

            var key = LoadIntegerSourceOperand(instruction.Operands[0], GpScratch0);
            foreach (var @case in instruction.SwitchCases)
            {
                var caseValue = CanonicalConstant(ImmediateToInt64(@case.Value), instruction.Operands[0].Type);
                var caseRegister = caseValue == 0 ? MachineRegister.X0 : GpScratch1;
                if (caseRegister != MachineRegister.X0)
                    LoadImmediate(caseRegister, caseValue);
                EmitBranch(RVInstrKind.Beq, key, caseRegister, LabelOf(@case.Target));
            }

            if (!IsFallthroughTarget(instruction.Target))
                EmitJump(LabelOf(instruction.Target));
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
                if (!_labels.TryGetValue(plan.Targets[i], out var targetLabel))
                    return false;
                targetLabels[i] = targetLabel;
            }

            var index = LoadIntegerSourceOperand(instruction.Operands[0], GpScratch0);
            if (plan.Minimum != 0)
            {
                // A 32-bit key is sign-extended whatever its signedness, so the bias wraps in 32 bits
                var wordOp = _owner._target.Is64Bit && size == 4;
                var bias = unchecked(-plan.Minimum);
                if (FitsSignedImmediate(bias, 12))
                {
                    EmitImm(wordOp ? RVInstrKind.Addiw : RVInstrKind.Addi, GpScratch0, index, (int)bias);
                }
                else
                {
                    LoadImmediate(GpScratch1, CanonicalConstant(plan.Minimum, instruction.Operands[0].Type));
                    Emit(RVInstruction.R(wordOp ? RVInstrKind.Subw : RVInstrKind.Sub, ToRegister(GpScratch0), ToRegister(index), ToRegister(GpScratch1)));
                }
                index = GpScratch0;
                SetIntegerRepresentation(GpScratch0, IntegerRepresentationFact.Unknown);
            }

            LoadImmediate(GpScratch1, plan.Targets.Length);
            EmitBranch(RVInstrKind.Bgeu, index, GpScratch1, LabelOf(instruction.Target));

            MaterializeSymbolAddress(_owner.CreateJumpTable(targetLabels), GpScratch1);
            if (_owner._machineTarget.HasB)
            {
                Emit(RVInstruction.R(RVInstrKind.Sh2Add, ToRegister(GpScratch2), ToRegister(index), ToRegister(GpScratch1)));
            }
            else
            {
                Emit(RVInstruction.I(RVInstrKind.Slli, ToRegister(GpScratch2), ToRegister(index), 2));
                Emit(RVInstruction.R(RVInstrKind.Add, ToRegister(GpScratch2), ToRegister(GpScratch1), ToRegister(GpScratch2)));
            }
            Emit(RVInstruction.I(RVInstrKind.Lw, ToRegister(GpScratch2), ToRegister(GpScratch2), 0));
            Emit(RVInstruction.R(RVInstrKind.Add, ToRegister(GpScratch2), ToRegister(GpScratch2), ToRegister(GpScratch1)));
            Emit(RVInstruction.I(RVInstrKind.Jalr, RVRegister.X0, ToRegister(GpScratch2), 0));
            SetIntegerRepresentation(GpScratch2, IntegerRepresentationFact.Unknown);
            return true;
        }

        private void EmitReturn(LirInstruction instruction)
        {
            if (instruction.Operands.Length == 1 && instruction.Operands[0].Kind == LirOperandKind.Segments)
            {
                MoveReturnSegments(instruction);
                LeaveFunction();
                return;
            }
            if (instruction.Operator.Length != 0 || instruction.Operands.Length == 0 || IsVoid(instruction.Operands[0].Type))
            {
                LeaveFunction();
                return;
            }

            var operand = instruction.Operands[0];
            if (IsAggregateType(operand.Type))
            {
                var value = CAbi.ClassifyValue(_owner._target, operand.Type, isReturn: true, isVariadicUnnamedArgument: false);
                MaterializeOperandStorageAddress(operand, GpScratch0, instruction);
                if (value.PassingKind == AbiPassingKind.Indirect)
                {
                    MaterializeIncomingHiddenReturnBufferAddress(GpScratch1);
                    CopyMemory(GpScratch1, GpScratch0, value.Size, BlockAlignment(operand.Type));
                    LeaveFunction();
                    return;
                }

                for (var i = 0; i < value.Segments.Length; i++)
                {
                    var segment = value.Segments[i];
                    LoadRawBitsFromMemory(CAbi.SegmentReturnRegister(value, i), GpScratch0, segment.Offset, segment.Size, BlockAlignment(operand.Type));
                }

                LeaveFunction();
                return;
            }

            var returnType = _function.Symbol?.FunctionType?.ReturnType ?? operand.Type;
            var returnAbi = CAbi.ClassifyValue(_owner._target, returnType, isReturn: true, isVariadicUnnamedArgument: false);
            if (returnAbi.PassingKind == AbiPassingKind.Indirect)
            {
                var sourceAddress = MaterializeScalarStorageAddress(operand, GpScratch0, instruction);
                MaterializeIncomingHiddenReturnBufferAddress(GpScratch1);
                CopyMemory(GpScratch1, sourceAddress, returnAbi.Size, BlockAlignment(returnType));
                LeaveFunction();
                return;
            }

            if (returnAbi.PassingKind == AbiPassingKind.MultiRegister)
            {
                var sourceAddress = MaterializeScalarStorageAddress(operand, GpScratch0, instruction);
                for (var i = 0; i < returnAbi.Segments.Length; i++)
                {
                    var segment = returnAbi.Segments[i];
                    LoadRawBitsFromMemory(CAbi.SegmentReturnRegister(returnAbi, i), sourceAddress, segment.Offset, segment.Size, BlockAlignment(returnType));
                }
                LeaveFunction();
                return;
            }
            var returnRegister = returnAbi.Segments.Length != 0 && returnAbi.Segments[0].RegisterClass == AbiRegisterClass.Floating ? MachineRegister.F10 : MachineRegister.X10;
            LoadOperandIntoAs(operand, returnRegister, returnType, instruction);
            LeaveFunction();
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

            foreach (var (move, from, to) in RegisterMoveSequencer.Order(destinations, sources, register => IsFloatRegister(register) ? FpScratch0 : GpScratch0))
            {
                if (from != MachineRegister.Invalid)
                    MoveRegister(to, from);
                else
                    LoadOperandIntoAs(parts[move], to, parts[move].Type, instruction);
            }
        }

        private void EmitReturnBuffer(LirInstruction instruction)
        {
            var destination = GetWritableRegister(instruction.Result!, GpScratch0);
            MaterializeIncomingHiddenReturnBufferAddress(destination);
            StoreWritableRegisterIfSpilled(instruction.Result!, destination);
        }

        private void LeaveFunction()
        {
            bool isEpilogueNext = _fallthroughBlock is null && !_epilogueEmitted;
            if (!isEpilogueNext && _totalFrameSize == 0)
            {
                EmitReturnInstruction();
                return;
            }

            _epilogueReferenced = true;
            if (!isEpilogueNext)
                EmitJump(_epilogueLabel);
        }

        public void EmitSharedEpilogue()
        {
            if (!_epilogueReferenced || _epilogueEmitted)
                return;

            _epilogueEmitted = true;
            ClearIntegerRepresentationFacts();
            _owner._text.DefineLabel(_epilogueLabel);
            EmitFrameTeardown();
            EmitReturnInstruction();
        }

        private void EmitFrameTeardown()
        {
            var secondStep = _totalFrameSize - _firstStackStep;
            if (_allocation.Frame.HasDynamicStack)
            {
                MoveRegister(Sp, FramePointer);
                LoadFromMemory(FramePointer, Sp, _allocation.Frame.FrameBaseSaveOffset, _owner._target.PointerSize, signed: false);
            }
            AdjustStack(secondStep);
            if (_hasCalls)
                LoadFromMemory(Ra, Sp, _raSaveOffset - secondStep, _owner._target.PointerSize, signed: false);
            foreach (var pair in _allocation.Frame.SavedRegisterOffsets.OrderByDescending(static p => p.Value))
                LoadFromMemory(pair.Key, Sp, pair.Value - secondStep, RegisterSaveSize(pair.Key), signed: false);
            AdjustStack(_firstStackStep);
        }

        private void EmitParallelCopy(LirInstruction instruction)
        {
            if (instruction.ParallelCopies.Length == 0)
                return;

            var copies = instruction.ParallelCopies.Where(RequiresPhysicalParallelCopy).ToArray();
            if (copies.Length == 0)
                return;

            if (copies.Length == 1)
            {
                EmitDirectParallelCopy(copies[0], instruction);
                return;
            }

            if (CanEmitDirectParallelCopies(copies))
            {
                foreach (var copy in copies)
                    EmitDirectParallelCopy(copy, instruction);
                return;
            }

            // Copies that read what another one writes only need an order, not a detour through
            // the frame, and one exists unless the reads and writes form a cycle
            if (!HasBlockCopyParallelCopy(copies) &&
                _allocation.TryOrderParallelCopies(copies, out var ordered))
            {
                foreach (var copy in ordered)
                    EmitDirectParallelCopy(copy, instruction);
                return;
            }

            if (_allocation.TrySequenceCyclicParallelCopy(instruction, copies, out ImmutableArray<(int Copy, MachineRegister From, MachineRegister To)> steps))
            {
                foreach ((int copy, MachineRegister from, MachineRegister to) in steps)
                {
                    if (from == MachineRegister.Invalid)
                        LoadOperandIntoAs(copies[copy].Source, to, copies[copy].Destination.Type, instruction);
                    else
                        MoveRegister(to, from);
                }
                return;
            }

            if (_allocation.Frame.ParallelCopyTempSize == 0 && _allocation.Frame.ScalableCopySlotCount == 0)
                throw Unsupported(instruction, "Parallel copy requires a temporary frame area.");

            var tempOffset = _allocation.Frame.ParallelCopyTempOffset;
            var tempCursor = 0;
            int scalableCursor = _allocation.Frame.ScalableSpillCount;
            foreach (var copy in copies)
            {
                if (copy.Destination.Type.Type is VectorType vector && vector.IsScalable)
                {
                    var source = LoadOperand(copy.Source, VecScratch0);
                    StoreRegisterToFrame(source, StackFrameMap.ScalableOffset(scalableCursor++), copy.Destination.Type);
                }
                else if (RequiresBlockCopyStorage(copy.Destination.Type))
                {
                    var sourceAddress = IsAggregateType(copy.Destination.Type)
                        ? MaterializeAnyStorageAddress(copy.Source, GpScratch0, instruction)
                        : MaterializeScalarStorageAddress(copy.Source, GpScratch0, instruction);
                    AddImmediate(GpScratch1, FrameBase, tempOffset + tempCursor);
                    CopyMemory(GpScratch1, sourceAddress, SizeOf(copy.Destination.Type), BlockAlignment(copy.Destination.Type));
                    tempCursor += AlignUp(SizeOf(copy.Destination.Type), _allocationOptions.SpillSlotAlignment);
                }
                else
                {
                    var source = LoadOperand(copy.Source, PreferredScratch(copy.Source.Type, GpScratch0, FpScratch0, VecScratch0));
                    StoreToMemory(source, FrameBase, tempOffset + tempCursor, SizeOfRegisterType(copy.Destination.Type));
                    tempCursor += AlignUp(SizeOfRegisterType(copy.Destination.Type), _allocationOptions.SpillSlotAlignment);
                }
            }

            tempCursor = 0;
            scalableCursor = _allocation.Frame.ScalableSpillCount;
            foreach (var copy in copies)
            {
                if (copy.Destination.Type.Type is VectorType vector && vector.IsScalable)
                {
                    var destination = GetWritableRegister(copy.Destination, VecScratch0);
                    LoadRegisterFromFrame(destination, StackFrameMap.ScalableOffset(scalableCursor++), copy.Destination.Type);
                    StoreWritableRegisterIfSpilled(copy.Destination, destination);
                }
                else if (RequiresBlockCopyStorage(copy.Destination.Type))
                {
                    var dest = MaterializeVirtualRegisterStorageAddress(copy.Destination, GpScratch0);
                    AddImmediate(GpScratch1, FrameBase, tempOffset + tempCursor);
                    CopyMemory(dest, GpScratch1, SizeOf(copy.Destination.Type), BlockAlignment(copy.Destination.Type));
                    tempCursor += AlignUp(SizeOf(copy.Destination.Type), _allocationOptions.SpillSlotAlignment);
                }
                else
                {
                    var destination = GetWritableRegister(copy.Destination, PreferredScratch(copy.Destination.Type, GpScratch0, FpScratch0, VecScratch0));
                    LoadFromMemory(destination, FrameBase, tempOffset + tempCursor, SizeOfRegisterType(copy.Destination.Type), IsCanonicallySignExtended(copy.Destination.Type));
                    NormalizeScalarRegister(destination, copy.Destination.Type);
                    StoreWritableRegisterIfSpilled(copy.Destination, destination);
                    tempCursor += AlignUp(SizeOfRegisterType(copy.Destination.Type), _allocationOptions.SpillSlotAlignment);
                }
            }
        }

        private bool RequiresPhysicalParallelCopy(LirParallelCopy copy)
        {
            if (copy.Destination.RegisterClass is LirRegisterClass.Void or LirRegisterClass.Memory)
                return false;
            if (copy.Source.Kind is LirOperandKind.Void or LirOperandKind.None)
                return false;
            if (copy.Source.Kind == LirOperandKind.Register && copy.Source.Register?.RegisterClass is LirRegisterClass.Void or LirRegisterClass.Memory)
                return false;
            return !ReferencesSamePhysicalStorage(copy.Source, copy.Destination);
        }

        private bool CanEmitDirectParallelCopies(IReadOnlyList<LirParallelCopy> copies)
            => !HasBlockCopyParallelCopy(copies) && !HasPhysicalStorageClobber(copies);

        private bool HasBlockCopyParallelCopy(IReadOnlyList<LirParallelCopy> copies)
        {
            foreach (var copy in copies)
                if (RequiresBlockCopyStorage(copy.Destination.Type))
                    return true;
            return false;
        }

        private bool HasPhysicalStorageClobber(IReadOnlyList<LirParallelCopy> copies)
        {
            for (var i = 0; i < copies.Count; i++)
            {
                var destination = copies[i].Destination;
                var hasDestinationRegister = TryGetPhysicalRegister(destination, out var destinationRegister);
                var hasDestinationStackOffset = TryGetStackOffset(destination, out var destinationStackOffset);
                if (!hasDestinationRegister && !hasDestinationStackOffset)
                    continue;

                for (var j = 0; j < copies.Count; j++)
                {
                    if (i == j && ReferencesSamePhysicalStorage(copies[j].Source, destination))
                        continue;

                    if (hasDestinationRegister && TryGetPhysicalRegister(copies[j].Source, out var sourceRegister) && sourceRegister == destinationRegister)
                        return true;
                    if (hasDestinationStackOffset && TryGetStackOffset(copies[j].Source, out var sourceStackOffset) && sourceStackOffset == destinationStackOffset)
                        return true;
                }
            }

            return false;
        }

        private void EmitDirectParallelCopy(LirParallelCopy copy, LirInstruction instruction)
        {
            if (!RequiresPhysicalParallelCopy(copy))
                return;
            if (IsAggregateType(copy.Destination.Type))
            {
                EmitAggregateCopyToRegisterStorage(copy.Destination, copy.Source, instruction);
                return;
            }

            if (RequiresStackBackedScalar(copy.Destination.Type))
            {
                EmitStackBackedScalarCopy(copy.Destination, copy.Source, instruction);
                return;
            }

            var destination = GetWritableRegister(copy.Destination, PreferredScratch(copy.Destination.Type, GpScratch0, FpScratch0, VecScratch0));
            LoadOperandIntoAs(copy.Source, destination, copy.Destination.Type, instruction);
            StoreWritableRegisterIfSpilled(copy.Destination, destination);
        }

        private bool TryGetPhysicalRegister(LirVirtualRegister register, out MachineRegister physicalRegister)
        {
            physicalRegister = default;
            if (!_allocation.TryGetAllocation(register, out var allocation) || allocation.IsSpilled)
                return false;
            physicalRegister = allocation.PhysicalRegister;
            return true;
        }

        private bool TryGetPhysicalRegister(LirOperand operand, out MachineRegister physicalRegister)
        {
            physicalRegister = default;
            if (operand.Kind != LirOperandKind.Register || operand.Register is null)
                return false;
            return TryGetPhysicalRegister(operand.Register, out physicalRegister);
        }

        private bool TryGetStackOffset(LirVirtualRegister register, out int stackOffset)
        {
            stackOffset = 0;
            if (!_allocation.TryGetAllocation(register, out var allocation) || !allocation.IsSpilled)
                return false;
            stackOffset = allocation.StackOffset;
            return true;
        }

        private bool TryGetStackOffset(LirOperand operand, out int stackOffset)
        {
            stackOffset = 0;
            if (operand.Kind != LirOperandKind.Register || operand.Register is null)
                return false;
            return TryGetStackOffset(operand.Register, out stackOffset);
        }

        private bool ReferencesSamePhysicalStorage(LirOperand source, LirVirtualRegister destination)
        {
            if (source.Kind != LirOperandKind.Register || source.Register is null)
                return false;
            if (!_allocation.TryGetAllocation(source.Register, out var sourceAllocation) || !_allocation.TryGetAllocation(destination, out var destinationAllocation))
                return false;
            if (!sourceAllocation.IsSpilled && !destinationAllocation.IsSpilled)
                return sourceAllocation.PhysicalRegister == destinationAllocation.PhysicalRegister;
            if (sourceAllocation.IsSpilled && destinationAllocation.IsSpilled)
                return sourceAllocation.StackOffset == destinationAllocation.StackOffset;
            return false;
        }

        private MachineRegister LoadOperandAs(LirOperand operand, QualifiedType targetType, MachineRegister scratch, LirInstruction instruction)
        {
            if (IsRiscVVectorType(targetType))
            {
                if (!IsRiscVVectorType(operand.Type))
                    throw Unsupported(instruction, "Implicit scalar-to-vector load is not supported.");
                return LoadOperand(operand, IsVectorRegister(scratch) ? scratch : VecScratch0);
            }

            if (IsRiscVVectorType(operand.Type))
                throw Unsupported(instruction, "Implicit vector-to-scalar load is not supported.");

            if (IsFloatType(targetType))
            {
                if (!UsesHardwareFloating(targetType) && !IsFloatRegister(scratch))
                {
                    if (IsFloatType(operand.Type) && SameBuiltinFloatingType(operand.Type, targetType))
                        return LoadOperand(operand, scratch);
                    throw HelperRequired(instruction, SelectConversionHelper(operand.Type, targetType), "Software floating-point conversion requires a runtime helper.");
                }
                var destination = IsFloatRegister(scratch) ? scratch : FpScratch0;
                return LoadOperandAsFloating(operand, targetType, destination, instruction);
            }

            if (IsFloatType(operand.Type))
                throw Unsupported(instruction, "Implicit floating-point to non-floating load is not supported.");

            var source = ExtendOperandToWidth(LoadOperand(operand, scratch), operand.Type, SizeOfRegisterType(targetType) * 8, scratch);
            if (!TypesNeedIntegerConversion(operand.Type, targetType) || IntegerRepresentationSatisfies(GetIntegerRepresentation(source), targetType))
                return source;
            if (source != scratch)
                MoveRegister(scratch, source);
            NormalizeIntegerRegister(scratch, targetType);
            return scratch;
        }

        private void LoadOperandIntoAs(LirOperand operand, MachineRegister destination, QualifiedType targetType, LirInstruction instruction)
        {
            var source = LoadOperandAs(operand, targetType, destination, instruction);
            MoveRegister(destination, source, VectorGroupOf(targetType));
        }

        private MachineRegister LoadOperand(LirOperand operand, MachineRegister preferred)
        {
            switch (operand.Kind)
            {
                case LirOperandKind.Register:
                    if (operand.Register is null)
                        throw new InvalidOperationException("Register operand has no register.");
                    return LoadVirtualRegister(operand.Register, preferred);
                case LirOperandKind.Immediate:
                    if (operand.Immediate is string text)
                    {
                        MaterializeSymbolAddress(_owner.CreateStringLiteral(text), preferred);
                        return preferred;
                    }
                    if (IsFloatType(operand.Type))
                    {
                        if (!UsesHardwareFloating(operand.Type) && !IsFloatRegister(preferred))
                        {
                            LoadFloatingImmediateBits(preferred, operand.Immediate, operand.Type);
                            return preferred;
                        }
                        var destination = IsFloatRegister(preferred) ? preferred : FpScratch0;
                        LoadFloatingImmediate(destination, operand.Immediate, operand.Type);
                        return destination;
                    }
                    LoadImmediate(preferred, CanonicalImmediate(operand));
                    NormalizeIntegerRegister(preferred, operand.Type);
                    return preferred;
                case LirOperandKind.StackSlot:
                    if (operand.StackSlot is null)
                        throw new InvalidOperationException("Stack-slot operand has no stack slot.");
                    if (!_allocation.Frame.StackSlotOffsets.TryGetValue(operand.StackSlot, out var offset))
                        throw new InvalidOperationException($"Missing stack slot offset for {operand.StackSlot.Name}.");
                    if (IsRiscVVectorType(operand.Type) && !IsVectorRegister(preferred))
                        preferred = VecScratch0;
                    else if (UsesHardwareFloating(operand.Type) && !IsFloatRegister(preferred))
                        preferred = FpScratch0;
                    LoadFromMemory(preferred, FrameBase, offset, SizeOfRegisterType(operand.Type), IsCanonicallySignExtended(operand.Type));
                    NormalizeScalarRegister(preferred, operand.Type);
                    return preferred;
                case LirOperandKind.Address:
                    if (operand.Address is null)
                        throw new InvalidOperationException("Address operand has no address.");
                    MaterializeAddress(operand.Address, preferred);
                    return preferred;
                case LirOperandKind.Symbol:
                    if (operand.Symbol is null)
                        throw new InvalidOperationException("Symbol operand has no symbol.");
                    MaterializeSymbolAddress(_owner.GetSymbolLabel(operand.Symbol), preferred);
                    return preferred;
                case LirOperandKind.Undefined:
                case LirOperandKind.Void:
                case LirOperandKind.None:
                    if (IsRiscVVectorType(operand.Type))
                    {
                        if (!IsVectorRegister(preferred))
                            preferred = VecScratch0;
                        ZeroVectorRegister(preferred, VectorGroupOf(operand.Type));
                    }
                    else if (IsFloatRegister(preferred) && IsFloatType(operand.Type))
                        LoadFloatingImmediate(preferred, 0.0, operand.Type);
                    else
                        MoveRegister(preferred, MachineRegister.X0);
                    return preferred;
                default:
                    throw new NotSupportedException($"Cannot load LIR operand kind {operand.Kind} into a register.");
            }
        }

        private MachineRegister LoadVirtualRegister(LirVirtualRegister register, MachineRegister preferred)
        {
            if (IsAggregateType(register.Type) || RequiresStackBackedScalar(register.Type))
                throw new NotSupportedException($"Virtual register {register.Name} cannot be loaded as a single scalar register.");
            var alloc = _allocation[register];
            if (!alloc.IsSpilled)
            {
                if (_useCallPreservationSources &&
                    _allocation.TryGetCallPreservation(_currentInstructionPosition, register, out var preservation))
                {
                    if (preservation.UsesRegister)
                        return preservation.PreservationRegister;

                    if (IsRiscVVectorType(register.Type) && !IsVectorRegister(preferred))
                        preferred = VecScratch0;
                    else if (UsesHardwareFloating(register.Type) && !IsFloatRegister(preferred))
                        preferred = FpScratch0;
                    LoadRegisterFromFrame(preferred, preservation.StackOffset, register.Type);
                    NormalizeScalarRegister(preferred, register.Type);
                    return preferred;
                }

                var canonical = CanonicalIntegerRepresentation(register.Type);
                if (canonical.IsKnown && !_lowBits.IsLowBitsOnly(register) && !GetIntegerRepresentation(alloc.PhysicalRegister).IsKnown)
                    SetIntegerRepresentation(alloc.PhysicalRegister, canonical);
                return alloc.PhysicalRegister;
            }
            if (IsRiscVVectorType(register.Type) && !IsVectorRegister(preferred))
                preferred = VecScratch0;
            else if (UsesHardwareFloating(register.Type) && !IsFloatRegister(preferred))
                preferred = FpScratch0;
            LoadRegisterFromFrame(preferred, alloc.StackOffset, register.Type);
            NormalizeScalarRegister(preferred, register.Type);
            return preferred;
        }

        private MachineRegister GetWritableRegister(LirVirtualRegister register, MachineRegister scratch)
        {
            if (IsAggregateType(register.Type) || RequiresStackBackedScalar(register.Type))
                throw new NotSupportedException($"Virtual register {register.Name} must be accessed through its storage address.");
            var alloc = _allocation[register];
            if (alloc.IsSpilled && IsRiscVVectorType(register.Type) && !IsVectorRegister(scratch))
                scratch = VecScratch0;
            else if (alloc.IsSpilled && UsesHardwareFloating(register.Type) && !IsFloatRegister(scratch))
                scratch = FpScratch0;
            return alloc.IsSpilled ? scratch : alloc.PhysicalRegister;
        }

        private void StoreWritableRegisterIfSpilled(LirVirtualRegister register, MachineRegister source)
        {
            if (IsAggregateType(register.Type) || RequiresStackBackedScalar(register.Type))
                throw new NotSupportedException($"Virtual register {register.Name} must be stored with a block copy.");
            var alloc = _allocation[register];
            if (!alloc.IsSpilled)
                return;
            StoreRegisterToFrame(source, alloc.StackOffset, register.Type);
        }

        private MachineRegister MaterializeVirtualRegisterStorageAddress(LirVirtualRegister register, MachineRegister destination)
        {
            AddImmediate(destination, FrameBase, VirtualRegisterHomeOffset(register));
            return destination;
        }

        private int VirtualRegisterHomeOffset(LirVirtualRegister register)
        {
            if (register.HomeSlot is LirStackSlot home)
                return _allocation.Frame.StackSlotOffsets[home];

            var alloc = _allocation[register];
            if (!alloc.IsSpilled)
                throw new NotSupportedException($"Virtual register {register.Name} must be stack-backed.");
            return alloc.StackOffset;
        }

        private void MaterializeOperandStorageAddress(LirOperand operand, MachineRegister destination, LirInstruction instruction)
        {
            switch (operand.Kind)
            {
                case LirOperandKind.Register:
                    if (operand.Register is null)
                        throw new InvalidOperationException("Register operand has no register.");
                    MaterializeVirtualRegisterStorageAddress(operand.Register, destination);
                    return;
                case LirOperandKind.StackSlot:
                    if (operand.StackSlot is null)
                        throw new InvalidOperationException("Stack-slot operand has no stack slot.");
                    if (!_allocation.Frame.StackSlotOffsets.TryGetValue(operand.StackSlot, out var offset))
                        throw new InvalidOperationException($"Missing stack slot offset for {operand.StackSlot.Name}.");
                    AddImmediate(destination, FrameBase, offset);
                    return;
                case LirOperandKind.Address:
                    if (operand.Address is null)
                        throw new InvalidOperationException("Address operand has no address.");
                    MaterializeAddress(operand.Address, destination);
                    return;
                case LirOperandKind.Immediate:
                    if (operand.Immediate is string text)
                    {
                        MaterializeSymbolAddress(_owner.CreateStringLiteral(text), destination);
                        return;
                    }
                    break;
            }
            throw Unsupported(instruction, $"Cannot materialize storage address for operand kind {operand.Kind}.");
        }

        private MachineRegister MaterializeAnyStorageAddress(LirOperand operand, MachineRegister destination, LirInstruction instruction)
        {
            MaterializeOperandStorageAddress(operand, destination, instruction);
            return destination;
        }

        private MachineRegister MaterializeScalarStorageAddress(LirOperand operand, MachineRegister destination, LirInstruction instruction)
        {
            var size = SizeOf(operand.Type);
            switch (operand.Kind)
            {
                case LirOperandKind.Register:
                    if (operand.Register is null)
                        throw new InvalidOperationException("Register operand has no register.");
                    if (RequiresStackBackedScalar(operand.Type))
                        return MaterializeVirtualRegisterStorageAddress(operand.Register, destination);
                    break;
                case LirOperandKind.StackSlot:
                    if (operand.StackSlot is null)
                        throw new InvalidOperationException("Stack-slot operand has no stack slot.");
                    if (!_allocation.Frame.StackSlotOffsets.TryGetValue(operand.StackSlot, out var stackOffset))
                        throw new InvalidOperationException($"Missing stack slot offset for {operand.StackSlot.Name}.");
                    AddImmediate(destination, FrameBase, stackOffset);
                    return destination;
                case LirOperandKind.Immediate:
                    if (size > _allocation.Frame.FloatingImmediateTempSize)
                        throw HelperRequired(instruction, SelectScalarMoveHelper(operand.Type), "Immediate scalar storage materialization requires a runtime helper.");
                    AddImmediate(destination, FrameBase, _allocation.Frame.FloatingImmediateTempOffset);
                    StoreImmediateScalarToMemory(operand, destination, 0, size, instruction);
                    return destination;
                case LirOperandKind.Undefined:
                case LirOperandKind.Void:
                case LirOperandKind.None:
                    if (size > _allocation.Frame.FloatingImmediateTempSize)
                        throw HelperRequired(instruction, SelectScalarMoveHelper(operand.Type), "Undefined scalar storage materialization requires a runtime helper.");
                    AddImmediate(destination, FrameBase, _allocation.Frame.FloatingImmediateTempOffset);
                    ZeroMemory(destination, size, BlockAlignment(operand.Type));
                    return destination;
            }

            if (size > _allocation.Frame.FloatingImmediateTempSize)
                throw HelperRequired(instruction, SelectScalarMoveHelper(operand.Type), "Scalar storage materialization requires a runtime helper.");

            var source = LoadOperand(operand, UsesHardwareFloating(operand.Type) ? FpScratch0 : GpScratch2);
            AddImmediate(destination, FrameBase, _allocation.Frame.FloatingImmediateTempOffset);
            StoreToMemory(source, destination, 0, Math.Min(SizeOfRegisterType(operand.Type), size));
            return destination;
        }

        private void EmitStackBackedScalarCopy(LirVirtualRegister destination, LirOperand source, LirInstruction instruction)
        {
            var destinationAddress = MaterializeVirtualRegisterStorageAddress(destination, GpScratch0);
            var size = SizeOf(destination.Type);
            if (source.Kind is LirOperandKind.Undefined or LirOperandKind.Void or LirOperandKind.None)
            {
                ZeroMemory(destinationAddress, size, BlockAlignment(destination.Type));
                return;
            }

            if (source.Kind == LirOperandKind.Immediate)
            {
                StoreImmediateScalarToMemory(source, destinationAddress, 0, size, instruction);
                return;
            }

            if (SizeOf(source.Type) != size)
                throw Unsupported(instruction, "Stack-backed scalar copy requires equal source and destination sizes.");

            var sourceAddress = MaterializeScalarStorageAddress(source, GpScratch1, instruction);
            CopyMemory(destinationAddress, sourceAddress, size, BlockAlignment(destination.Type));
        }

        private void StoreImmediateScalarToMemory(LirOperand operand, MachineRegister baseRegister, int offset, int size, LirInstruction instruction)
        {
            var bytes = GetImmediateScalarBytes(operand, size, instruction);
            for (var i = 0; i < size; i++)
            {
                LoadImmediate(GpScratch2, i < bytes.Length ? bytes[i] : 0);
                StoreToMemory(GpScratch2, baseRegister, checked(offset + i), 1);
            }
        }

        private byte[] GetImmediateScalarBytes(LirOperand operand, int size, LirInstruction instruction)
        {
            if (operand.Kind != LirOperandKind.Immediate)
                throw new InvalidOperationException("Expected immediate operand.");

            if (IsFloatType(operand.Type))
            {
                if (IsFloat32(operand.Type))
                    return AdjustConstantBytes(BitConverter.GetBytes(Convert.ToSingle(operand.Immediate, CultureInfo.InvariantCulture)), size);
                if (IsFloat64(operand.Type))
                    return AdjustConstantBytes(BitConverter.GetBytes(Convert.ToDouble(operand.Immediate, CultureInfo.InvariantCulture)), size);
                throw HelperRequired(instruction, SelectScalarMoveHelper(operand.Type), "Unsupported floating-point immediate type.");
            }

            return AdjustConstantBytes(BitConverter.GetBytes(ConvertIntegerConstant(operand.Immediate)), size);
        }

        private byte[] AdjustConstantBytes(byte[] bytes, int size)
        {
            size = Math.Max(1, size);
            var result = new byte[size];
            if (_owner._target.Endianness == TargetEndianness.Little)
            {
                for (var i = 0; i < size && i < bytes.Length; i++)
                    result[i] = bytes[i];
                return result;
            }

            var ordered = (byte[])bytes.Clone();
            Array.Reverse(ordered);
            for (var i = 0; i < size; i++)
            {
                var source = ordered.Length - size + i;
                result[i] = source >= 0 && source < ordered.Length ? ordered[source] : (byte)0;
            }
            return result;
        }

        private void EmitAggregateCopyToRegisterStorage(LirVirtualRegister destination, LirOperand source, LirInstruction instruction)
        {
            var destinationAddress = MaterializeVirtualRegisterStorageAddress(destination, GpScratch0);
            var size = SizeOf(destination.Type);
            if (source.Kind is LirOperandKind.Undefined or LirOperandKind.Void or LirOperandKind.None)
            {
                ZeroMemory(destinationAddress, size, BlockAlignment(destination.Type));
                return;
            }
            MaterializeOperandStorageAddress(source, GpScratch1, instruction);
            CopyMemory(destinationAddress, GpScratch1, size, BlockAlignment(destination.Type));
        }

        private void MaterializeIncomingHiddenReturnBufferAddress(MachineRegister destination)
        {
            if (_allocation.Frame.HasHiddenReturnBuffer)
            {
                LoadFromMemory(destination, FrameBase, _allocation.Frame.HiddenReturnBufferOffset, _owner._target.PointerSize, signed: false);
                return;
            }

            var cursor = new AbiCursor();
            var location = CAbi.AssignHiddenReturnBufferLocation(_owner._target, ref cursor, _allocationOptions.StackArgumentSlotSize);
            if (location.Kind == AbiLocationKind.Register)
            {
                MoveRegister(destination, location.Register);
                return;
            }

            if (location.Kind == AbiLocationKind.Stack)
            {
                LoadFromMemory(
                    destination,
                    FrameBase,
                    IncomingStackOffset(location.StackByteOffset(_allocationOptions.StackArgumentSlotSize)),
                    _owner._target.PointerSize,
                    signed: false);
                return;
            }

            throw new InvalidOperationException("Invalid hidden return buffer ABI location.");
        }

        private void MaterializeAddress(LirAddress address, MachineRegister destination)
        {
            var index = destination == GpScratch1 ? GpScratch2 : GpScratch1;
            var built = BuildAddress(address, destination, index);
            if (built.Offset == 0 && built.BaseRegister == destination)
                return;
            AddImmediate(destination, built.BaseRegister, built.Offset, index);
        }

        private AddressParts BuildAddress(LirAddress address, MachineRegister scratchBase, MachineRegister scratchIndex, bool pcrelAccess = false)
        {
            switch (address.Kind)
            {
                case LirAddressKind.StackSlot:
                    if (address.StackSlot is null)
                        throw new InvalidOperationException("Stack slot address has no stack slot.");
                    if (!_allocation.Frame.StackSlotOffsets.TryGetValue(address.StackSlot, out var slotOffset))
                        throw new InvalidOperationException($"Missing stack slot offset for {address.StackSlot.Name}.");
                    return new AddressParts(FrameBase, slotOffset);
                case LirAddressKind.Symbol:
                    if (address.Symbol is null)
                        throw new InvalidOperationException("Symbol address has no symbol.");
                    // Only a definition here folds: the linker rewrites the addi of an imported object's pair into a table load
                    if (pcrelAccess && _owner.TryGetDefinedDataLabel(address.Symbol, out var definedLabel))
                        return new AddressParts(scratchBase, 0, definedLabel);
                    MaterializeSymbolAddress(_owner.GetSymbolLabel(address.Symbol), scratchBase);
                    return new AddressParts(scratchBase, 0);
                case LirAddressKind.Indirect:
                    if (address.BaseOperand is null)
                        throw new InvalidOperationException("Indirect address has no base operand.");
                    return new AddressParts(LoadOperand(address.BaseOperand, scratchBase), address.Displacement);
                case LirAddressKind.Element:
                    if (address.BaseAddress is null)
                        throw new InvalidOperationException("Element address has no base address.");
                    var baseAddress = BuildAddress(address.BaseAddress, scratchBase, scratchIndex, pcrelAccess);
                    var elementScale = Math.Max(1, address.Scale);
                    if (address.Index is null)
                        return new AddressParts(baseAddress.BaseRegister, checked(baseAddress.Offset + address.Displacement), baseAddress.PcrelSymbol);
                    if (IsIntegerImmediate(address.Index) &&
                        TryGetConstantElementOffset(
                            address.Index,
                            elementScale,
                            checked(baseAddress.Offset + address.Displacement),
                            out var constantOffset))
                    {
                        return new AddressParts(baseAddress.BaseRegister, constantOffset, baseAddress.PcrelSymbol);
                    }

                    var elementBase = baseAddress.BaseRegister;
                    if (baseAddress.PcrelSymbol is not null)
                    {
                        MaterializeSymbolAddress(baseAddress.PcrelSymbol, scratchBase, baseAddress.Offset);
                        elementBase = scratchBase;
                    }
                    else if (baseAddress.Offset != 0)
                    {
                        AddImmediate(scratchBase, elementBase, baseAddress.Offset, scratchIndex);
                        elementBase = scratchBase;
                    }

                    // The add reads both sources, so neither the base nor the index needs a copy
                    EmitAddScaledIndex(scratchBase, elementBase, address.Index, address.Scale, scratchIndex, scratchIndex == GpScratch3 ? GpScratch2 : GpScratch3);
                    return new AddressParts(scratchBase, address.Displacement);
                case LirAddressKind.Field:
                    if (address.BaseAddress is null)
                        throw new InvalidOperationException("Field address has no base address.");
                    var fieldBase = BuildAddress(address.BaseAddress, scratchBase, scratchIndex, pcrelAccess);
                    return new AddressParts(fieldBase.BaseRegister, checked(fieldBase.Offset + address.Displacement), fieldBase.PcrelSymbol);
                default:
                    throw new NotSupportedException($"Unsupported LIR address kind {address.Kind}.");
            }
        }

        // A constant index is displacement, not arithmetic; an offset past the load field is widened at emission
        private static bool TryGetConstantElementOffset(LirOperand index, int scale, int baseOffset, out int offset)
        {
            offset = 0;
            var scaled = ImmediateToInt64(index) * scale + baseOffset;
            if (scaled < int.MinValue || scaled > int.MaxValue)
                return false;
            offset = (int)scaled;
            return true;
        }

        private MachineRegister LoadPointerIndex(LirOperand index, MachineRegister scratch)
            => ExtendOperandToWidth(LoadOperand(index, scratch), index.Type, _owner._target.PointerSize * 8, scratch);

        private void EmitAddScaledIndex(MachineRegister destination, MachineRegister baseRegister, LirOperand indexOperand, int scale,
            MachineRegister indexScratch, MachineRegister scratch)
        {
            var index = LoadOperand(indexOperand, indexScratch);
            var widening = WideningRepresentation(indexOperand.Type, _owner._target.PointerSize * 8);
            var widened = !widening.IsKnown || IntegerRepresentationSatisfies(KnownIntegerRepresentation(index, indexOperand.Type), widening);
            var zeroExtendWord = !widened && widening.Kind == IntegerRepresentationKind.ZeroExtended && widening.Bits == 32;
            if (_owner._machineTarget.HasB && (widened || zeroExtendWord) && (scale is 2 or 4 or 8 || scale <= 1 && zeroExtendWord))
            {
                var opcode = scale switch
                {
                    2 => zeroExtendWord ? RVInstrKind.Sh1AddUw : RVInstrKind.Sh1Add,
                    4 => zeroExtendWord ? RVInstrKind.Sh2AddUw : RVInstrKind.Sh2Add,
                    8 => zeroExtendWord ? RVInstrKind.Sh3AddUw : RVInstrKind.Sh3Add,
                    _ => RVInstrKind.AddUw,
                };
                Emit(RVInstruction.R(opcode, ToRegister(destination), ToRegister(index), ToRegister(baseRegister)));
                return;
            }

            index = ExtendOperandToWidth(index, indexOperand.Type, _owner._target.PointerSize * 8, indexScratch);
            var scaled = ScaleIndex(indexScratch, index, scale, scratch);
            Emit(RVInstruction.R(RVInstrKind.Add, ToRegister(destination), ToRegister(baseRegister), ToRegister(scaled)));
        }

        // Reports where the scaled index landed, which is the index itself when nothing had to scale
        private MachineRegister ScaleIndex(MachineRegister destination, MachineRegister index, int scale, MachineRegister scratch)
        {
            if (scale <= 1)
                return index;
            if (IsPowerOfTwo(scale))
            {
                EmitShiftImmediate(RVInstrKind.Slli, destination, index, Log2(scale));
                return destination;
            }
            if (TryPlanMultiply(scale, _owner._machineTarget.HasB, out MultiplyPlan plan))
            {
                EmitMultiply(destination, index, plan, wordOp: false, scratch);
                return destination;
            }
            if (!_owner._machineTarget.HasM)
                throw new NotSupportedException("Non power-of-two pointer scale requires M extension.");
            LoadImmediate(scratch, scale);
            Emit(RVInstruction.R(RVInstrKind.Mul, ToRegister(destination), ToRegister(index), ToRegister(scratch)));
            return destination;
        }

        private void DivideRegisterByScale(MachineRegister register, int scale, MachineRegister scratch)
        {
            if (scale <= 1)
                return;
            if (IsPowerOfTwo(scale))
            {
                EmitShiftImmediate(RVInstrKind.Srai, register, register, Log2(scale));
                return;
            }
            if (!_owner._machineTarget.HasM)
                throw new NotSupportedException("Non power-of-two pointer difference scale requires M extension.");
            LoadImmediate(scratch, scale);
            Emit(RVInstruction.R(RVInstrKind.Div, ToRegister(register), ToRegister(register), ToRegister(scratch)));
        }

        private void CopyMemory(MachineRegister destination, MachineRegister source, int size, int alignment)
        {
            if (size <= 0 || destination == source)
                return;

            // Eight accesses inline cost about what the loop costs to set up and run
            const int inlineThreshold = 64;
            const int inlineAccesses = 8;
            var accessSize = BlockAccessSize(alignment);
            if (size <= inlineThreshold && size / accessSize <= inlineAccesses && (accessSize > 1 || size <= 4))
            {
                EmitInlineMemoryCopy(destination, source, size, accessSize);
                return;
            }

            if (accessSize > 1)
            {
                PrepareBlockCopyPointers(destination, source);
                var bulkSize = size - size % accessSize;
                if (bulkSize != 0)
                {
                    var unroll = bulkSize / accessSize % 2 == 0 ? 2 : 1;
                    AddImmediate(GpScratch6, GpScratch5, bulkSize);
                    var loop = _owner.CreateLocalLabel(_functionLabel + "_memcpy_known_loop");
                    _owner._text.DefineLabel(loop);
                    LoadFromMemory(GpScratch2, GpScratch5, 0, accessSize, signed: false);
                    if (unroll == 2)
                        LoadFromMemory(GpScratch3, GpScratch5, accessSize, accessSize, signed: false);
                    StoreToMemory(GpScratch2, GpScratch4, 0, accessSize);
                    if (unroll == 2)
                        StoreToMemory(GpScratch3, GpScratch4, accessSize, accessSize);
                    AddImmediate(GpScratch5, GpScratch5, accessSize * unroll);
                    AddImmediate(GpScratch4, GpScratch4, accessSize * unroll);
                    EmitBranch(RVInstrKind.Bne, GpScratch5, GpScratch6, loop);
                }

                var tailSize = size - bulkSize;
                if (tailSize != 0)
                    EmitInlineMemoryCopy(GpScratch4, GpScratch5, tailSize, accessSize);
                return;
            }

            PrepareBlockCopyPointers(destination, source);
            LoadImmediate(GpScratch6, size);
            LoadImmediate(GpScratch0, _owner._target.RegisterSize);

            var byteLoop = _owner.CreateLocalLabel(_functionLabel + "_memcpy_byte_loop");
            var alignLoop = _owner.CreateLocalLabel(_functionLabel + "_memcpy_align_loop");
            var wordLoop = _owner.CreateLocalLabel(_functionLabel + "_memcpy_word_loop");
            var done = _owner.CreateLocalLabel(_functionLabel + "_memcpy_done");
            var wordSize = _owner._target.RegisterSize;
            var alignmentMask = wordSize - 1;

            Emit(RVInstruction.R(RVInstrKind.Xor, ToRegister(GpScratch3), ToRegister(GpScratch4), ToRegister(GpScratch5)));
            EmitImm(RVInstrKind.Andi, GpScratch3, GpScratch3, alignmentMask);
            EmitBranch(RVInstrKind.Bne, GpScratch3, MachineRegister.X0, byteLoop);

            _owner._text.DefineLabel(alignLoop);
            EmitImm(RVInstrKind.Andi, GpScratch3, GpScratch4, alignmentMask);
            EmitBranch(RVInstrKind.Beq, GpScratch3, MachineRegister.X0, wordLoop);
            LoadFromMemory(GpScratch2, GpScratch5, 0, 1, signed: false);
            StoreToMemory(GpScratch2, GpScratch4, 0, 1);
            AddImmediate(GpScratch5, GpScratch5, 1);
            AddImmediate(GpScratch4, GpScratch4, 1);
            AddImmediate(GpScratch6, GpScratch6, -1);
            EmitBranch(RVInstrKind.Bne, GpScratch6, MachineRegister.X0, alignLoop);
            EmitJump(done);

            _owner._text.DefineLabel(wordLoop);
            EmitBranch(RVInstrKind.Bltu, GpScratch6, GpScratch0, byteLoop);
            LoadFromMemory(GpScratch2, GpScratch5, 0, wordSize, signed: false);
            StoreToMemory(GpScratch2, GpScratch4, 0, wordSize);
            AddImmediate(GpScratch5, GpScratch5, wordSize);
            AddImmediate(GpScratch4, GpScratch4, wordSize);
            AddImmediate(GpScratch6, GpScratch6, -wordSize);
            EmitJump(wordLoop);

            _owner._text.DefineLabel(byteLoop);
            EmitBranch(RVInstrKind.Beq, GpScratch6, MachineRegister.X0, done);
            LoadFromMemory(GpScratch2, GpScratch5, 0, 1, signed: false);
            StoreToMemory(GpScratch2, GpScratch4, 0, 1);
            AddImmediate(GpScratch5, GpScratch5, 1);
            AddImmediate(GpScratch4, GpScratch4, 1);
            AddImmediate(GpScratch6, GpScratch6, -1);
            EmitBranch(RVInstrKind.Bne, GpScratch6, MachineRegister.X0, byteLoop);

            _owner._text.DefineLabel(done);
        }

        private void PrepareBlockCopyPointers(MachineRegister destination, MachineRegister source)
        {
            if (destination == GpScratch5 && source == GpScratch4)
            {
                MoveRegister(GpScratch6, GpScratch4);
                MoveRegister(GpScratch4, GpScratch5);
                MoveRegister(GpScratch5, GpScratch6);
                return;
            }

            if (source == GpScratch4)
            {
                MoveRegister(GpScratch5, source);
                MoveRegister(GpScratch4, destination);
                return;
            }

            MoveRegister(GpScratch4, destination);
            MoveRegister(GpScratch5, source);
        }

        private void EmitInlineMemoryCopy(MachineRegister destination, MachineRegister source, int size, int maxAccessSize)
        {
            var offset = 0;
            for (var accessSize = maxAccessSize; accessSize >= 1; accessSize >>= 1)
            {
                while (size - offset >= accessSize)
                {
                    LoadFromMemory(GpScratch2, source, offset, accessSize, signed: false);
                    StoreToMemory(GpScratch2, destination, offset, accessSize);
                    offset += accessSize;
                }
            }
        }

        private void ZeroMemory(MachineRegister destination, int size, int alignment)
        {
            if (size <= 0)
                return;

            const int inlineAccesses = 8;
            var accessSize = BlockAccessSize(alignment);
            if (size / accessSize <= inlineAccesses && (accessSize > 1 || size <= 4))
            {
                EmitInlineZeroMemory(destination, size, accessSize);
                return;
            }

            if (accessSize > 1)
            {
                var pointer = destination == GpScratch4 ? GpScratch5 : GpScratch4;
                MoveRegister(pointer, destination);
                var bulkSize = size - size % accessSize;
                if (bulkSize != 0)
                {
                    LoadImmediate(GpScratch6, bulkSize);
                    var loop = _owner.CreateLocalLabel(_functionLabel + "_memzero_known_loop");
                    _owner._text.DefineLabel(loop);
                    StoreToMemory(MachineRegister.X0, pointer, 0, accessSize);
                    AddImmediate(pointer, pointer, accessSize);
                    AddImmediate(GpScratch6, GpScratch6, -accessSize);
                    EmitBranch(RVInstrKind.Bne, GpScratch6, MachineRegister.X0, loop);
                }

                var tailSize = size - bulkSize;
                if (tailSize != 0)
                    EmitInlineZeroMemory(pointer, tailSize, accessSize);
                return;
            }

            var dynamicPointer = destination == GpScratch4 ? GpScratch5 : GpScratch4;
            MoveRegister(dynamicPointer, destination);
            LoadImmediate(GpScratch6, size);
            LoadImmediate(GpScratch0, _owner._target.RegisterSize);

            var alignLoop = _owner.CreateLocalLabel(_functionLabel + "_memzero_align_loop");
            var wordLoop = _owner.CreateLocalLabel(_functionLabel + "_memzero_word_loop");
            var byteLoop = _owner.CreateLocalLabel(_functionLabel + "_memzero_byte_loop");
            var done = _owner.CreateLocalLabel(_functionLabel + "_memzero_done");
            var wordSize = _owner._target.RegisterSize;
            var alignmentMask = wordSize - 1;

            _owner._text.DefineLabel(alignLoop);
            EmitImm(RVInstrKind.Andi, GpScratch3, dynamicPointer, alignmentMask);
            EmitBranch(RVInstrKind.Beq, GpScratch3, MachineRegister.X0, wordLoop);
            StoreToMemory(MachineRegister.X0, dynamicPointer, 0, 1);
            AddImmediate(dynamicPointer, dynamicPointer, 1);
            AddImmediate(GpScratch6, GpScratch6, -1);
            EmitBranch(RVInstrKind.Bne, GpScratch6, MachineRegister.X0, alignLoop);
            EmitJump(done);

            _owner._text.DefineLabel(wordLoop);
            EmitBranch(RVInstrKind.Bltu, GpScratch6, GpScratch0, byteLoop);
            StoreToMemory(MachineRegister.X0, dynamicPointer, 0, wordSize);
            AddImmediate(dynamicPointer, dynamicPointer, wordSize);
            AddImmediate(GpScratch6, GpScratch6, -wordSize);
            EmitJump(wordLoop);

            _owner._text.DefineLabel(byteLoop);
            EmitBranch(RVInstrKind.Beq, GpScratch6, MachineRegister.X0, done);
            StoreToMemory(MachineRegister.X0, dynamicPointer, 0, 1);
            AddImmediate(dynamicPointer, dynamicPointer, 1);
            AddImmediate(GpScratch6, GpScratch6, -1);
            EmitBranch(RVInstrKind.Bne, GpScratch6, MachineRegister.X0, byteLoop);

            _owner._text.DefineLabel(done);
        }

        private void EmitInlineZeroMemory(MachineRegister destination, int size, int maxAccessSize)
        {
            var offset = 0;
            for (var accessSize = maxAccessSize; accessSize >= 1; accessSize >>= 1)
            {
                while (size - offset >= accessSize)
                {
                    StoreToMemory(MachineRegister.X0, destination, offset, accessSize);
                    offset += accessSize;
                }
            }
        }

        private int BlockAccessSize(int alignment)
        {
            var accessSize = _owner._target.RegisterSize;
            if (_owner._target.SupportsMisalignedAccess)
                return accessSize;
            alignment = Math.Max(1, alignment);
            while (accessSize > 1 && alignment % accessSize != 0)
                accessSize >>= 1;
            return accessSize;
        }

        /// <summary>Moves one ABI segment in pieces no wider than the aggregate's own alignment allows</summary>
        private void LoadRawBitsFromMemory(MachineRegister destination, MachineRegister baseRegister, int offset, int size, int alignment)
        {
            var width = RawStorageSize(size);
            var step = Math.Min(width, BlockAccessSize(alignment));
            if (step >= width)
            {
                LoadFromMemory(destination, baseRegister, offset, width, signed: false);
                return;
            }

            var piece = destination == GpScratch2 ? GpScratch3 : GpScratch2;
            LoadFromMemory(destination, baseRegister, offset, step, signed: false);
            for (var done = step; done < width; done += step)
            {
                LoadFromMemory(piece, baseRegister, offset + done, step, signed: false);
                EmitShiftImmediate(RVInstrKind.Slli, piece, piece, done * 8);
                Emit(RVInstruction.R(RVInstrKind.Or, ToRegister(destination), ToRegister(destination), ToRegister(piece)));
            }
        }

        private void StoreRawBitsToAddress(MachineRegister source, MachineRegister baseRegister, int offset, int size, int alignment)
        {
            var width = RawStorageSize(size);
            var step = Math.Min(width, BlockAccessSize(alignment));
            if (step >= width)
            {
                StoreToMemory(source, baseRegister, offset, width);
                return;
            }

            var piece = source == GpScratch2 ? GpScratch3 : GpScratch2;
            StoreToMemory(source, baseRegister, offset, step);
            for (var done = step; done < width; done += step)
            {
                EmitShiftImmediate(RVInstrKind.Srli, piece, source, done * 8);
                StoreToMemory(piece, baseRegister, offset + done, step);
            }
        }

        private static int RawStorageSize(int size)
        {
            if (size <= 1)
                return 1;
            if (size <= 2)
                return 2;
            if (size <= 4)
                return 4;
            return 8;
        }


        private void StoreRegister(MachineRegister source, MachineRegister baseRegister, int offset, int size)
            => StoreToMemory(source, baseRegister, offset, size);

        private void LoadFromMemory(MachineRegister destination, MachineRegister baseRegister, int offset, int size, bool signed)
        {
            if (IsVectorRegister(destination))
            {
                LoadVectorFromMemory(destination, baseRegister, offset, size);
                return;
            }
            var opcode = IsFloatRegister(destination) ? FloatingLoadOpcode(size) : LoadOpcode(size, signed);
            EmitMemory(opcode, destination, baseRegister, offset, isStore: false);
        }

        private void StoreToMemory(MachineRegister source, MachineRegister baseRegister, int offset, int size)
        {
            if (IsVectorRegister(source))
            {
                StoreVectorToMemory(source, baseRegister, offset, size);
                return;
            }
            var opcode = IsFloatRegister(source) ? FloatingStoreOpcode(size) : StoreOpcode(size);
            EmitMemory(opcode, source, baseRegister, offset, isStore: true);
        }

        // vlenb is VLEN/8, whole-register accesses neither read nor change vl or vtype
        private void ScaleVectorBytes(MachineRegister destination, int count, MachineRegister scratch)
        {
            Emit(RVInstruction.I(RVInstrKind.Csrrs, ToRegister(destination), RVRegister.X0, (int)RVCsr.VLenB));
            ScaleIndex(destination, destination, count, scratch);
        }

        private MachineRegister ScalableSlotAddress(int offset)
        {
            int index = StackFrameMap.ScalableIndex(offset);
            if (index < 0 || index >= _allocation.Frame.ScalableSlotCount)
                throw new InvalidOperationException("Invalid scalable frame slot");
            ScaleVectorBytes(GpScratch3, index + 1, GpScratch4);
            Emit(RVInstruction.R(RVInstrKind.Sub, ToRegister(GpScratch3), ToRegister(FramePointer), ToRegister(GpScratch3)));

            return GpScratch3;
        }

        private void LoadRegisterFromFrame(MachineRegister destination, int offset, QualifiedType type)
        {
            if (type.Type is VectorType vector && vector.IsScalable)
                Emit(RVInstruction.Vl(RVInstrKind.Vl1re8V, ToVectorRegister(destination), ToRegister(ScalableSlotAddress(offset))));
            else
                LoadFromMemory(destination, FrameBase, offset, Math.Min(SizeOfRegisterType(type), SizeOf(type)), IsCanonicallySignExtended(type));
        }

        private void StoreRegisterToFrame(MachineRegister source, int offset, QualifiedType type)
        {
            if (type.Type is VectorType vector && vector.IsScalable)
                Emit(RVInstruction.Vs(RVInstrKind.Vs1rV, ToVectorRegister(source), ToRegister(ScalableSlotAddress(offset))));
            else
                StoreToMemory(source, FrameBase, offset, Math.Min(SizeOfRegisterType(type), SizeOf(type)));
        }

        private void LoadVectorFromMemory(MachineRegister destination, MachineRegister baseRegister, int offset, int size)
        {
            var shape = ByteVectorShape(VectorSpillGroup(size), destination, destination);
            var address = VectorMemoryAddress(baseRegister, offset);
            EmitVectorMaxConfiguration(shape);
            Emit(RVInstruction.Vl(RVInstrKind.Vle8V, ToVectorRegister(destination), ToRegister(address)));
        }

        private void StoreVectorToMemory(MachineRegister source, MachineRegister baseRegister, int offset, int size)
        {
            var shape = ByteVectorShape(VectorSpillGroup(size), source, source);
            var address = VectorMemoryAddress(baseRegister, offset);
            EmitVectorMaxConfiguration(shape);
            Emit(RVInstruction.Vs(RVInstrKind.Vse8V, ToVectorRegister(source), ToRegister(address)));
        }

        private int VectorSpillGroup(int size)
        {
            var unit = TargetRegisterInfo.VectorRegisterSize(_owner._target);
            if (unit <= 0 || size <= 0 || size % unit != 0)
                throw new NotSupportedException("Vector spills require whole vector registers.");
            return size / unit;
        }

        private MachineRegister VectorMemoryAddress(MachineRegister baseRegister, int offset)
        {
            if (offset == 0)
                return baseRegister;
            AddImmediate(GpScratch3, baseRegister, offset);
            return GpScratch3;
        }

        private void EmitMemory(RVInstrKind opcode, MachineRegister valueRegister, MachineRegister baseRegister, int offset, bool isStore)
        {
            if (FitsSignedImmediate(offset, 12))
            {
                if (isStore)
                    Emit(RVInstruction.S(opcode, ToAnyRegister(valueRegister), ToRegister(baseRegister), offset));
                else
                    Emit(RVInstruction.I(opcode, ToAnyRegister(valueRegister), ToRegister(baseRegister), offset));
                return;
            }

            AddImmediate(GpScratch3, baseRegister, offset);
            if (isStore)
                Emit(RVInstruction.S(opcode, ToAnyRegister(valueRegister), ToRegister(GpScratch3), 0));
            else
                Emit(RVInstruction.I(opcode, ToAnyRegister(valueRegister), ToRegister(GpScratch3), 0));
        }

        private RVInstrKind LoadOpcode(int size, bool signed)
        {
            return size switch
            {
                1 => signed ? RVInstrKind.Lb : RVInstrKind.Lbu,
                2 => signed ? RVInstrKind.Lh : RVInstrKind.Lhu,
                4 => !signed && _owner._target.Is64Bit ? RVInstrKind.Lwu : RVInstrKind.Lw,
                8 when _owner._target.Is64Bit => RVInstrKind.Ld,
                _ => throw new NotSupportedException($"Unsupported store size {size}."),
            };
        }

        private RVInstrKind StoreOpcode(int size)
        {
            return size switch
            {
                1 => RVInstrKind.Sb,
                2 => RVInstrKind.Sh,
                4 => RVInstrKind.Sw,
                8 when _owner._target.Is64Bit => RVInstrKind.Sd,
                _ => throw new NotSupportedException($"Unsupported store size {size}."),
            };
        }

        private RVInstrKind FloatingLoadOpcode(int size)
        {
            return size switch
            {
                4 when _owner._machineTarget.HasF => RVInstrKind.Flw,
                8 when _owner._machineTarget.HasD => RVInstrKind.Fld,
                _ => throw new NotSupportedException($"Unsupported floating-pointstore size {size}."),
            };
        }

        private RVInstrKind FloatingStoreOpcode(int size)
        {
            return size switch
            {
                4 when _owner._machineTarget.HasF => RVInstrKind.Fsw,
                8 when _owner._machineTarget.HasD => RVInstrKind.Fsd,
                _ => throw new NotSupportedException($"Unsupported floating-pointstore size {size}."),
            };
        }

        private void LoadFloatingImmediateBits(MachineRegister destination, object? value, QualifiedType type)
        {
            if (IsFloat32(type))
            {
                var raw = BitConverter.GetBytes(Convert.ToSingle(value, CultureInfo.InvariantCulture));
                LoadImmediate(destination, BitConverter.ToInt32(raw, 0));
                return;
            }

            if (IsFloat64(type) && _owner._target.Is64Bit)
            {
                var raw = BitConverter.GetBytes(Convert.ToDouble(value, CultureInfo.InvariantCulture));
                LoadImmediate(destination, BitConverter.ToInt64(raw, 0));
                return;
            }

            throw new NotSupportedException("Floating-point immediate requires a runtime helper.");
        }

        private void LoadFloatingImmediate(MachineRegister destination, object? value, QualifiedType type)
        {
            RequireFloatingHardware(type, null);
            var size = IsFloat32(type) ? 4 : IsFloat64(type) ? 8 : throw new NotSupportedException("Unsupported floating-point immediate type.");
            var number = Convert.ToDouble(value, CultureInfo.InvariantCulture);
            if (BitConverter.DoubleToInt64Bits(number) == 0 && (size == 4 || _owner._target.Is64Bit))
            {
                EmitFloatingMoveFromInteger(size == 4 ? RVInstrKind.FmvWX : RVInstrKind.FmvDX, destination, MachineRegister.X0);
                return;
            }

            ulong bits = size == 4 ? BitConverter.SingleToUInt32Bits((float)number) : BitConverter.DoubleToUInt64Bits(number);
            if (IsFloatRegister(destination) && _owner._machineTarget.Has(RVIsaFlags.Zfa) && RVFloatConstants.TryFind(bits, size == 8, out int index))
            {
                Emit(new RVInstruction(size == 4 ? RVInstrKind.FliS : RVInstrKind.FliD, ToAnyRegister(destination), RVRegister.Invalid, RVRegister.Invalid, index));
                return;
            }

            if (Math.Round(number) == number && Math.Abs(number) < 2048 && BitConverter.DoubleToInt64Bits(number) != long.MinValue)
            {
                var integer = MachineRegister.X0;
                if (number != 0)
                {
                    integer = GpScratch3;
                    LoadImmediate(integer, (long)number);
                }
                EmitFloatingConvertFromInteger(size == 4 ? RVInstrKind.FcvtSW : RVInstrKind.FcvtDW, destination, integer);
                return;
            }

            byte[] raw = size == 4
                ? BitConverter.GetBytes(Convert.ToSingle(value, CultureInfo.InvariantCulture))
                : BitConverter.GetBytes(Convert.ToDouble(value, CultureInfo.InvariantCulture));
            var key = (size, size == 4 ? BitConverter.ToUInt32(raw, 0) : BitConverter.ToUInt64(raw, 0));
            if (!_owner._floatingLiteralLabels.TryGetValue(key, out string? label))
            {
                label = _owner.CreateLocalLabel(size == 4 ? "f32" : "f64");
                var offset = _owner._rodata.Align(size);
                _owner._rodata.DefineSymbol(label, offset, size, RVObjectSymbolBinding.Local, _owner._symbols);
                _owner._rodata.EmitBytes(raw, size);
                _owner._floatingLiteralLabels.Add(key, label);
            }
            EmitPcrelAccess(IsFloatRegister(destination) ? FloatingLoadOpcode(size) : LoadOpcode(size, signed: false),
                destination, new AddressParts(GpScratch3, 0, label), isStore: false);
        }

        private void EmitFloatingR(RVInstrKind opcode, MachineRegister destination, MachineRegister left, MachineRegister right)
            => Emit(RVInstruction.R(opcode, ToFloatRegister(destination), ToFloatRegister(left), ToFloatRegister(right)));

        private void EmitFloatingCompare(RVInstrKind opcode, MachineRegister destination, MachineRegister left, MachineRegister right)
            => Emit(RVInstruction.R(opcode, ToRegister(destination), ToFloatRegister(left), ToFloatRegister(right)));

        private void EmitFloatingConvertFromInteger(RVInstrKind opcode, MachineRegister destination, MachineRegister source)
            => Emit(RVInstruction.R(opcode, ToFloatRegister(destination), ToRegister(source), RVRegister.X0));

        // C truncates toward zero, so the conversion has to name that rounding mode rather than inherit one
        private void EmitFloatingConvertToInteger(RVInstrKind opcode, MachineRegister destination, MachineRegister source)
            => Emit(new RVInstruction(opcode, ToRegister(destination), ToFloatRegister(source), RVRegister.X0, RoundTowardZero));

        private void EmitFloatingConvert(RVInstrKind opcode, MachineRegister destination, MachineRegister source)
            => Emit(RVInstruction.R(opcode, ToFloatRegister(destination), ToFloatRegister(source), RVRegister.X0));

        // A view conversion between a floating and an integer type of one size keeps the bits
        private bool TryEmitBitcast(LirInstruction instruction)
        {
            if (!IsBitcast(instruction))
                return false;

            var result = instruction.Result!;
            var operand = instruction.Operands[0];
            var size = SizeOf(result.Type);
            var floating = IsFloatType(result.Type) ? result.Type : operand.Type;
            if (!UsesHardwareFloating(floating))
            {
                if (RequiresStackBackedScalar(result.Type))
                {
                    EmitStackBackedScalarCopy(result, operand, instruction);
                    return true;
                }

                var bits = GetWritableRegister(result, GpScratch0);
                MoveRegister(bits, LoadOperand(operand, GpScratch1));
                StoreWritableRegisterIfSpilled(result, bits);
                return true;
            }

            if (IsFloatType(operand.Type))
            {
                var source = LoadOperand(operand, FpScratch0);
                var destination = GetWritableRegister(result, GpScratch0);
                EmitFloatingMoveToInteger(size == 8 ? RVInstrKind.FmvXD : RVInstrKind.FmvXW, destination, source);
                StoreWritableRegisterIfSpilled(result, destination);
            }
            else
            {
                var source = LoadOperand(operand, GpScratch0);
                var destination = GetWritableRegister(result, FpScratch0);
                EmitFloatingMoveFromInteger(size == 8 ? RVInstrKind.FmvDX : RVInstrKind.FmvWX, destination, source);
                StoreWritableRegisterIfSpilled(result, destination);
            }
            return true;
        }

        private bool IsBitcast(LirInstruction instruction)
        {
            if (instruction.Kind != LirInstructionKind.Cast || instruction.Result is null || instruction.Operands.Length == 0)
                return false;
            var result = instruction.Result.Type;
            var operand = instruction.Operands[0].Type;
            var size = SizeOf(result);
            return IsFloatType(result) != IsFloatType(operand) && size == SizeOf(operand) && size is 4 or 8 &&
                (size <= _owner._target.RegisterSize || RequiresStackBackedScalar(result) && RequiresStackBackedScalar(operand));
        }

        private void EmitFloatingMoveToInteger(RVInstrKind opcode, MachineRegister destination, MachineRegister source)
            => Emit(RVInstruction.R(opcode, ToRegister(destination), ToFloatRegister(source), RVRegister.X0));

        private void EmitFloatingMoveFromInteger(RVInstrKind opcode, MachineRegister destination, MachineRegister source)
            => Emit(RVInstruction.R(opcode, ToFloatRegister(destination), ToRegister(source), RVRegister.X0));

        private void RequireFloatingHardware(QualifiedType type, LirInstruction? instruction)
        {
            if (IsFloat32(type) && _owner._machineTarget.HasF)
                return;
            if (IsFloat64(type) && _owner._machineTarget.HasD)
                return;
            var message = "Floating-point operation requires a hardware floating-point extension or a runtime helper.";
            if (instruction is null)
                throw new NotSupportedException(message);
            throw HelperRequired(instruction, SelectFloatingHelper(string.Empty, type), message);
        }

        private void LoadImmediate(MachineRegister destination, long value)
        {
            var representation = RepresentationForConstant(value);
            if (!_owner._target.Is64Bit && value > int.MaxValue && value <= uint.MaxValue)
                value = unchecked((int)value);
            if (value == 0)
            {
                MoveRegister(destination, MachineRegister.X0);
                SetIntegerRepresentation(destination, representation);
                return;
            }

            if (FitsSignedImmediate(value, 12))
            {
                EmitImm(RVInstrKind.Addi, destination, MachineRegister.X0, (int)value);
                SetIntegerRepresentation(destination, representation);
                return;
            }

            if (value >= int.MinValue && value <= int.MaxValue)
            {
                var hi = (int)((value + 0x800L) >> 12);
                var lo = (int)(value - ((long)hi << 12));
                Emit(RVInstruction.U(RVInstrKind.Lui, ToRegister(destination), hi));
                // lui sign extends what it loads, so the addition has to close over 32 bits and extend again
                if (lo != 0)
                    EmitImm(_owner._target.Is64Bit ? RVInstrKind.Addiw : RVInstrKind.Addi, destination, destination, lo);
                SetIntegerRepresentation(destination, representation);
                return;
            }

            if (!_owner._target.Is64Bit)
                throw new OverflowException("Immediate does not fit RV32 register.");

            if (_owner._machineTarget.HasB && BitOperations.IsPow2(unchecked((ulong)value)))
            {
                EmitShiftImmediate(RVInstrKind.Bseti, destination, MachineRegister.X0, BitOperations.TrailingZeroCount(unchecked((ulong)value)));
                SetIntegerRepresentation(destination, representation);
                return;
            }

            // A short shift-and-add chain beats the pool, which costs the same instructions plus a load
            var plan = new List<WideImmediateStep>();
            if (TryPlanWideImmediate(value, plan, WideImmediateInstructionBudget))
            {
                foreach (var step in plan)
                {
                    switch (step.Kind)
                    {
                        case RVInstrKind.Lui:
                            Emit(RVInstruction.U(RVInstrKind.Lui, ToRegister(destination), step.Operand));
                            break;
                        case RVInstrKind.Slli:
                            EmitShiftImmediate(RVInstrKind.Slli, destination, destination, step.Operand);
                            break;
                        default:
                            EmitImm(step.Kind, destination, step.FromZero ? MachineRegister.X0 : destination, step.Operand);
                            break;
                    }
                }

                SetIntegerRepresentation(destination, representation);
                return;
            }

            if (!_owner._wideImmediateLabels.TryGetValue(value, out string? label))
            {
                label = _owner.CreateLocalLabel("i64");
                var offset = _owner._rodata.Align(8);
                _owner._rodata.DefineSymbol(label, offset, 8, RVObjectSymbolBinding.Local, _owner._symbols);
                _owner._rodata.EmitInteger(value, 8, _owner._target.Endianness);
                _owner._wideImmediateLabels.Add(value, label);
            }
            EmitPcrelAccess(LoadOpcode(8, signed: false), destination, new AddressParts(destination, 0, label), isStore: false);
            SetIntegerRepresentation(destination, representation);
        }

        private readonly struct WideImmediateStep
        {
            public RVInstrKind Kind { get; }
            public int Operand { get; }
            public bool FromZero { get; }

            public WideImmediateStep(RVInstrKind kind, int operand, bool fromZero = false)
            {
                Kind = kind;
                Operand = operand;
                FromZero = fromZero;
            }
        }

        // Splits a constant into lui/addi/slli steps the way the ISA manual builds one, low bits last
        private static bool TryPlanWideImmediate(long value, List<WideImmediateStep> plan, int budget)
        {
            if (plan.Count >= budget)
                return false;

            if (FitsSignedImmediate(value, 12))
            {
                plan.Add(new WideImmediateStep(RVInstrKind.Addi, (int)value, fromZero: true));
                return true;
            }

            if (value >= int.MinValue && value <= int.MaxValue)
            {
                var upper = (int)((value + 0x800L) >> 12);
                var lower = (int)(value - ((long)upper << 12));
                plan.Add(new WideImmediateStep(RVInstrKind.Lui, upper));
                if (lower != 0)
                    plan.Add(new WideImmediateStep(RVInstrKind.Addiw, lower));
                return plan.Count <= budget;
            }

            var low12 = (value << 52) >> 52;
            var upper12 = value - low12;
            var shift = BitOperations.TrailingZeroCount((ulong)(upper12 >> 12)) + 12;
            if (!TryPlanWideImmediate(upper12 >> shift, plan, budget))
                return false;

            plan.Add(new WideImmediateStep(RVInstrKind.Slli, shift));
            if (low12 != 0)
                plan.Add(new WideImmediateStep(RVInstrKind.Addi, (int)low12));
            return plan.Count <= budget;
        }

        private void MaterializeSymbolAddress(string symbol, MachineRegister destination, int addend = 0)
        {
            var hiOffset = _owner._text.ByteLength;
            var auipc = new RVInstruction(RVInstrKind.Auipc, ToRegister(destination), symbol: symbol, relocationKind: RVRelocationKind.AbsoluteUpper20);
            Emit(auipc);
            _owner._text.AddRelocation(hiOffset, symbol, addend, RVObjectRelocationKind.PcrelHi20);
            var loOffset = _owner._text.ByteLength;
            var addi = new RVInstruction(RVInstrKind.Addi, ToRegister(destination), ToRegister(destination), RVRegister.Invalid, 0, symbol, RVRelocationKind.AbsoluteLow12);
            Emit(addi);
            _owner._text.AddRelocation(loOffset, symbol, addend, RVObjectRelocationKind.PcrelLo12I);
        }

        // The low half resolves against the auipc right before it: every register is bound before the pair is emitted
        private void EmitPcrelAccess(RVInstrKind opcode, MachineRegister value, AddressParts address, bool isStore)
        {
            var symbol = address.PcrelSymbol!;
            var valueRegister = ToAnyRegister(value);
            var baseRegister = ToRegister(address.BaseRegister);
            var hiOffset = _owner._text.ByteLength;
            Emit(new RVInstruction(RVInstrKind.Auipc, baseRegister, symbol: symbol, relocationKind: RVRelocationKind.AbsoluteUpper20));
            _owner._text.AddRelocation(hiOffset, symbol, address.Offset, RVObjectRelocationKind.PcrelHi20);
            var loOffset = _owner._text.ByteLength;
            var access = isStore
                ? RVInstruction.S(opcode, valueRegister, baseRegister, 0)
                : RVInstruction.I(opcode, valueRegister, baseRegister, 0);
            Emit(access.WithSymbol(symbol, RVRelocationKind.AbsoluteLow12));
            _owner._text.AddRelocation(loOffset, symbol, address.Offset, isStore ? RVObjectRelocationKind.PcrelLo12S : RVObjectRelocationKind.PcrelLo12I);
        }

        private void AddImmediate(MachineRegister destination, MachineRegister source, int immediate, MachineRegister temporary = MachineRegister.Invalid)
        {
            if (immediate == 0)
            {
                MoveRegister(destination, source);
                return;
            }

            if (FitsSignedImmediate(immediate, 12))
            {
                EmitImm(RVInstrKind.Addi, destination, source, immediate);
                return;
            }

            if (destination != source)
            {
                LoadImmediate(destination, immediate);
                Emit(RVInstruction.R(RVInstrKind.Add, ToRegister(destination), ToRegister(source), ToRegister(destination)));
                return;
            }

            // The immediate cannot be built in the register that still holds the other addend
            if (temporary != MachineRegister.Invalid && temporary != destination)
            {
                LoadImmediate(temporary, immediate);
                Emit(RVInstruction.R(RVInstrKind.Add, ToRegister(destination), ToRegister(source), ToRegister(temporary)));
                return;
            }

            if (immediate < -4096 || immediate > 4094)
                throw new InvalidOperationException($"Adding {immediate} to a register in place needs a temporary register.");
            var first = immediate < 0 ? -2048 : 2047;
            EmitImm(RVInstrKind.Addi, destination, source, first);
            EmitImm(RVInstrKind.Addi, destination, destination, immediate - first);
        }

        private void AdjustPrologueStack(int size)
        {
            if (size == 0)
                return;
            AdjustStack(-size);
            RecordUnwindStep(UnwindStepKind.Allocate, MachineRegister.Invalid, size);
        }

        private void AdjustStack(int delta)
        {
            if (delta == 0)
                return;
            if (FitsSignedImmediate(delta, 12))
            {
                EmitImm(RVInstrKind.Addi, Sp, Sp, delta);
                return;
            }

            LoadImmediate(GpScratch0, Math.Abs((long)delta));
            Emit(RVInstruction.R(delta < 0 ? RVInstrKind.Sub : RVInstrKind.Add, ToRegister(Sp), ToRegister(Sp), ToRegister(GpScratch0)));
        }

        private MachineRegister PreferredScratch(QualifiedType type, MachineRegister general, MachineRegister floating, MachineRegister vector)
        {
            if (IsRiscVVectorType(type))
                return vector;
            return UsesHardwareFloating(type) ? floating : general;
        }


        private int VectorGroupOf(QualifiedType type)
            => type.Type is RVVectorType vector ? vector.RegisterCount : 1;

        private void MoveVectorRegister(MachineRegister destination, MachineRegister source, int groupRegisters = 1)
        {
            if (destination == source)
                return;

            // A segment tuple is a run of registers rather than a group, so it moves one at a time
            if (groupRegisters is not (1 or 2 or 4 or 8) ||
                (((int)destination | (int)source) - (int)MachineRegister.V0) % groupRegisters != 0)
            {
                var ascending = (int)destination < (int)source;
                for (var i = 0; i < groupRegisters; i++)
                {
                    var offset = ascending ? i : groupRegisters - 1 - i;
                    Emit(RVInstruction.Vv(RVInstrKind.Vmv1rV,
                        ToVectorRegister((MachineRegister)((int)destination + offset)),
                        ToVectorRegister((MachineRegister)((int)source + offset)), RVRegister.V0));
                }
                return;
            }

            RVInstrKind opcode = groupRegisters switch
            {
                1 => RVInstrKind.Vmv1rV,
                2 => RVInstrKind.Vmv2rV,
                4 => RVInstrKind.Vmv4rV,
                8 => RVInstrKind.Vmv8rV,
                _ => throw new InvalidOperationException("Invalid vector register group"),
            };
            Emit(RVInstruction.Vv(opcode, ToVectorRegister(destination), ToVectorRegister(source), RVRegister.V0));
        }

        private void ZeroVectorRegister(MachineRegister destination, int groupRegisters = 1)
        {
            var shape = ByteVectorShape(groupRegisters, destination, destination);
            EmitVectorMaxConfiguration(shape);
            Emit(RVInstruction.Vv(RVInstrKind.VxorVv, ToVectorRegister(destination), ToVectorRegister(destination), ToVectorRegister(destination)));
        }

        /// <summary>Addresses a whole register group as bytes, which every group-wide copy does</summary>
        private static VectorShape ByteVectorShape(int groupRegisters, MachineRegister first, MachineRegister second)
        {
            if (groupRegisters is not (1 or 2 or 4 or 8))
                throw new NotSupportedException("A vector register group must hold one, two, four or eight registers.");
            if ((((int)first | (int)second) - (int)MachineRegister.V0) % groupRegisters != 0)
                throw new NotSupportedException("A vector register group must start on an aligned register.");
            return new VectorShape(8, System.Numerics.BitOperations.Log2((uint)groupRegisters), isFloating: false);
        }

        private void MoveRegister(MachineRegister destination, MachineRegister source, int vectorGroupRegisters = 1)
        {
            if (destination == source)
                return;
            if (IsVectorRegister(destination) || IsVectorRegister(source))
            {
                if (!IsVectorRegister(destination) || !IsVectorRegister(source))
                    throw new NotSupportedException("Cross-class register move requires an explicit conversion or bitcast.");
                MoveVectorRegister(destination, source, vectorGroupRegisters);
                return;
            }
            if (IsFloatRegister(destination) || IsFloatRegister(source))
            {
                if (!IsFloatRegister(destination) || !IsFloatRegister(source))
                    throw new NotSupportedException("Cross-class register move requires an explicit conversion or bitcast.");
                EmitFloatingR(_owner._machineTarget.HasD ? RVInstrKind.FsgnjD : RVInstrKind.FsgnjS, destination, source, source);
                return;
            }
            EmitImm(RVInstrKind.Addi, destination, source, 0);
        }

        private void EmitImm(RVInstrKind opcode, MachineRegister destination, MachineRegister source, int immediate)
        {
            if (!FitsSignedImmediate(immediate, 12))
                throw new ArgumentOutOfRangeException(nameof(immediate));
            Emit(RVInstruction.I(opcode, ToRegister(destination), ToRegister(source), immediate));
        }

        private void EmitShiftImmediate(RVInstrKind opcode, MachineRegister destination, MachineRegister source, int amount)
            => Emit(new RVInstruction(opcode, ToRegister(destination), ToRegister(source), RVRegister.Invalid, amount));

        private bool IsSignedIntegerType(QualifiedType type)
            => GimpleTypes.IsIntegerLike(type) && GimpleTypes.IsSigned(type, _owner._target);

        private bool IsUnsignedIntegerType(QualifiedType type)
            => GimpleTypes.IsIntegerLike(type) && !GimpleTypes.IsSigned(type, _owner._target);

        private void NormalizeScalarRegister(MachineRegister register, QualifiedType type)
        {
            if (IsRiscVVectorType(type) || IsFloatType(type))
                return;
            NormalizeIntegerRegister(register, type);
        }

        // A value nothing reads above its own width is already what its every use wants
        private void NormalizeResultRegister(MachineRegister destination, LirVirtualRegister result)
        {
            if (_lowBits.IsLowBitsOnly(result))
                return;
            NormalizeScalarRegister(destination, result.Type);
        }

        private void NormalizeIntegerRegister(MachineRegister register, QualifiedType type)
        {
            if (!IsIntegerLike(type) && !IsPointerLike(type))
                return;
            if (IsPointerLike(type))
                return;

            var required = CanonicalIntegerRepresentation(type);
            if (!required.IsKnown || IntegerRepresentationSatisfies(GetIntegerRepresentation(register), required))
                return;

            ExtendIntegerRegister(register, register, required);
        }

        private void ExtendIntegerRegister(MachineRegister destination, MachineRegister source, IntegerRepresentationFact required)
        {
            var unsigned = required.Kind == IntegerRepresentationKind.ZeroExtended;
            var is64Bit = _owner._target.Is64Bit;
            var hasB = _owner._machineTarget.HasB;
            if (unsigned && required.Bits <= 11)
            {
                EmitImm(RVInstrKind.Andi, destination, source, (1 << required.Bits) - 1);
            }
            else if (is64Bit && required.Bits == 32 && (!unsigned || hasB))
            {
                if (unsigned)
                    Emit(RVInstruction.R(RVInstrKind.AddUw, ToRegister(destination), ToRegister(source), RVRegister.X0));
                else
                    EmitImm(RVInstrKind.Addiw, destination, source, 0);
            }
            // zext.h has an RV64-only encoding here
            else if (hasB && (required.Bits == 8 || required.Bits == 16 && (!unsigned || is64Bit)))
            {
                var opcode = unsigned ? RVInstrKind.ZextH : required.Bits == 8 ? RVInstrKind.SextB : RVInstrKind.SextH;
                Emit(RVInstruction.R(opcode, ToRegister(destination), ToRegister(source), RVRegister.X0));
            }
            else
            {
                var shift = _owner._target.RegisterSize * 8 - required.Bits;
                EmitShiftImmediate(RVInstrKind.Slli, destination, source, shift);
                EmitShiftImmediate(unsigned ? RVInstrKind.Srli : RVInstrKind.Srai, destination, destination, shift);
            }
            SetIntegerRepresentation(destination, required);
        }

        /// <summary>Reports what a value of this type has to look like to stand in for one that wide</summary>
        private IntegerRepresentationFact WideningRepresentation(QualifiedType source, int destinationBits)
        {
            if (!IsIntegerLike(source) && !IsPointerLike(source))
                return IntegerRepresentationFact.Unknown;

            var bits = Math.Min(SizeOf(source) * 8, destinationBits);
            if (bits >= destinationBits)
                return IntegerRepresentationFact.Unknown;
            return IsUnsignedIntegerType(source) || IsPointerLike(source)
                ? IntegerRepresentationFact.ZeroExtended(bits)
                : IntegerRepresentationFact.SignExtended(bits);
        }

        // A register with no tracked fact still holds whatever the canonical form of its type guarantees
        private IntegerRepresentationFact KnownIntegerRepresentation(MachineRegister register, QualifiedType type)
        {
            var fact = GetIntegerRepresentation(register);
            return fact.IsKnown ? fact : CanonicalIntegerRepresentation(type);
        }

        /// <summary>Widens a value that is about to be read at more bits than its own type carries</summary>
        private MachineRegister ExtendOperandToWidth(MachineRegister register, QualifiedType type, int destinationBits, MachineRegister scratch)
        {
            var required = WideningRepresentation(type, destinationBits);
            if (!required.IsKnown || IntegerRepresentationSatisfies(KnownIntegerRepresentation(register, type), required))
                return register;

            ExtendIntegerRegister(scratch, register, required);
            return scratch;
        }

        // Also the psABI form: RV64 keeps every 32-bit value sign-extended, as the *w instructions leave it
        private IntegerRepresentationFact CanonicalIntegerRepresentation(QualifiedType type)
        {
            if (!IsIntegerLike(type) || IsPointerLike(type))
                return IntegerRepresentationFact.Unknown;

            var bits = checked(SizeOf(type) * 8);
            var registerBits = checked(_owner._target.RegisterSize * 8);
            if (bits >= registerBits)
                return IntegerRepresentationFact.Unknown;
            if (bits == 32)
                return IntegerRepresentationFact.SignExtended(32);
            return IsUnsignedIntegerType(type)
                ? IntegerRepresentationFact.ZeroExtended(bits)
                : IntegerRepresentationFact.SignExtended(bits);
        }

        private bool IsCanonicallySignExtended(QualifiedType type)
            => CanonicalIntegerRepresentation(type).Kind == IntegerRepresentationKind.SignExtended;

        private long CanonicalConstant(long value, QualifiedType type)
        {
            var canonical = CanonicalIntegerRepresentation(type);
            if (!canonical.IsKnown)
                return value;
            var shift = 64 - canonical.Bits;
            return canonical.Kind == IntegerRepresentationKind.SignExtended
                ? value << shift >> shift
                : (long)((ulong)value << shift >> shift);
        }

        private long CanonicalImmediate(LirOperand operand)
            => CanonicalConstant(ConvertIntegerConstant(operand.Immediate), operand.Type);

        private bool TryGetCanonicalImmediate12(LirOperand operand, out int immediate)
            => TryEncodeSignedImmediate12(unchecked((ulong)CanonicalImmediate(operand)), _owner._target.RegisterSize * 8, out immediate);

        private bool IntegerRepresentationSatisfies(IntegerRepresentationFact actual, QualifiedType type)
        {
            if (IsPointerLike(type))
                return true;
            var required = CanonicalIntegerRepresentation(type);
            return !required.IsKnown || IntegerRepresentationSatisfies(actual, required);
        }

        private static bool IntegerRepresentationSatisfies(IntegerRepresentationFact actual, IntegerRepresentationFact required)
        {
            if (!required.IsKnown)
                return true;
            if (!actual.IsKnown)
                return false;
            if (required.Kind == IntegerRepresentationKind.ZeroExtended)
                return actual.Kind == IntegerRepresentationKind.ZeroExtended && actual.Bits <= required.Bits;
            if (actual.Kind == IntegerRepresentationKind.SignExtended)
                return actual.Bits <= required.Bits;
            return actual.Kind == IntegerRepresentationKind.ZeroExtended && actual.Bits < required.Bits;
        }

        private IntegerRepresentationFact GetIntegerRepresentation(MachineRegister register)
            => GetIntegerRepresentation(ToRegister(register));

        private IntegerRepresentationFact GetIntegerRepresentation(RVRegister register)
        {
            if (register == RVRegister.X0)
                return IntegerRepresentationFact.ZeroExtended(1);
            var index = (int)register;
            return index > 0 && index < _integerRepresentationFacts.Length
                ? _integerRepresentationFacts[index]
                : IntegerRepresentationFact.Unknown;
        }

        private void SetIntegerRepresentation(MachineRegister register, IntegerRepresentationFact fact)
            => SetIntegerRepresentation(ToRegister(register), fact);

        private void SetIntegerRepresentation(RVRegister register, IntegerRepresentationFact fact)
        {
            var index = (int)register;
            if (index > 0 && index < _integerRepresentationFacts.Length)
                _integerRepresentationFacts[index] = fact;
        }

        private void ClearIntegerRepresentationFacts()
        {
            Array.Clear(_integerRepresentationFacts, 0, _integerRepresentationFacts.Length);
            ClearVectorConfiguration();
        }

        private void ClearVectorConfiguration()
        {
            _vectorConfigType = -1;
            _vectorConfigLength = RVRegister.Invalid;
            _vectorConfigResult = RVRegister.Invalid;
        }

        private void TrackVectorConfiguration(RVInstruction instruction)
        {
            if (_vectorConfigType < 0)
                return;

            if (instruction.Opcode is RVInstrKind.Jal or RVInstrKind.Jalr or RVInstrKind.Ecall or RVInstrKind.Ebreak
                or RVInstrKind.Vsetvl or RVInstrKind.Vsetivli or RVInstrKind.Vsetvli)
            {
                ClearVectorConfiguration();
                return;
            }

            if (RVRegisters.IsInteger(instruction.Rd) && instruction.Rd != RVRegister.X0)
            {
                if (instruction.Rd == _vectorConfigLength)
                    _vectorConfigLength = RVRegister.Invalid;
                if (instruction.Rd == _vectorConfigResult)
                    _vectorConfigResult = RVRegister.Invalid;
            }
        }

        private void ClearCallerClobberedIntegerRepresentationFacts()
        {
            _integerRepresentationFacts[1] = IntegerRepresentationFact.Unknown;
            for (var i = 5; i <= 7; i++)
                _integerRepresentationFacts[i] = IntegerRepresentationFact.Unknown;
            for (var i = 10; i <= 17; i++)
                _integerRepresentationFacts[i] = IntegerRepresentationFact.Unknown;
            for (var i = 28; i <= 31; i++)
                _integerRepresentationFacts[i] = IntegerRepresentationFact.Unknown;
        }

        private void TrackIntegerRepresentation(RVInstruction instruction)
        {
            if (instruction.Opcode is RVInstrKind.Jal or RVInstrKind.Jalr or RVInstrKind.Ecall)
            {
                if (instruction.Opcode == RVInstrKind.Ecall || instruction.Rd != RVRegister.X0)
                    ClearCallerClobberedIntegerRepresentationFacts();
                return;
            }

            var rd = (int)instruction.Rd;
            if (rd <= 0 || rd >= _integerRepresentationFacts.Length)
                return;

            var source = GetIntegerRepresentation(instruction.Rs1);
            var fact = IntegerRepresentationFact.Unknown;
            switch (instruction.Opcode)
            {
                // A register move carries the source representation, so a following no-op
                // conversion does not have to re-extend the value
                case RVInstrKind.Addi when instruction.Immediate == 0:
                    fact = source;
                    break;
                case RVInstrKind.Lb:
                    fact = IntegerRepresentationFact.SignExtended(8);
                    break;
                case RVInstrKind.Lh:
                    fact = IntegerRepresentationFact.SignExtended(16);
                    break;
                case RVInstrKind.Lw:
                case RVInstrKind.LrW:
                case RVInstrKind.AmoSwapW:
                case RVInstrKind.AmoAddW:
                case RVInstrKind.AmoXorW:
                case RVInstrKind.AmoAndW:
                case RVInstrKind.AmoOrW:
                case RVInstrKind.AmoMinW:
                case RVInstrKind.AmoMaxW:
                case RVInstrKind.AmoMinuW:
                case RVInstrKind.AmoMaxuW:
                case RVInstrKind.AmocasW:
                    fact = IntegerRepresentationFact.SignExtended(32);
                    break;
                case RVInstrKind.Lbu:
                    fact = IntegerRepresentationFact.ZeroExtended(8);
                    break;
                case RVInstrKind.Lhu:
                    fact = IntegerRepresentationFact.ZeroExtended(16);
                    break;
                case RVInstrKind.Lwu:
                    fact = IntegerRepresentationFact.ZeroExtended(32);
                    break;
                // A logical 32-bit right shift clears bit 31, so the sign extension to 64 bits is
                // a no-op and the result is known to be zero-extended
                case RVInstrKind.Srliw when instruction.Immediate > 0:
                    fact = IntegerRepresentationFact.ZeroExtended(32 - instruction.Immediate);
                    break;
                case RVInstrKind.Addiw:
                case RVInstrKind.Slliw:
                case RVInstrKind.Srliw:
                case RVInstrKind.Sraiw:
                case RVInstrKind.Addw:
                case RVInstrKind.Subw:
                case RVInstrKind.Sllw:
                case RVInstrKind.Srlw:
                case RVInstrKind.Sraw:
                case RVInstrKind.Rolw:
                case RVInstrKind.Rorw:
                case RVInstrKind.Roriw:
                case RVInstrKind.Mulw:
                case RVInstrKind.Divw:
                case RVInstrKind.Divuw:
                case RVInstrKind.Remw:
                case RVInstrKind.Remuw:
                case RVInstrKind.FcvtWS:
                case RVInstrKind.FcvtWuS:
                case RVInstrKind.FcvtWD:
                case RVInstrKind.FcvtWuD:
                case RVInstrKind.FmvXW:
                    fact = IntegerRepresentationFact.SignExtended(32);
                    break;
                case RVInstrKind.Slti:
                case RVInstrKind.Sltiu:
                case RVInstrKind.Slt:
                case RVInstrKind.Sltu:
                case RVInstrKind.FeqS:
                case RVInstrKind.FltS:
                case RVInstrKind.FleS:
                case RVInstrKind.FeqD:
                case RVInstrKind.FltD:
                case RVInstrKind.FleD:
                    fact = IntegerRepresentationFact.ZeroExtended(1);
                    break;
                case RVInstrKind.Addi when instruction.Rs1 == RVRegister.X0:
                    fact = RepresentationForConstant(instruction.Immediate);
                    break;
                case RVInstrKind.Addi when instruction.Immediate == 0:
                    fact = source;
                    break;
                case RVInstrKind.Xori when instruction.Immediate == 1 && source.Kind == IntegerRepresentationKind.ZeroExtended && source.Bits <= 1:
                    fact = IntegerRepresentationFact.ZeroExtended(1);
                    break;
                case RVInstrKind.Andi when instruction.Immediate >= 0:
                    fact = RepresentationForNonNegativeMask((uint)instruction.Immediate);
                    break;
                case RVInstrKind.Andi when source.Kind == IntegerRepresentationKind.ZeroExtended:
                    fact = source;
                    break;
                case RVInstrKind.Andi:
                case RVInstrKind.Ori:
                case RVInstrKind.Xori:
                    fact = CommonSignExtension(source, RepresentationForConstant(instruction.Immediate));
                    break;
                case RVInstrKind.And:
                    {
                        var right = GetIntegerRepresentation(instruction.Rs2);
                        if (source.Kind == IntegerRepresentationKind.ZeroExtended && right.Kind == IntegerRepresentationKind.ZeroExtended)
                            fact = IntegerRepresentationFact.ZeroExtended(Math.Min(source.Bits, right.Bits));
                        else if (source.Kind == IntegerRepresentationKind.ZeroExtended)
                            fact = source;
                        else if (right.Kind == IntegerRepresentationKind.ZeroExtended)
                            fact = right;
                        else
                            fact = CommonSignExtension(source, right);
                        break;
                    }
                case RVInstrKind.Or:
                case RVInstrKind.Xor:
                case RVInstrKind.Max:
                case RVInstrKind.Maxu:
                case RVInstrKind.Min:
                case RVInstrKind.Minu:
                    {
                        var right = GetIntegerRepresentation(instruction.Rs2);
                        if (source.Kind == IntegerRepresentationKind.ZeroExtended && right.Kind == IntegerRepresentationKind.ZeroExtended)
                            fact = IntegerRepresentationFact.ZeroExtended(Math.Max(source.Bits, right.Bits));
                        else
                            fact = CommonSignExtension(source, right);
                        break;
                    }
                case RVInstrKind.CzeroEqz:
                case RVInstrKind.CzeroNez:
                    fact = source;
                    break;
                case RVInstrKind.Bclri when source.Kind == IntegerRepresentationKind.ZeroExtended:
                    fact = source;
                    break;
                case RVInstrKind.Bclri:
                    fact = CommonSignExtension(source, RepresentationForConstant(~(1L << instruction.Immediate)));
                    break;
                case RVInstrKind.Bseti:
                case RVInstrKind.Binvi:
                    {
                        IntegerRepresentationFact bit = RepresentationForConstant(1L << instruction.Immediate);
                        fact = source.Kind == IntegerRepresentationKind.ZeroExtended && bit.IsKnown
                            ? IntegerRepresentationFact.ZeroExtended(Math.Max(source.Bits, bit.Bits))
                            : CommonSignExtension(source, bit);
                        break;
                    }
                case RVInstrKind.Bext:
                case RVInstrKind.Bexti:
                    fact = IntegerRepresentationFact.ZeroExtended(1);
                    break;
                case RVInstrKind.Andn when source.Kind == IntegerRepresentationKind.ZeroExtended:
                    fact = source;
                    break;
                case RVInstrKind.Andn:
                case RVInstrKind.Orn:
                case RVInstrKind.Xnor:
                    fact = CommonSignExtension(source, GetIntegerRepresentation(instruction.Rs2));
                    break;
                case RVInstrKind.SlliUw when instruction.Immediate < 32:
                    fact = IntegerRepresentationFact.ZeroExtended(32 + instruction.Immediate);
                    break;
                case RVInstrKind.AddUw when instruction.Rs2 == RVRegister.X0:
                    fact = IntegerRepresentationFact.ZeroExtended(32);
                    break;
                case RVInstrKind.SextB:
                    fact = IntegerRepresentationFact.SignExtended(8);
                    break;
                case RVInstrKind.SextH:
                    fact = IntegerRepresentationFact.SignExtended(16);
                    break;
                case RVInstrKind.ZextH:
                    fact = IntegerRepresentationFact.ZeroExtended(16);
                    break;
                case RVInstrKind.Srli when instruction.Immediate > 0:
                    fact = IntegerRepresentationFact.ZeroExtended(Math.Max(1, _owner._target.RegisterSize * 8 - instruction.Immediate));
                    break;
                case RVInstrKind.Srai when instruction.Immediate > 0:
                    fact = IntegerRepresentationFact.SignExtended(Math.Max(1, _owner._target.RegisterSize * 8 - instruction.Immediate));
                    break;
                case RVInstrKind.Lui when _owner._target.Is64Bit:
                    fact = IntegerRepresentationFact.SignExtended(32);
                    break;
            }

            _integerRepresentationFacts[rd] = fact;
        }

        // The narrowest fact holds, so 0xffffff zero-extended from 24 bits needs no sign extension as an int
        private static IntegerRepresentationFact RepresentationForConstant(long value)
        {
            if (value >= 0)
            {
                return value <= uint.MaxValue
                    ? IntegerRepresentationFact.ZeroExtended(Math.Max(1, 64 - BitOperations.LeadingZeroCount((ulong)value)))
                    : IntegerRepresentationFact.Unknown;
            }

            return value >= int.MinValue
                ? IntegerRepresentationFact.SignExtended(65 - BitOperations.LeadingZeroCount((ulong)~value))
                : IntegerRepresentationFact.Unknown;
        }

        // Bitwise results and min/max keep the extension both sources share; zero-extended from n bits is sign-extended from n + 1
        private static IntegerRepresentationFact CommonSignExtension(IntegerRepresentationFact left, IntegerRepresentationFact right)
        {
            if (!left.IsKnown || !right.IsKnown)
                return IntegerRepresentationFact.Unknown;
            static int SignedBits(IntegerRepresentationFact fact)
                => fact.Kind == IntegerRepresentationKind.SignExtended ? fact.Bits : fact.Bits + 1;
            return IntegerRepresentationFact.SignExtended(Math.Max(SignedBits(left), SignedBits(right)));
        }

        private static IntegerRepresentationFact RepresentationForNonNegativeMask(uint mask)
        {
            if (mask <= 1)
                return IntegerRepresentationFact.ZeroExtended(1);
            if (mask <= byte.MaxValue)
                return IntegerRepresentationFact.ZeroExtended(8);
            if (mask <= ushort.MaxValue)
                return IntegerRepresentationFact.ZeroExtended(16);
            return IntegerRepresentationFact.ZeroExtended(32);
        }

        private void EmitCall(string label)
            => EmitRelocatedJal(RVRegister.X1, label);

        private void EmitRelocatedJal(RVRegister link, string label)
        {
            var offset = _owner._text.ByteLength;
            Emit(RVInstruction.J(RVInstrKind.Jal, link, label));
            _owner._text.AddRelocation(offset, label, 0, RVObjectRelocationKind.Jal20);
        }

        private void EmitJump(string label)
        {
            Emit(RVInstruction.J(RVInstrKind.Jal, RVRegister.X0, label));
        }

        private void EmitBranch(RVInstrKind opcode, MachineRegister left, MachineRegister right, string label)
        {
            Emit(RVInstruction.B(opcode, ToRegister(left), ToRegister(right), label));
        }

        private void EmitReturnInstruction()
            => Emit(RVInstruction.I(RVInstrKind.Jalr, RVRegister.X0, RVRegister.X1, 0));

        private void EmitNop()
            => Emit(RVInstruction.I(RVInstrKind.Addi, RVRegister.X0, RVRegister.X0, 0));

        private void Emit(RVInstruction instruction)
        {
            if (_owner._text.ScratchBorrowed && instruction.Opcode is RVInstrKind.Jal or RVInstrKind.Jalr or
                RVInstrKind.Beq or RVInstrKind.Bne or RVInstrKind.Blt or RVInstrKind.Bge or RVInstrKind.Bltu or RVInstrKind.Bgeu)
                RestoreBorrowedScratch(instruction);
            EmitRaw(instruction);
        }

        private void EmitRaw(RVInstruction instruction)
        {
            _owner._text.Emit(instruction);
            TrackIntegerRepresentation(instruction);
            TrackVectorConfiguration(instruction);
        }

        private string LabelOf(LirBlock? block)
        {
            if (block is null || !_labels.TryGetValue(block, out var label))
                throw new InvalidOperationException("Missing label for LIR block.");
            return label;
        }

        private bool IsFallthroughTarget(LirBlock? target)
            => target is not null && ReferenceEquals(JumpTarget(target), _fallthroughBlock);

        private int IncomingStackOffset(int abiStackOffset)
            => checked(_totalFrameSize + abiStackOffset);

        private int SizeOf(QualifiedType type)
            => Math.Max(1, _owner._target.SizeOf(type));

        private int BlockAlignment(QualifiedType type)
            => Math.Max(1, _owner._target.AlignOf(type));

        private int SizeOfRegisterType(QualifiedType type)
        {
            if (type.Type is RVVectorType vector)
                return TargetRegisterInfo.VectorRegisterSize(_owner._target) * vector.RegisterCount;
            if (IsPointerLike(type))
                return _owner._target.PointerSize;
            if (IsFloatType(type))
                return Math.Max(1, SizeOf(type));
            return Math.Min(Math.Max(1, SizeOf(type)), _owner._target.RegisterSize);
        }

        private int PointerScale(QualifiedType pointerType)
        {
            if (pointerType.Type is PointerType pointer)
                return Math.Max(1, _owner._target.SizeOf(pointer.PointeeType));
            if (pointerType.Type is ArrayType array)
                return Math.Max(1, _owner._target.SizeOf(array.ElementType));
            return 1;
        }

        private int RegisterSaveSize(MachineRegister register)
        {
            if (IsVectorRegister(register))
                return TargetRegisterInfo.VectorRegisterSize(_owner._target);
            if (IsFloatRegister(register))
                return Math.Max(4, CAbi.RiscVAbiFloatingRegisterSize(_owner._target));
            return Math.Max(1, _owner._target.RegisterSize);
        }

        private bool TypesNeedIntegerConversion(QualifiedType source, QualifiedType destination)
        {
            if ((!IsIntegerLike(source) && !IsPointerLike(source)) || (!IsIntegerLike(destination) && !IsPointerLike(destination)))
                return false;
            if (IsPointerLike(destination))
                return false;

            var required = CanonicalIntegerRepresentation(destination);
            if (!required.IsKnown)
                return false;
            return !IntegerRepresentationSatisfies(CanonicalIntegerRepresentation(source), required);
        }

        private bool RequiresSoftwareScalar(QualifiedType type)
        {
            if (IsAggregateType(type) || IsPointerLike(type) || IsRiscVVectorType(type))
                return false;
            if (IsFloatType(type))
                return !UsesHardwareFloating(type) && SizeOf(type) > _owner._target.RegisterSize;
            return SizeOf(type) > _owner._target.RegisterSize;
        }

        private bool RequiresStackBackedScalar(QualifiedType type)
            => !IsAggregateType(type) && !IsPointerLike(type) && !IsRiscVVectorType(type) && !UsesHardwareFloating(type) && SizeOf(type) > _owner._target.RegisterSize;

        private bool RequiresBlockCopyStorage(QualifiedType type)
            => IsAggregateType(type) || RequiresStackBackedScalar(type);

        private bool UsesHardwareFloating(QualifiedType type)
            => CAbi.UsesHardwareFloatingRegister(_owner._target, type, isVariadicUnnamedArgument: false);

        private NotImplementedException HelperRequired(LirInstruction instruction, RiscVRuntimeHelperKind helper, string message)
            => new NotImplementedException(
                $"{message} Required helper: {helper}. Function '{_function.Symbol?.Name ?? _functionLabel}', LIR instruction #{instruction.Ordinal}.");

        private RiscVRuntimeHelperKind SelectScalarMoveHelper(QualifiedType type)
        {
            if (_owner._target.Is32Bit && IsIntegerLike(type) && SizeOf(type) == 8)
                return IsUnsignedIntegerType(type) ? RiscVRuntimeHelperKind.UInt64Move : RiscVRuntimeHelperKind.Int64Move;
            return RiscVRuntimeHelperKind.Unsupported;
        }

        private RiscVRuntimeHelperKind SelectConversionHelper(QualifiedType source, QualifiedType destination)
        {
            if (_owner._target.Is32Bit && ((IsIntegerLike(source) && SizeOf(source) == 8) || (IsIntegerLike(destination) && SizeOf(destination) == 8)))
                return RiscVRuntimeHelperKind.Int64Convert;
            if (IsFloatType(source) || IsFloatType(destination))
                return RiscVRuntimeHelperKind.SoftFloatConvert;
            return RiscVRuntimeHelperKind.Unsupported;
        }

        private RiscVRuntimeHelperKind SelectFloatingHelper(string op, QualifiedType type)
        {
            if (IsFloat32(type))
                return op switch
                {
                    "+" => RiscVRuntimeHelperKind.Float32Add,
                    "-" => RiscVRuntimeHelperKind.Float32Sub,
                    "*" => RiscVRuntimeHelperKind.Float32Mul,
                    "/" => RiscVRuntimeHelperKind.Float32Div,
                    _ => RiscVRuntimeHelperKind.SoftFloatOperation,
                };
            if (IsFloat64(type))
                return op switch
                {
                    "+" => RiscVRuntimeHelperKind.Float64Add,
                    "-" => RiscVRuntimeHelperKind.Float64Sub,
                    "*" => RiscVRuntimeHelperKind.Float64Mul,
                    "/" => RiscVRuntimeHelperKind.Float64Div,
                    _ => RiscVRuntimeHelperKind.SoftFloatOperation,
                };
            return RiscVRuntimeHelperKind.Unsupported;
        }

        private static bool SameBuiltinFloatingType(QualifiedType left, QualifiedType right)
            => (IsFloat32(left) && IsFloat32(right)) || (IsFloat64(left) && IsFloat64(right));

        private static bool FitsSignedImmediate(long value, int bits)
        {
            var min = -(1L << (bits - 1));
            var max = (1L << (bits - 1)) - 1;
            return value >= min && value <= max;
        }

        private static bool IsPowerOfTwo(int value)
            => value > 0 && (value & (value - 1)) == 0;

        private static int Log2(int value)
        {
            var result = 0;
            while (value > 1)
            {
                result++;
                value >>= 1;
            }
            return result;
        }

        private static int AlignUp(int value, int alignment)
        {
            if (alignment <= 1)
                return value;
            var remainder = value % alignment;
            return remainder == 0 ? value : checked(value + alignment - remainder);
        }

        private RVRegister ToAnyRegister(MachineRegister register)
        {
            if (IsScratchPlaceholder(register, out var role))
                register = BindScratch(role);
            if (register >= MachineRegister.X0 && register <= MachineRegister.X31)
                return (RVRegister)(int)register;
            if (register >= MachineRegister.F0 && register <= MachineRegister.F31)
                return (RVRegister)(int)register;
            if (register >= MachineRegister.V0 && register <= MachineRegister.V31)
                return (RVRegister)(int)register;
            throw new NotSupportedException("Unsupported machine register for instruction emission.");
        }

        private RVRegister ToRegister(MachineRegister register)
        {
            if (IsScratchPlaceholder(register, out var role))
                register = BindScratch(role);
            if (register >= MachineRegister.X0 && register <= MachineRegister.X31)
                return (RVRegister)(int)register;
            throw new NotSupportedException("Expected an integer register.");
        }

        private RVRegister ToFloatRegister(MachineRegister register)
        {
            if (IsScratchPlaceholder(register, out var role))
                register = BindScratch(role);
            if (register >= MachineRegister.F0 && register <= MachineRegister.F31)
                return (RVRegister)(int)register;
            throw new NotSupportedException("Expected a floating-point register.");
        }

        private static RVRegister ToVectorRegister(MachineRegister register)
        {
            if (register >= MachineRegister.V0 && register <= MachineRegister.V31)
                return (RVRegister)(int)register;
            throw new NotSupportedException("Expected a vector register.");
        }

        private static bool IsFloatRegister(MachineRegister register)
            => register >= MachineRegister.F0 && register <= MachineRegister.F31 ||
               IsScratchPlaceholder(register, out var role) && role >= ScratchRole.Floating0;

        private static bool IsVectorRegister(MachineRegister register)
            => register >= MachineRegister.V0 && register <= MachineRegister.V31;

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

        private NotSupportedException Unsupported(LirInstruction instruction, string message)
            => new NotSupportedException($"{message} Function '{_function.Symbol?.Name ?? _functionLabel}', LIR instruction #{instruction.Ordinal}.");

        private enum RiscVRuntimeHelperKind
        {
            Unsupported,
            Int64Move,
            UInt64Move,
            Int64Convert,
            SoftFloatOperation,
            SoftFloatConvert,
            Float32Add,
            Float32Sub,
            Float32Mul,
            Float32Div,
            Float64Add,
            Float64Sub,
            Float64Mul,
            Float64Div,
        }

        private readonly struct AddressParts
        {
            public MachineRegister BaseRegister { get; }
            public int Offset { get; }
            // A symbol base not emitted yet, the access carries the pair with the offset as its addend
            public string? PcrelSymbol { get; }

            public AddressParts(MachineRegister baseRegister, int offset, string? pcrelSymbol = null)
            {
                BaseRegister = baseRegister;
                Offset = offset;
                PcrelSymbol = pcrelSymbol;
            }
        }
    }

    private sealed class TextSectionBuilder
    {
        private readonly List<RVInstruction> _instructions = new List<RVInstruction>();
        private readonly Dictionary<string, int> _labels = new Dictionary<string, int>(StringComparer.Ordinal);
        private readonly List<RVObjectRelocation> _relocations = new List<RVObjectRelocation>();
        private readonly HashSet<string> _referenced = new HashSet<string>(StringComparer.Ordinal);
        private int[]? _compressedOffsets;

        public string Name { get; }
        public string CurrentLabel { get; private set; } = string.Empty;
        public int ByteLength => checked(_instructions.Count * 4);

        public TextSectionBuilder(string name)
        {
            Name = name;
        }

        public bool ScratchBorrowed { get; set; }

        /// <summary>Gives the place of a label in the finished code</summary>
        public int GetOffset(string label) => _labels[label];

        /// <summary>Gives the place an offset from a label has once the instructions are compressed</summary>
        public int GetFinalOffset(string label, int offset)
        {
            if (_compressedOffsets is null)
                return offset;
            int start = _labels[label];
            return _compressedOffsets[Array.BinarySearch(_compressedOffsets, start) + offset / 4] - start;
        }

        public void DefineLabel(string label)
        {
            if (ScratchBorrowed)
                throw new InvalidOperationException($"Label '{label}' falls inside code that holds a borrowed register.");
            if (!_labels.ContainsKey(label))
                _labels.Add(label, ByteLength);
            CurrentLabel = label;
        }

        public void Emit(RVInstruction instruction)
        {
            if (instruction.Symbol is not null)
                _referenced.Add(instruction.Symbol);
            _instructions.Add(instruction);
            CurrentLabel = string.Empty;
        }

        public void Reference(string symbol)
            => _referenced.Add(symbol);

        public bool EndsWithoutFallthrough
            => CurrentLabel.Length == 0 && _instructions.Count != 0 &&
               _instructions[^1].Opcode is RVInstrKind.Jal or RVInstrKind.Jalr && _instructions[^1].Rd == RVRegister.X0;

        public void EmitAssembly(string text, string labelPrefix, RVTarget target)
        {
            var program = RiscVAssembler.Assemble(text ?? string.Empty, target);
            var renamedLabels = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var label in program.Text.Labels.Keys)
                renamedLabels[label] = $"{labelPrefix}_{SanitizeSymbolName(label)}";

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
                Emit(RewriteInlineLabelReference(instruction, renamedLabels));
                offset = checked(offset + 4);
            }

            DefineInlineLabels(labelsByOffset, offset);
        }

        private void DefineInlineLabels(Dictionary<int, List<string>> labelsByOffset, int offset)
        {
            if (!labelsByOffset.TryGetValue(offset, out var labels))
                return;

            foreach (var label in labels)
                DefineLabel(label);
        }

        private static RVInstruction RewriteInlineLabelReference(
            RVInstruction instruction,
            IReadOnlyDictionary<string, string> renamedLabels)
        {
            return instruction.Symbol is not null && renamedLabels.TryGetValue(instruction.Symbol, out var replacement)
                ? instruction.WithSymbol(replacement, instruction.RelocationKind)
                : instruction;
        }

        public void AddRelocation(int offset, string symbol, int addend, RVObjectRelocationKind kind)
        {
            _relocations.Add(new RVObjectRelocation(Name, offset, symbol, addend, kind));
            _referenced.Add(symbol);
        }

        public void RelaxBranches(List<RVObjectSymbol> symbols)
        {
            while (true)
            {
                var relaxations = new BranchRelaxationKind[_instructions.Count];
                var extraInstructions = new int[_instructions.Count];
                var relaxationCount = 0;
                for (var i = 0; i < _instructions.Count; i++)
                {
                    var instruction = _instructions[i];
                    if (instruction.Symbol is null || !_labels.TryGetValue(instruction.Symbol, out var targetOffset))
                        continue;

                    var displacement = checked(targetOffset - i * 4);
                    BranchRelaxationKind relaxation;
                    if (IsConditionalBranch(instruction.Opcode))
                        relaxation = FitsBranchImmediate(displacement) ? BranchRelaxationKind.None : BranchRelaxationKind.ConditionalViaJal;
                    else if (instruction.Opcode == RVInstrKind.Jal)
                        relaxation = FitsJalImmediate(displacement) ? BranchRelaxationKind.None : BranchRelaxationKind.LongJal;
                    else
                        relaxation = BranchRelaxationKind.None;

                    if (relaxation == BranchRelaxationKind.None)
                        continue;
                    relaxations[i] = relaxation;
                    extraInstructions[i] = 1;
                    relaxationCount++;
                }

                if (relaxationCount == 0)
                    return;

                var prefix = new int[_instructions.Count + 1];
                for (var i = 0; i < _instructions.Count; i++)
                    prefix[i + 1] = checked(prefix[i] + extraInstructions[i]);

                int RemapOffset(int offset)
                {
                    var instructionIndex = offset / 4;
                    if ((uint)instructionIndex > (uint)_instructions.Count)
                        throw new InvalidOperationException("RISC-V text offset is outside the instruction stream.");
                    return checked(offset + prefix[instructionIndex] * 4);
                }

                var rewritten = new List<RVInstruction>(checked(_instructions.Count + prefix[_instructions.Count]));
                var generatedLabels = new List<KeyValuePair<string, int>>();
                var generatedRelocations = new List<RVObjectRelocation>();
                for (var i = 0; i < _instructions.Count; i++)
                {
                    var instruction = _instructions[i];
                    var relaxation = relaxations[i];
                    if (relaxation == BranchRelaxationKind.None)
                    {
                        rewritten.Add(instruction);
                        continue;
                    }

                    var rewrittenOffset = checked(rewritten.Count * 4);
                    switch (relaxation)
                    {
                        case BranchRelaxationKind.ConditionalViaJal:
                            {
                                var skipLabel = CreateRelaxationLabel();
                                rewritten.Add(RVInstruction.B(InvertBranch(instruction.Opcode), instruction.Rs1, instruction.Rs2, skipLabel));
                                rewritten.Add(RVInstruction.J(RVInstrKind.Jal, RVRegister.X0, instruction.Symbol!));
                                generatedLabels.Add(new KeyValuePair<string, int>(skipLabel, checked(rewrittenOffset + 8)));
                                generatedRelocations.Add(new RVObjectRelocation(
                                    Name,
                                    checked(rewrittenOffset + 4),
                                    instruction.Symbol!,
                                    0,
                                    RVObjectRelocationKind.Jal20));
                                break;
                            }
                        case BranchRelaxationKind.LongJal:
                            {
                                var baseRegister = instruction.Rd == RVRegister.X0 ? RVRegister.X31 : instruction.Rd;
                                rewritten.Add(new RVInstruction(
                                    RVInstrKind.Auipc,
                                    baseRegister,
                                    symbol: instruction.Symbol,
                                    relocationKind: RVRelocationKind.AbsoluteUpper20));
                                rewritten.Add(new RVInstruction(
                                    RVInstrKind.Jalr,
                                    instruction.Rd,
                                    baseRegister,
                                    immediate: 0,
                                    symbol: instruction.Symbol,
                                    relocationKind: RVRelocationKind.AbsoluteLow12));
                                generatedRelocations.Add(new RVObjectRelocation(
                                    Name,
                                    rewrittenOffset,
                                    instruction.Symbol!,
                                    0,
                                    RVObjectRelocationKind.PcrelHi20));
                                generatedRelocations.Add(new RVObjectRelocation(
                                    Name,
                                    checked(rewrittenOffset + 4),
                                    instruction.Symbol!,
                                    0,
                                    RVObjectRelocationKind.PcrelLo12I));
                                break;
                            }
                        default:
                            throw new ArgumentOutOfRangeException();
                    }
                }

                foreach (var label in _labels.Keys.ToArray())
                    _labels[label] = RemapOffset(_labels[label]);
                foreach (var pair in generatedLabels)
                    _labels.Add(pair.Key, pair.Value);

                var oldRelocations = _relocations.ToArray();
                _relocations.Clear();
                foreach (var relocation in oldRelocations)
                {
                    var oldInstructionIndex = relocation.Offset / 4;
                    if ((uint)oldInstructionIndex < (uint)relaxations.Length &&
                        relaxations[oldInstructionIndex] != BranchRelaxationKind.None &&
                        relocation.Kind is RVObjectRelocationKind.Branch12 or RVObjectRelocationKind.Jal20)
                    {
                        continue;
                    }

                    _relocations.Add(new RVObjectRelocation(
                        relocation.SectionName,
                        RemapOffset(relocation.Offset),
                        relocation.SymbolName,
                        relocation.Addend,
                        relocation.Kind));
                }
                _relocations.AddRange(generatedRelocations);

                for (var i = 0; i < symbols.Count; i++)
                {
                    var symbol = symbols[i];
                    if (symbol.SectionName != Name)
                        continue;
                    var start = RemapOffset(symbol.Offset);
                    var end = RemapOffset(checked(symbol.Offset + symbol.Size));
                    symbols[i] = new RVObjectSymbol(
                        symbol.Name,
                        symbol.SectionName,
                        start,
                        checked(end - start),
                        symbol.Binding,
                        symbol.Kind,
                        symbol.IsTentative);
                }

                _instructions.Clear();
                _instructions.AddRange(rewritten);
            }
        }

        // Every instruction a 16-bit form expresses takes it, then each branch and jump whose label the shrinking layout brings within reach, which only ever shortens other distances
        public void Compress(List<RVObjectSymbol> symbols, RVTarget target)
        {
            if (!target.HasC || _labels.Values.Any(static offset => offset % 4 != 0) || _relocations.Any(static relocation => relocation.Offset % 4 != 0))
                return;

            int count = _instructions.Count;
            var relocated = new HashSet<int>();
            foreach (RVObjectRelocation relocation in _relocations)
            {
                if (relocation.Kind is not (RVObjectRelocationKind.Branch12 or RVObjectRelocationKind.Jal20))
                    relocated.Add(relocation.Offset / 4);
            }

            var jumps = new List<int>();
            for (int i = 0; i < count; i++)
            {
                RVInstruction instruction = _instructions[i];
                if (instruction.Symbol is not null)
                {
                    if (IsLocalLabel(instruction.Symbol) && _labels.ContainsKey(instruction.Symbol) && !relocated.Contains(i))
                        jumps.Add(i);
                }
                else if (!relocated.Contains(i) && TryCompress(instruction, target, out RVInstruction compressed))
                {
                    _instructions[i] = compressed;
                }
            }

            var offsets = new int[count + 1];
            for (bool changed = true; changed;)
            {
                for (int i = 0; i < count; i++)
                    offsets[i + 1] = offsets[i] + RVInstructionTable.GetEncodedSize(_instructions[i].Opcode);
                changed = false;
                foreach (int i in jumps)
                {
                    RVInstruction jump = _instructions[i];
                    if (RVInstructionTable.IsCompressed(jump.Opcode))
                        continue;
                    int displacement = offsets[_labels[jump.Symbol!] / 4] - offsets[i];
                    if (TryCompressJump(jump, target, displacement, out RVInstruction compressed))
                    {
                        _instructions[i] = compressed;
                        changed = true;
                    }
                }
            }

            _compressedOffsets = offsets;
            foreach (string label in _labels.Keys.ToArray())
                _labels[label] = offsets[_labels[label] / 4];
            for (int i = 0; i < _relocations.Count; i++)
            {
                RVObjectRelocation relocation = _relocations[i];
                _relocations[i] = new RVObjectRelocation(relocation.SectionName, offsets[relocation.Offset / 4], relocation.SymbolName, relocation.Addend, relocation.Kind);
            }

            for (int i = 0; i < symbols.Count; i++)
            {
                RVObjectSymbol symbol = symbols[i];
                if (symbol.SectionName != Name)
                    continue;
                int start = offsets[symbol.Offset / 4];
                int end = offsets[(symbol.Offset + symbol.Size) / 4];
                symbols[i] = new RVObjectSymbol(symbol.Name, symbol.SectionName, start, end - start, symbol.Binding, symbol.Kind, symbol.IsTentative);
            }
        }

        // A function label may be bound elsewhere when programs are composed, a block label never is
        private static bool IsLocalLabel(string label)
            => label.StartsWith(".L", StringComparison.Ordinal) || label.StartsWith("__riscv_relax_skip_", StringComparison.Ordinal);

        private static bool TryCompress(RVInstruction instruction, RVTarget target, out RVInstruction compressed)
        {
            compressed = default;
            if (!target.HasC || instruction.HasSymbol)
                return false;

            RVRegister rd = instruction.Rd;
            RVRegister rs1 = instruction.Rs1;
            RVRegister rs2 = instruction.Rs2;
            int immediate = instruction.Immediate;
            bool zcb = target.Has(RVIsaFlags.Zcb);
            RVInstrKind opcode = RVInstrKind.Invalid;
            switch (instruction.Opcode)
            {
                case RVInstrKind.Addi when rd == RVRegister.X0:
                    if (rs1 == RVRegister.X0 && immediate == 0)
                        opcode = RVInstrKind.CNop;
                    break;
                case RVInstrKind.Addi when rs1 == RVRegister.X0:
                    if (FitsSigned6(immediate))
                        (opcode, rs1) = (RVInstrKind.CLi, RVRegister.Invalid);
                    break;
                case RVInstrKind.Addi when immediate == 0:
                    (opcode, rs2, rs1) = (RVInstrKind.CMv, rs1, RVRegister.Invalid);
                    break;
                case RVInstrKind.Addi when rd == rs1 && rd == RVRegister.X2:
                    if (immediate % 16 == 0 && immediate is >= -512 and <= 496)
                        (opcode, rd, rs1) = (RVInstrKind.CAddi16Sp, RVRegister.Invalid, RVRegister.Invalid);
                    break;
                case RVInstrKind.Addi when rd == rs1:
                    if (FitsSigned6(immediate))
                        (opcode, rs1) = (RVInstrKind.CAddi, RVRegister.Invalid);
                    break;
                case RVInstrKind.Addi when rs1 == RVRegister.X2:
                    if (IsShort(rd) && immediate % 4 == 0 && immediate is > 0 and <= 1020)
                        (opcode, rs1) = (RVInstrKind.CAddi4Spn, RVRegister.Invalid);
                    break;
                case RVInstrKind.Addiw when rd == rs1 && rd != RVRegister.X0:
                    if (FitsSigned6(immediate))
                        (opcode, rs1) = (RVInstrKind.CAddiw, RVRegister.Invalid);
                    break;
                case RVInstrKind.Lui when rd is not (RVRegister.X0 or RVRegister.X2):
                    // lui takes its 20-bit field either sign-extended or as the raw pattern
                    int upper = immediate >= 0x80000 ? immediate - 0x100000 : immediate;
                    if (upper != 0 && FitsSigned6(upper))
                        (opcode, immediate) = (RVInstrKind.CLui, upper);
                    break;
                case RVInstrKind.Slli when rd == rs1 && rd != RVRegister.X0 && immediate > 0:
                    opcode = RVInstrKind.CSlli;
                    rs1 = RVRegister.Invalid;
                    break;
                case RVInstrKind.Srli or RVInstrKind.Srai when rd == rs1 && IsShort(rd) && immediate > 0:
                    opcode = instruction.Opcode == RVInstrKind.Srli ? RVInstrKind.CSrli : RVInstrKind.CSrai;
                    rs1 = RVRegister.Invalid;
                    break;
                case RVInstrKind.Andi when rd == rs1 && IsShort(rd):
                    if (FitsSigned6(immediate))
                        (opcode, rs1) = (RVInstrKind.CAndi, RVRegister.Invalid);
                    else if (zcb && immediate == 0xff)
                        (opcode, rs1, immediate) = (RVInstrKind.CZextB, RVRegister.Invalid, 0);
                    break;
                case RVInstrKind.Xori when rd == rs1 && IsShort(rd) && zcb && immediate == -1:
                    (opcode, rs1, immediate) = (RVInstrKind.CNot, RVRegister.Invalid, 0);
                    break;
                case RVInstrKind.Add when rd != RVRegister.X0:
                    if (rs1 == RVRegister.X0 || rs2 == RVRegister.X0)
                    {
                        RVRegister source = rs1 == RVRegister.X0 ? rs2 : rs1;
                        if (source != RVRegister.X0)
                            (opcode, rs1, rs2) = (RVInstrKind.CMv, RVRegister.Invalid, source);
                    }
                    else if (rd == rs1 || rd == rs2)
                    {
                        (opcode, rs2, rs1) = (RVInstrKind.CAdd, rd == rs1 ? rs2 : rs1, RVRegister.Invalid);
                    }
                    break;
                case RVInstrKind.Sub:
                    opcode = ShortPair(ref rd, ref rs1, ref rs2, commutative: false) ? RVInstrKind.CSub : RVInstrKind.Invalid;
                    break;
                case RVInstrKind.Subw:
                    opcode = ShortPair(ref rd, ref rs1, ref rs2, commutative: false) ? RVInstrKind.CSubw : RVInstrKind.Invalid;
                    break;
                case RVInstrKind.Xor:
                    opcode = ShortPair(ref rd, ref rs1, ref rs2, commutative: true) ? RVInstrKind.CXor : RVInstrKind.Invalid;
                    break;
                case RVInstrKind.Or:
                    opcode = ShortPair(ref rd, ref rs1, ref rs2, commutative: true) ? RVInstrKind.COr : RVInstrKind.Invalid;
                    break;
                case RVInstrKind.And:
                    opcode = ShortPair(ref rd, ref rs1, ref rs2, commutative: true) ? RVInstrKind.CAnd : RVInstrKind.Invalid;
                    break;
                case RVInstrKind.Addw:
                    opcode = ShortPair(ref rd, ref rs1, ref rs2, commutative: true) ? RVInstrKind.CAddw : RVInstrKind.Invalid;
                    break;
                case RVInstrKind.Mul when zcb:
                    opcode = ShortPair(ref rd, ref rs1, ref rs2, commutative: true) ? RVInstrKind.CMul : RVInstrKind.Invalid;
                    break;
                case RVInstrKind.AddUw when zcb && rd == rs1 && IsShort(rd) && rs2 == RVRegister.X0:
                    (opcode, rs1, rs2) = (RVInstrKind.CZextW, RVRegister.Invalid, RVRegister.Invalid);
                    break;
                case RVInstrKind.ZextH or RVInstrKind.SextB or RVInstrKind.SextH when zcb && rd == rs1 && IsShort(rd):
                    opcode = instruction.Opcode switch
                    {
                        RVInstrKind.ZextH => RVInstrKind.CZextH,
                        RVInstrKind.SextB => RVInstrKind.CSextB,
                        _ => RVInstrKind.CSextH,
                    };
                    (rs1, rs2) = (RVRegister.Invalid, RVRegister.Invalid);
                    break;
                case RVInstrKind.Lw:
                    opcode = rs1 == RVRegister.X2 && rd != RVRegister.X0 && IsScaled(immediate, 4, 252) ? RVInstrKind.CLwSp
                        : IsShort(rd) && IsShort(rs1) && IsScaled(immediate, 4, 124) ? RVInstrKind.CLw
                        : RVInstrKind.Invalid;
                    break;
                case RVInstrKind.Ld:
                    opcode = rs1 == RVRegister.X2 && rd != RVRegister.X0 && IsScaled(immediate, 8, 504) ? RVInstrKind.CLdSp
                        : IsShort(rd) && IsShort(rs1) && IsScaled(immediate, 8, 248) ? RVInstrKind.CLd
                        : RVInstrKind.Invalid;
                    break;
                case RVInstrKind.Lbu when zcb && IsShort(rd) && IsShort(rs1) && immediate is >= 0 and <= 3:
                    opcode = RVInstrKind.CLbu;
                    break;
                case RVInstrKind.Lhu or RVInstrKind.Lh when zcb && IsShort(rd) && IsShort(rs1) && immediate is 0 or 2:
                    opcode = instruction.Opcode == RVInstrKind.Lhu ? RVInstrKind.CLhu : RVInstrKind.CLh;
                    break;
                case RVInstrKind.Fld when IsShortFloat(rd) && IsShort(rs1) && IsScaled(immediate, 8, 248):
                    opcode = RVInstrKind.CFld;
                    break;
                case RVInstrKind.Sw:
                    opcode = rs1 == RVRegister.X2 && IsScaled(immediate, 4, 252) ? RVInstrKind.CSwSp
                        : IsShort(rs2) && IsShort(rs1) && IsScaled(immediate, 4, 124) ? RVInstrKind.CSw
                        : RVInstrKind.Invalid;
                    break;
                case RVInstrKind.Sd:
                    opcode = rs1 == RVRegister.X2 && IsScaled(immediate, 8, 504) ? RVInstrKind.CSdSp
                        : IsShort(rs2) && IsShort(rs1) && IsScaled(immediate, 8, 248) ? RVInstrKind.CSd
                        : RVInstrKind.Invalid;
                    break;
                case RVInstrKind.Sb when zcb && IsShort(rs2) && IsShort(rs1) && immediate is >= 0 and <= 3:
                    opcode = RVInstrKind.CSb;
                    break;
                case RVInstrKind.Sh when zcb && IsShort(rs2) && IsShort(rs1) && immediate is 0 or 2:
                    opcode = RVInstrKind.CSh;
                    break;
                case RVInstrKind.Fsd when IsShortFloat(rs2) && IsShort(rs1) && IsScaled(immediate, 8, 248):
                    opcode = RVInstrKind.CFsd;
                    break;
                case RVInstrKind.Jalr when immediate == 0 && rs1 != RVRegister.X0 && rd is RVRegister.X0 or RVRegister.X1:
                    (opcode, rd) = (rd == RVRegister.X0 ? RVInstrKind.CJr : RVInstrKind.CJalr, RVRegister.Invalid);
                    break;
                case RVInstrKind.Ebreak:
                    opcode = RVInstrKind.CEbreak;
                    break;
            }

            if (opcode == RVInstrKind.Invalid || !target.Has(RVInstructionTable.Get(opcode).RequiredIsa) ||
                RVInstructionTable.Get(opcode).Requires64Bit && !target.Is64Bit || RVInstructionTable.Get(opcode).Requires32Bit && target.Is64Bit)
            {
                return false;
            }

            compressed = new RVInstruction(opcode, rd, rs1, rs2, immediate, flags: instruction.Flags);
            return true;
        }

        private static bool TryCompressJump(RVInstruction instruction, RVTarget target, int displacement, out RVInstruction compressed)
        {
            compressed = default;
            if (!target.HasC || (displacement & 1) != 0)
                return false;

            switch (instruction.Opcode)
            {
                case RVInstrKind.Beq or RVInstrKind.Bne when displacement is >= -256 and <= 254:
                    RVRegister tested = instruction.Rs2 == RVRegister.X0 ? instruction.Rs1 : instruction.Rs1 == RVRegister.X0 ? instruction.Rs2 : RVRegister.Invalid;
                    if (!IsShort(tested))
                        return false;
                    compressed = new RVInstruction(instruction.Opcode == RVInstrKind.Beq ? RVInstrKind.CBeqz : RVInstrKind.CBnez,
                        rs1: tested, symbol: instruction.Symbol, relocationKind: instruction.RelocationKind);
                    return true;
                case RVInstrKind.Jal when displacement is >= -2048 and <= 2046:
                    if (instruction.Rd == RVRegister.X0)
                        compressed = new RVInstruction(RVInstrKind.CJ, symbol: instruction.Symbol, relocationKind: instruction.RelocationKind);
                    else if (instruction.Rd == RVRegister.X1 && target.Is32Bit)
                        compressed = new RVInstruction(RVInstrKind.CJal, symbol: instruction.Symbol, relocationKind: instruction.RelocationKind);
                    else
                        return false;
                    return true;
                default:
                    return false;
            }
        }

        private static bool ShortPair(ref RVRegister rd, ref RVRegister rs1, ref RVRegister rs2, bool commutative)
        {
            if (!IsShort(rd))
                return false;
            if (rd == rs1 && IsShort(rs2))
            {
                rs1 = RVRegister.Invalid;
                return true;
            }
            if (commutative && rd == rs2 && IsShort(rs1))
            {
                (rs2, rs1) = (rs1, RVRegister.Invalid);
                return true;
            }
            return false;
        }

        private static bool FitsSigned6(int value)
            => value is >= -32 and <= 31;

        private static bool IsScaled(int value, int scale, int max)
            => value >= 0 && value <= max && value % scale == 0;

        private static bool IsShort(RVRegister register)
            => RVRegisters.IsInteger(register) && RVRegisters.IntegerIndex(register) is >= 8 and <= 15;

        private static bool IsShortFloat(RVRegister register)
            => RVRegisters.IsFloat(register) && RVRegisters.FloatIndex(register) is >= 8 and <= 15;

        private string CreateRelaxationLabel()
        {
            while (true)
            {
                var label = $"__riscv_relax_skip_{_nextRelaxationLabelId++}";
                if (!_labels.ContainsKey(label))
                    return label;
            }
        }

        private static bool FitsJalImmediate(int displacement)
            => (displacement & 1) == 0 && displacement >= -1048576 && displacement <= 1048574;

        private static bool FitsBranchImmediate(int displacement)
            => (displacement & 1) == 0 && displacement >= -4096 && displacement <= 4094;

        private static bool IsConditionalBranch(RVInstrKind opcode)
            => opcode is RVInstrKind.Beq or RVInstrKind.Bne or RVInstrKind.Blt or RVInstrKind.Bge or RVInstrKind.Bltu or RVInstrKind.Bgeu;

        private static RVInstrKind InvertBranch(RVInstrKind opcode)
            => opcode switch
            {
                RVInstrKind.Beq => RVInstrKind.Bne,
                RVInstrKind.Bne => RVInstrKind.Beq,
                RVInstrKind.Blt => RVInstrKind.Bge,
                RVInstrKind.Bge => RVInstrKind.Blt,
                RVInstrKind.Bltu => RVInstrKind.Bgeu,
                RVInstrKind.Bgeu => RVInstrKind.Bltu,
                _ => throw new ArgumentOutOfRangeException(nameof(opcode)),
            };

        private enum BranchRelaxationKind : byte
        {
            None,
            ConditionalViaJal,
            LongJal,
        }

        private int _nextRelaxationLabelId;

        public RVTextSection ToSection()
        {
            foreach (var label in _labels.Keys.Where(IsUnreferenced).ToList())
                _labels.Remove(label);
            return new RVTextSection(_instructions, _labels, _relocations.ToImmutableArray());
        }

        private bool IsUnreferenced(string label)
            => label.StartsWith(".L", StringComparison.Ordinal) && !_referenced.Contains(label);
    }

    private sealed class DataSectionBuilder
    {
        private readonly List<byte> _data = new List<byte>();
        private readonly List<RVObjectRelocation> _relocations = new List<RVObjectRelocation>();

        public string Name { get; }
        public RVObjectSectionKind Kind { get; }
        public int ByteLength => _data.Count;
        public int Alignment { get; private set; } = 1;

        public DataSectionBuilder(string name, RVObjectSectionKind kind)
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

        public void DefineSymbol(string name, int offset, int size, RVObjectSymbolBinding binding, List<RVObjectSymbol> symbols)
            => symbols.Add(new RVObjectSymbol(name, Name, offset, size, binding, RVObjectSymbolKind.Object));

        public void AddRelocation(int offset, string symbol, int addend, RVObjectRelocationKind kind)
            => _relocations.Add(new RVObjectRelocation(Name, offset, symbol, addend, kind));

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

        public void EmitInteger(long value, int size, TargetEndianness endianness)
        {
            var bytes = BitConverter.GetBytes(value);
            if (endianness == TargetEndianness.Big)
                Array.Reverse(bytes);
            if (endianness == TargetEndianness.Little)
            {
                for (var i = 0; i < size; i++)
                    _data.Add(i < bytes.Length ? bytes[i] : (byte)0);
            }
            else
            {
                for (var i = bytes.Length - size; i < bytes.Length; i++)
                    _data.Add(i >= 0 ? bytes[i] : (byte)0);
            }
        }

        public RVDataSection ToSection()
            => new RVDataSection(Name, Kind, Alignment, _data.ToImmutableArray(), 0, _relocations.ToImmutableArray());

        private static int AlignUp(int value, int alignment)
        {
            if (alignment <= 1)
                return value;
            var remainder = value % alignment;
            return remainder == 0 ? value : checked(value + alignment - remainder);
        }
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
            RVObjectSymbolBinding binding,
            List<RVObjectSymbol> symbols,
            bool isTentative = false)
            => symbols.Add(new RVObjectSymbol(name, Name, offset, size, binding, RVObjectSymbolKind.Object, isTentative));

        public RVDataSection ToSection()
            => new RVDataSection(Name, RVObjectSectionKind.Bss, Alignment, ImmutableArray<byte>.Empty, ByteLength, ImmutableArray<RVObjectRelocation>.Empty);

        private static int AlignUp(int value, int alignment)
        {
            if (alignment <= 1)
                return value;
            var remainder = value % alignment;
            return remainder == 0 ? value : checked(value + alignment - remainder);
        }
    }
}
