using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace Cnidaria.C;

public sealed class LirOptions
{
    public static LirOptions Default { get; } = new LirOptions();

    public bool KeepNops { get; }
    public bool EmitValueNumberComments { get; }
    public bool PreserveUnreachableBlocks { get; }

    public LirOptions(
        bool keepNops = false,
        bool emitValueNumberComments = true,
        bool preserveUnreachableBlocks = false)
    {
        KeepNops = keepNops;
        EmitValueNumberComments = emitValueNumberComments;
        PreserveUnreachableBlocks = preserveUnreachableBlocks;
    }
}

public enum LirRegisterClass : byte
{
    Void,
    General,
    Floating,
    Vector,
    Address,
    Aggregate,
    Memory,
    Unknown,
}

public enum LirOperandKind : byte
{
    None,
    Register,
    Immediate,
    Symbol,
    StackSlot,
    Address,
    Label,
    Undefined,
    Void,
    Segments,
}

public enum LirAddressKind : byte
{
    StackSlot,
    Symbol,
    Indirect,
    Element,
    Field,
}

public enum LirInstructionKind : ushort
{
    Nop,
    Parameter,
    Copy,
    ParallelCopy,
    Constant,
    Zero,
    Unary,
    Binary,
    Convert,
    Cast,
    Select,
    AddressOf,
    Load,
    Store,
    ZeroMemory,
    Call,
    VaStart,
    VaArg,
    StackAllocate,
    StackSave,
    StackRestore,
    InlineAssembly,
    Jump,
    Branch,
    Switch,
    Return,
    Unreachable,
    ReturnBuffer,
    Vector,
    // Operand 0 is the address, each further operand a label the jump may land on
    IndirectJump,
    // Starts a block the unwinder jumps to and takes the exception from the return register
    LandingPad,
    // Works on the object at the address, the operands are the expected value of a compare-exchange and then the new or second one
    Atomic,
    // Operands are both factors and then the addend, the tree code tells which of the product and the addend is negated
    MultiplyAdd,
}

/// <summary>What an <see cref="LirInstructionKind.Atomic"/> instruction does and which accesses around it stay in place</summary>
public readonly record struct LirAtomic(AtomicOperation Operation, MemoryOrder Order)
{
    public bool IsAcquire => Order is not (MemoryOrder.Relaxed or MemoryOrder.Release);
    public bool IsRelease => Order is MemoryOrder.Release or MemoryOrder.AcquireRelease or MemoryOrder.SequentiallyConsistent;
}

public enum LirProblemKind : byte
{
    MissingTarget,
    UnsupportedNode,
    InvalidAddress,
    PromotedAddressTakenValue,
}

public sealed class LirModule
{
    public SemanticModel SemanticModel { get; }
    public GimpleTree InputGimpleTree { get; }
    public GimplePipelineResult Gimple { get; }
    public ImmutableArray<LirGlobal> Globals { get; }
    public ImmutableArray<LirFunction> Functions { get; }
    public ImmutableArray<LirProblem> Problems { get; }

    private LirModule(
        GimplePipelineResult gimple,
        ImmutableArray<LirGlobal> globals,
        ImmutableArray<LirFunction> functions,
        ImmutableArray<LirProblem> problems)
    {
        Gimple = gimple ?? throw new ArgumentNullException(nameof(gimple));
        InputGimpleTree = gimple.InputTree;
        SemanticModel = gimple.SemanticModel;
        Globals = globals.IsDefault ? ImmutableArray<LirGlobal>.Empty : globals;
        Functions = functions.IsDefault ? ImmutableArray<LirFunction>.Empty : functions;
        Problems = problems.IsDefault ? ImmutableArray<LirProblem>.Empty : problems;
    }

    public static LirModule Lower(SemanticModel semanticModel, GimplePipelineOptions? gimpleOptions = null, LirOptions? options = null)
    {
        if (semanticModel is null)
            throw new ArgumentNullException(nameof(semanticModel));

        return Lower(GimplePipeline.Run(semanticModel, gimpleOptions), options);
    }

    public static LirModule Lower(GimpleTree gimpleTree, GimplePipelineOptions? gimpleOptions = null, LirOptions? options = null)
    {
        if (gimpleTree is null)
            throw new ArgumentNullException(nameof(gimpleTree));

        return Lower(GimplePipeline.Run(gimpleTree, gimpleOptions), options);
    }

    public static LirModule Lower(ControlFlowGraph controlFlowGraph, GimplePipelineOptions? gimpleOptions = null, LirOptions? options = null)
    {
        if (controlFlowGraph is null)
            throw new ArgumentNullException(nameof(controlFlowGraph));

        return Lower(GimplePipeline.Run(controlFlowGraph, gimpleOptions), options);
    }

    public static LirModule Lower(GimplePipelineResult gimple, LirOptions? options = null)
    {
        if (gimple is null)
            throw new ArgumentNullException(nameof(gimple));

        options ??= LirOptions.Default;
        var globals = ImmutableArray.CreateBuilder<LirGlobal>();
        var functions = ImmutableArray.CreateBuilder<LirFunction>();
        var problems = ImmutableArray.CreateBuilder<LirProblem>();

        foreach (var member in gimple.InputTree.Members)
        {
            if (member is not GimpleGlobalDeclaration global)
                continue;

            foreach (var declaration in global.Declarators)
            {
                if (declaration.StorageClass == StorageClass.Typedef ||
                    declaration.Symbol is TypeAliasSymbol ||
                    declaration.Symbol is FunctionSymbol ||
                    declaration.Type.Type is FunctionType)
                {
                    continue;
                }
                globals.Add(new LirGlobal(declaration.Symbol, declaration.Type, declaration.StorageClass, declaration.Initializer));
            }
        }

        var dataLabelAddresses = new Dictionary<FunctionSymbol, ImmutableArray<GimpleLabelAddress>.Builder>();
        foreach (LirGlobal global in globals)
        {
            if (global.Initializer is null)
                continue;
            foreach (GimpleLabelAddress address in GimpleLabelAddress.In(global.Initializer))
            {
                if (address.Function is null)
                    continue;
                if (!dataLabelAddresses.TryGetValue(address.Function, out ImmutableArray<GimpleLabelAddress>.Builder? builder))
                    dataLabelAddresses.Add(address.Function, builder = ImmutableArray.CreateBuilder<GimpleLabelAddress>());
                builder.Add(address);
            }
        }

        foreach (var function in gimple.Functions)
        {
            gimple.SemanticModel.Compilation.Options.CancellationToken.ThrowIfCancellationRequested();
            ImmutableArray<GimpleLabelAddress> labelAddresses = function.Symbol is not null && dataLabelAddresses.TryGetValue(function.Symbol, out ImmutableArray<GimpleLabelAddress>.Builder? addresses) ? addresses.ToImmutable() : default;
            LirFunctionBuilder.LoweredLirFunction lowered = LirFunctionBuilder.Lower(function, options, gimple.SemanticModel.Compilation.Options.Target, labelAddresses);
            functions.Add(lowered.Function);
            problems.AddRange(lowered.Problems);
        }

        foreach (var gimpleProblem in gimple.Problems)
            problems.Add(new LirProblem(LirProblemKind.UnsupportedNode, gimpleProblem.Block, null, gimpleProblem.Message));

        return new LirModule(gimple, globals.ToImmutable(), functions.ToImmutable(), problems.ToImmutable());
    }

    public override string ToString()
        => LirPrinter.Print(this);
}

public sealed class LirGlobal
{
    public Symbol? Symbol { get; }
    public QualifiedType Type { get; }
    public StorageClass StorageClass { get; }
    public GimpleInitializer? Initializer { get; }

    public LirGlobal(Symbol? symbol, QualifiedType type, StorageClass storageClass, GimpleInitializer? initializer)
    {
        Symbol = symbol;
        Type = GimpleTypeHelpers.Normalize(type);
        StorageClass = storageClass;
        Initializer = initializer;
    }
}

public sealed class LirFunction
{
    public GimpleFunctionAnnotations GimpleFunctionAnnotations { get; }
    public FunctionSymbol? Symbol => GimpleFunctionAnnotations.Symbol;
    public LirBlock Entry { get; }
    public ImmutableArray<LirVirtualRegister> VirtualRegisters { get; }
    public ImmutableArray<LirStackSlot> StackSlots { get; }
    public ImmutableArray<LirBlock> Blocks { get; }
    /// <summary>Index of the first of the blocks that cannot return, which go behind the epilogue</summary>
    public int ColdBlockStart { get; }
    /// <summary>The block each label address of the function names, from its code and from static initializers alike</summary>
    public ImmutableArray<LirLabelSymbol> LabelAddresses { get; }
    public ImmutableArray<LirProblem> Problems { get; }

    internal LirFunction(
        GimpleFunctionAnnotations gimpleFunction,
        LirBlock entry,
        ImmutableArray<LirVirtualRegister> virtualRegisters,
        ImmutableArray<LirStackSlot> stackSlots,
        ImmutableArray<LirBlock> blocks,
        int coldBlockStart,
        ImmutableArray<LirLabelSymbol> labelAddresses,
        ImmutableArray<LirProblem> problems)
    {
        GimpleFunctionAnnotations = gimpleFunction ?? throw new ArgumentNullException(nameof(gimpleFunction));
        Entry = entry ?? throw new ArgumentNullException(nameof(entry));
        VirtualRegisters = virtualRegisters.IsDefault ? ImmutableArray<LirVirtualRegister>.Empty : virtualRegisters;
        StackSlots = stackSlots.IsDefault ? ImmutableArray<LirStackSlot>.Empty : stackSlots;
        Blocks = blocks.IsDefault ? ImmutableArray<LirBlock>.Empty : blocks;
        ColdBlockStart = coldBlockStart;
        LabelAddresses = labelAddresses.IsDefault ? ImmutableArray<LirLabelSymbol>.Empty : labelAddresses;
        Problems = problems.IsDefault ? ImmutableArray<LirProblem>.Empty : problems;
    }

    public override string ToString()
        => LirPrinter.Print(this);
}

/// <summary>The address of the block a label address names, which stands as a symbol wherever a function address may</summary>
/// <remarks>Label is the landing label of the address, the key static initializers name it by</remarks>
public sealed class LirLabelSymbol : Symbol
{
    public override SymbolKind Kind => SymbolKind.Label;
    public override string Name { get; }
    public GimpleLabel Label { get; }
    public LirBlock Block { get; }

    internal LirLabelSymbol(GimpleLabel label, LirBlock block)
    {
        Label = label;
        Block = block;
        Name = "&&" + label.Name;
    }
}

public sealed class LirBlock
{
    private ImmutableArray<LirInstruction> _instructions;

    public int Ordinal { get; }
    public string Name { get; }
    public ControlFlowBlock? SourceBlock { get; }
    public bool IsEdgeSplit { get; }
    /// <summary>Gets the landing pad of the one call in this block that has one</summary>
    public LirBlock? UnwindTarget { get; internal set; }
    public bool IsLandingPad => _instructions.Length != 0 && _instructions[0].Kind == LirInstructionKind.LandingPad;
    public ImmutableArray<LirInstruction> Instructions => _instructions;

    internal LirBlock(int ordinal, string name, ControlFlowBlock? sourceBlock, bool isEdgeSplit)
    {
        if (ordinal < 0)
            throw new ArgumentOutOfRangeException(nameof(ordinal));

        Ordinal = ordinal;
        Name = string.IsNullOrWhiteSpace(name)
            ? "bb" + ordinal.ToString(CultureInfo.InvariantCulture)
            : name;
        SourceBlock = sourceBlock;
        IsEdgeSplit = isEdgeSplit;
        _instructions = ImmutableArray<LirInstruction>.Empty;
    }

    internal void SetInstructions(ImmutableArray<LirInstruction> instructions)
        => _instructions = instructions.IsDefault ? ImmutableArray<LirInstruction>.Empty : instructions;

    public override string ToString() => Name;
}

public sealed class LirVirtualRegister
{
    public int Ordinal { get; }
    public string Name { get; }
    public QualifiedType Type { get; }
    public LirRegisterClass RegisterClass { get; }
    public GimpleName? SourceName { get; }
    public ValueNumber? ValueNumber { get; }
    public MachineRegister FixedRegister { get; }
    public bool HasFixedRegister => FixedRegister != MachineRegister.Invalid;
    public bool IsCompilerTemporary => SourceName is null;
    /// <summary>The frame slot this register's storage is, when it shares one with a named object</summary>
    public LirStackSlot? HomeSlot { get; internal set; }

    internal LirVirtualRegister(int ordinal, QualifiedType type, LirRegisterClass registerClass, GimpleName? sourceName, ValueNumber? valueNumber, MachineRegister fixedRegister)
    {
        if (ordinal < 0)
            throw new ArgumentOutOfRangeException(nameof(ordinal));

        Ordinal = ordinal;
        Type = GimpleTypeHelpers.Normalize(type);
        RegisterClass = registerClass;
        SourceName = sourceName;
        ValueNumber = valueNumber;
        FixedRegister = fixedRegister;
        Name = "%v" + ordinal.ToString(CultureInfo.InvariantCulture);
    }

    public override string ToString() => Name;
}

public sealed class LirStackSlot
{
    public int Ordinal { get; }
    public string Name { get; }
    public QualifiedType Type { get; }
    public int Size { get; }
    public int Alignment { get; }
    public Symbol? Symbol { get; }
    public GimpleTemporaryValue? Temporary { get; }
    public bool IsParameter { get; }
    public StorageClass StorageClass { get; }

    internal LirStackSlot(
        int ordinal,
        string name,
        QualifiedType type,
        int size,
        int alignment,
        Symbol? symbol,
        GimpleTemporaryValue? temporary,
        bool isParameter,
        StorageClass storageClass)
    {
        if (ordinal < 0)
            throw new ArgumentOutOfRangeException(nameof(ordinal));

        Ordinal = ordinal;
        Name = string.IsNullOrWhiteSpace(name)
            ? "slot" + ordinal.ToString(CultureInfo.InvariantCulture)
            : name;
        Type = GimpleTypeHelpers.Normalize(type);
        Size = size < 0 ? 0 : size;
        Alignment = alignment <= 0 ? 1 : alignment;
        Symbol = symbol;
        Temporary = temporary;
        IsParameter = isParameter;
        StorageClass = storageClass;
    }

    public override string ToString()
        => "slot" + Ordinal.ToString(CultureInfo.InvariantCulture);
}

public sealed class LirAddress
{
    public LirAddressKind Kind { get; }
    public QualifiedType ElementType { get; }
    public LirStackSlot? StackSlot { get; }
    public Symbol? Symbol { get; }
    public LirOperand? BaseOperand { get; }
    public LirAddress? BaseAddress { get; }
    public LirOperand? Index { get; }
    public int Scale { get; }
    public int Displacement { get; }
    public FieldSymbol? Field { get; }

    private LirAddress(
        LirAddressKind kind,
        QualifiedType elementType,
        LirStackSlot? stackSlot,
        Symbol? symbol,
        LirOperand? baseOperand,
        LirAddress? baseAddress,
        LirOperand? index,
        int scale,
        int displacement,
        FieldSymbol? field)
    {
        Kind = kind;
        ElementType = GimpleTypeHelpers.Normalize(elementType);
        StackSlot = stackSlot;
        Symbol = symbol;
        BaseOperand = baseOperand;
        BaseAddress = baseAddress;
        Index = index;
        Scale = scale;
        Displacement = displacement;
        Field = field;
    }

    public static LirAddress ForStackSlot(LirStackSlot slot)
    {
        if (slot is null)
            throw new ArgumentNullException(nameof(slot));

        return new LirAddress(LirAddressKind.StackSlot, slot.Type, slot, symbol: null, baseOperand: null, baseAddress: null, index: null, scale: 1, displacement: 0, field: null);
    }

    public static LirAddress ForSymbol(Symbol symbol, QualifiedType type)
    {
        if (symbol is null)
            throw new ArgumentNullException(nameof(symbol));

        return new LirAddress(LirAddressKind.Symbol, type, stackSlot: null, symbol, baseOperand: null, baseAddress: null, index: null, scale: 1, displacement: 0, field: null);
    }

    public static LirAddress Indirect(LirOperand baseOperand, QualifiedType elementType)
    {
        if (baseOperand is null)
            throw new ArgumentNullException(nameof(baseOperand));

        return new LirAddress(LirAddressKind.Indirect, elementType, stackSlot: null, symbol: null, baseOperand, baseAddress: null, index: null, scale: 1, displacement: 0, field: null);
    }

    public static LirAddress Element(LirAddress baseAddress, LirOperand? index, QualifiedType elementType, int scale)
    {
        if (baseAddress is null)
            throw new ArgumentNullException(nameof(baseAddress));

        return new LirAddress(LirAddressKind.Element, elementType, stackSlot: null, symbol: null, baseOperand: null, baseAddress, index, scale <= 0 ? 1 : scale, displacement: 0, field: null);
    }

    public static LirAddress ForField(LirAddress baseAddress, FieldSymbol? field, QualifiedType fieldType, int displacement)
    {
        if (baseAddress is null)
            throw new ArgumentNullException(nameof(baseAddress));

        return new LirAddress(LirAddressKind.Field, fieldType, stackSlot: null, symbol: null, baseOperand: null, baseAddress, index: null, scale: 1, displacement, field);
    }
}

public sealed class LirOperand
{
    public static LirOperand None { get; } = new LirOperand(LirOperandKind.None, new QualifiedType(TypeCatalog.Instance.Void), null, null, null, null, null, null, null);
    public static LirOperand Void { get; } = new LirOperand(LirOperandKind.Void, new QualifiedType(TypeCatalog.Instance.Void), null, null, null, null, null, null, null);

    public LirOperandKind Kind { get; }
    public QualifiedType Type { get; }
    public LirVirtualRegister? Register { get; }
    public object? Immediate { get; }
    public Symbol? Symbol { get; }
    public LirStackSlot? StackSlot { get; }
    public LirAddress? Address { get; }
    public LirBlock? Label { get; }
    public GimpleName? UndefinedName { get; }
    public ImmutableArray<LirOperand> Parts { get; }

    private LirOperand(
        LirOperandKind kind,
        QualifiedType type,
        LirVirtualRegister? register,
        object? immediate,
        Symbol? symbol,
        LirStackSlot? stackSlot,
        LirAddress? address,
        LirBlock? label,
        GimpleName? undefinedName,
        ImmutableArray<LirOperand> parts = default)
    {
        Kind = kind;
        Type = GimpleTypeHelpers.Normalize(type);
        Register = register;
        Immediate = immediate;
        Symbol = symbol;
        StackSlot = stackSlot;
        Address = address;
        Label = label;
        UndefinedName = undefinedName;
        Parts = parts.IsDefault ? ImmutableArray<LirOperand>.Empty : parts;
    }

    public static LirOperand ForSegments(QualifiedType type, ImmutableArray<LirOperand> parts)
        => new LirOperand(LirOperandKind.Segments, type, null, null, null, null, null, null, null, parts);

    public static LirOperand ForRegister(LirVirtualRegister register)
    {
        if (register is null)
            throw new ArgumentNullException(nameof(register));

        return new LirOperand(LirOperandKind.Register, register.Type, register, null, null, null, null, null, null);
    }

    public static LirOperand ImmediateValue(object? value, QualifiedType type)
        => new LirOperand(LirOperandKind.Immediate, type, null, value, null, null, null, null, null);

    public static LirOperand ForSymbol(Symbol symbol, QualifiedType type)
    {
        if (symbol is null)
            throw new ArgumentNullException(nameof(symbol));

        return new LirOperand(LirOperandKind.Symbol, type, null, null, symbol, null, null, null, null);
    }

    public static LirOperand ForStackSlot(LirStackSlot slot)
    {
        if (slot is null)
            throw new ArgumentNullException(nameof(slot));

        return new LirOperand(LirOperandKind.StackSlot, slot.Type, null, null, null, slot, null, null, null);
    }

    public static LirOperand ForAddress(LirAddress address)
    {
        if (address is null)
            throw new ArgumentNullException(nameof(address));

        return new LirOperand(LirOperandKind.Address, new QualifiedType(TypeCatalog.Instance.PointerTo(address.ElementType)), null, null, null, null, address, null, null);
    }

    /// <summary>Names the object an address locates rather than the address itself</summary>
    public static LirOperand ForObjectAt(LirAddress address)
    {
        if (address is null)
            throw new ArgumentNullException(nameof(address));

        return new LirOperand(LirOperandKind.Address, address.ElementType, null, null, null, null, address, null, null);
    }

    public static LirOperand ForLabel(LirBlock block)
    {
        if (block is null)
            throw new ArgumentNullException(nameof(block));

        return new LirOperand(LirOperandKind.Label, new QualifiedType(TypeCatalog.Instance.Void), null, null, null, null, null, block, null);
    }

    public static LirOperand Undefined(GimpleName? name, QualifiedType type)
        => new LirOperand(LirOperandKind.Undefined, type, null, null, null, null, null, null, name);

    public bool ReferencesSameRegister(LirVirtualRegister register)
        => Kind == LirOperandKind.Register && ReferenceEquals(Register, register);
}

public readonly struct LirParallelCopy
{
    public LirVirtualRegister Destination { get; }
    public LirOperand Source { get; }

    public LirParallelCopy(LirVirtualRegister destination, LirOperand source)
    {
        Destination = destination ?? throw new ArgumentNullException(nameof(destination));
        Source = source ?? throw new ArgumentNullException(nameof(source));
    }
}

public readonly struct LirSwitchCase
{
    public LirOperand Value { get; }
    public LirBlock Target { get; }

    public LirSwitchCase(LirOperand value, LirBlock target)
    {
        Value = value ?? throw new ArgumentNullException(nameof(value));
        Target = target ?? throw new ArgumentNullException(nameof(target));
    }
}

/// <summary>Divisors and multipliers that an integer operation can be reduced to shifts for</summary>
public static class LirStrengthReduction
{
    /// <summary>Reports a constant of 2^k, or of -2^k in a signed type, at the width of a four, eight or sixteen byte integer type</summary>
    public static bool TryGetPowerOfTwo(LirOperand constant, QualifiedType type, TargetInfo target, out int shift, out bool negative)
    {
        shift = 0;
        negative = false;
        if (type.Type.Kind is not (TypeKind.Builtin or TypeKind.Enum) || IsFloating(type) || target.SizeOf(type) is not (4 or 8 or 16) ||
            constant.Kind != LirOperandKind.Immediate || constant.Immediate is string || IsFloating(constant.Type))
        {
            return false;
        }

        int bits = target.SizeOf(type) * 8;
        UInt128 magnitude = GetMagnitude(constant, bits, IsSignedInteger(type), out negative);
        if (!UInt128.IsPow2(magnitude))
            return false;
        shift = (int)UInt128.TrailingZeroCount(magnitude);
        // A divisor or factor of one is an identity the folder already handles
        return shift >= 1;
    }

    private static UInt128 GetMagnitude(LirOperand constant, int bits, bool isSigned, out bool negative)
    {
        UInt128 mask = UInt128.MaxValue >> (128 - bits);
        UInt128 value = IntegerConstantEvaluator.Bits128(constant.Immediate) & mask;
        negative = isSigned && value >> (bits - 1) != 0;
        return negative ? unchecked(UInt128.Zero - value) & mask : value;
    }

    /// <summary>A 128-bit divisor of Odd * 2^Shift, where 2^ChunkBits leaves a remainder of one modulo Odd</summary>
    public readonly record struct WideDivisor(ulong Odd, int Shift, int ChunkBits, UInt128 Inverse, bool IsNegative);

    /// <summary>Reports a divisor whose remainder follows from the sum of the dividend's chunks, which has to fit in one word</summary>
    public static bool TryGetWideDivisor(LirOperand constant, out WideDivisor divisor)
    {
        divisor = default;
        if (constant.Kind != LirOperandKind.Immediate || constant.Immediate is string || IsFloating(constant.Type))
            return false;
        UInt128 magnitude = GetMagnitude(constant, bits: 128, IsSignedInteger(constant.Type), out bool negative);
        if (magnitude <= 1 || magnitude > long.MaxValue || UInt128.IsPow2(magnitude))
            return false;

        int shift = (int)UInt128.TrailingZeroCount(magnitude);
        ulong odd = (ulong)(magnitude >> shift);
        int chunkBits = 0;
        ulong residue = 1;
        for (int bits = 1; bits <= 64; bits++)
        {
            residue = residue * 2 % odd;
            // Three chunks of 63 bits can overflow a word, while two of 64 leave a single carry
            if (residue == 1 && bits != 63)
                chunkBits = bits;
        }
        if (chunkBits == 0)
            return false;

        // An odd number inverts itself modulo 8, and each step doubles the number of correct bits
        UInt128 inverse = odd;
        for (int bits = 3; bits < 128; bits *= 2)
            inverse = unchecked(inverse * (2 - odd * inverse));
        divisor = new WideDivisor(odd, shift, chunkBits, inverse, negative);
        return true;
    }

    /// <summary>Reports a constant multiplier of any value, normalized to the operation's width</summary>
    public static bool TryGetConstantFactor(LirInstruction instruction, TargetInfo target, out long factor)
    {
        factor = 0;
        if (instruction is null || target is null || instruction.Operator != "*")
            return false;
        if (!TryGetOperationShape(instruction, target, out var bits, out var isSigned))
            return false;
        return TryGetIntegerConstant(instruction.Operands[1], bits, isSigned, out factor);
    }

    /// <summary>The reciprocal a division by a constant multiplies by instead</summary>
    public readonly struct MagicDivisor
    {
        public MagicDivisor(long multiplier, int shift, bool addDividend, bool subtractDividend, bool negateQuotient)
        {
            Multiplier = multiplier;
            Shift = shift;
            AddDividend = addDividend;
            SubtractDividend = subtractDividend;
            NegateQuotient = negateQuotient;
        }

        public long Multiplier { get; }
        public int Shift { get; }
        public bool AddDividend { get; }
        public bool SubtractDividend { get; }
        public bool NegateQuotient { get; }
    }

    /// <summary>Reports the reciprocal that replaces a division by this instruction's constant divisor</summary>
    public static bool TryGetMagicDivisor(LirInstruction instruction, TargetInfo target, out MagicDivisor magic)
    {
        magic = default;
        if (instruction is null || target is null)
            return false;
        if (instruction.Operator is not "/" and not "%")
            return false;
        if (!TryGetOperationShape(instruction, target, out var bits, out var isSigned))
            return false;
        if (bits is not (32 or 64))
            return false;
        return TryGetIntegerConstant(instruction.Operands[1], bits, isSigned, out var divisor) &&
            TryGetMagicDivisor(divisor, bits, isSigned, out magic);
    }

    /// <summary>Reports whether these two neighbours divide the same operands the two ways round</summary>
    public static bool IsDivideRemainderPair(LirInstruction first, LirInstruction second)
    {
        if (first is null || second is null)
            return false;
        if (first.Kind != LirInstructionKind.Binary || second.Kind != LirInstructionKind.Binary)
            return false;
        if (first.Result is null || second.Result is null)
            return false;
        if (!(first.Operator == "/" && second.Operator == "%") &&
            !(first.Operator == "%" && second.Operator == "/"))
            return false;
        return SameOperands(first, second);
    }

    /// <summary>Reports whether these two neighbours are the high and the low half of one product</summary>
    public static bool IsWideningMultiplyPair(LirInstruction first, LirInstruction second)
        => first.Kind == LirInstructionKind.Binary && second.Kind == LirInstructionKind.Binary &&
           first.Operator == "h*" && second.Operator == "*" &&
           first.Result is not null && second.Result is not null && SameOperands(first, second);

    private static bool SameOperands(LirInstruction first, LirInstruction second)
        => first.Operands.Length == 2 && second.Operands.Length == 2 &&
           SameDivisionOperand(first.Operands[0], second.Operands[0]) &&
           SameDivisionOperand(first.Operands[1], second.Operands[1]);

    private static bool SameDivisionOperand(LirOperand left, LirOperand right)
    {
        if (left.Kind != right.Kind)
            return false;
        // The width the operation runs at follows the operand types, so they have to agree as well
        if (!ReferenceEquals(left.Type.Type, right.Type.Type))
            return false;
        return left.Kind switch
        {
            LirOperandKind.Register => ReferenceEquals(left.Register, right.Register),
            LirOperandKind.Immediate => left.Immediate is not string &&
                right.Immediate is not string &&
                ToInt64(left.Immediate) == ToInt64(right.Immediate),
            _ => false,
        };
    }

    /// <summary>Reports the reciprocal that replaces a division by this divisor at this width</summary>
    public static bool TryGetMagicDivisor(long divisor, int bits, bool isSigned, out MagicDivisor magic)
    {
        magic = default;
        if (bits is not (32 or 64))
            return false;

        // A power of two is already a shift, and 0, 1 and -1 are identities the folder handles
        var magnitude = isSigned && divisor < 0
            ? MaskBits(unchecked(0UL - (ulong)divisor), bits)
            : MaskBits(unchecked((ulong)divisor), bits);
        if (magnitude <= 1 || (magnitude & (magnitude - 1)) == 0)
            return false;

        return isSigned
            ? TryGetSignedMagic(magnitude, divisor < 0, bits, out magic)
            : TryGetUnsignedMagic(magnitude, bits, out magic);
    }

    // Granlund and Montgomery's choice of reciprocal, over the operation's width rather than a machine's
    private static bool TryGetSignedMagic(ulong magnitude, bool negative, int bits, out MagicDivisor magic)
    {
        magic = default;
        var signBit = 1UL << (bits - 1);
        var threshold = signBit + (negative ? 1UL : 0UL);
        var complement = threshold - 1 - threshold % magnitude;
        if (complement == 0)
            return false;

        var quotientLow = signBit / complement;
        var remainderLow = signBit - quotientLow * complement;
        var quotientHigh = signBit / magnitude;
        var remainderHigh = signBit - quotientHigh * magnitude;

        var power = bits - 1;
        ulong delta;
        do
        {
            power++;
            quotientLow = MaskBits(quotientLow * 2, bits);
            remainderLow *= 2;
            if (remainderLow >= complement)
            {
                quotientLow++;
                remainderLow -= complement;
            }

            quotientHigh = MaskBits(quotientHigh * 2, bits);
            remainderHigh *= 2;
            if (remainderHigh >= magnitude)
            {
                quotientHigh++;
                remainderHigh -= magnitude;
            }

            delta = magnitude - remainderHigh;
        }
        while (power < 2 * bits && (quotientLow < delta || (quotientLow == delta && remainderLow == 0)));

        var multiplier = MaskBits(quotientHigh + 1, bits);
        var shift = power - bits;
        if (shift < 0 || shift >= bits)
            return false;

        // A reciprocal that does not fit the signed width is off by exactly the dividend
        var overflowed = (multiplier & signBit) != 0;
        magic = new MagicDivisor(
            NormalizeConstant(unchecked((long)(negative ? MaskBits(0UL - multiplier, bits) : multiplier)), bits, isSigned: true),
            shift,
            addDividend: overflowed && !negative,
            subtractDividend: overflowed && negative,
            negateQuotient: false);
        return true;
    }

    private static bool TryGetUnsignedMagic(ulong magnitude, int bits, out MagicDivisor magic)
    {
        magic = default;
        var signBit = 1UL << (bits - 1);
        var widthMask = MaskBits(ulong.MaxValue, bits);
        var complement = widthMask - MaskBits(0UL - magnitude, bits) % magnitude;

        var quotientLow = signBit / complement;
        var remainderLow = signBit - quotientLow * complement;
        var quotientHigh = (signBit - 1) / magnitude;
        var remainderHigh = signBit - 1 - quotientHigh * magnitude;

        var power = bits - 1;
        var addDividend = false;
        ulong delta;
        do
        {
            power++;
            if (remainderLow >= complement - remainderLow)
            {
                quotientLow = MaskBits(quotientLow * 2 + 1, bits);
                remainderLow = remainderLow * 2 - complement;
            }
            else
            {
                quotientLow = MaskBits(quotientLow * 2, bits);
                remainderLow *= 2;
            }

            if (remainderHigh + 1 >= magnitude - remainderHigh)
            {
                addDividend |= quotientHigh >= signBit - 1;
                quotientHigh = MaskBits(quotientHigh * 2 + 1, bits);
                remainderHigh = remainderHigh * 2 + 1 - magnitude;
            }
            else
            {
                addDividend |= quotientHigh >= signBit;
                quotientHigh = MaskBits(quotientHigh * 2, bits);
                remainderHigh = remainderHigh * 2 + 1;
            }

            delta = magnitude - 1 - remainderHigh;
        }
        while (power < 2 * bits && (quotientLow < delta || (quotientLow == delta && remainderLow == 0)));

        var shift = power - bits;
        // The add form recovers the bit the reciprocal lost, and needs a shift left to spend
        if (addDividend && shift < 1)
            return false;
        if (shift < 0 || shift >= bits)
            return false;

        magic = new MagicDivisor(
            NormalizeConstant(unchecked((long)MaskBits(quotientHigh + 1, bits)), bits, isSigned: false),
            shift,
            addDividend,
            subtractDividend: false,
            negateQuotient: false);
        return true;
    }

    /// <summary>Splits a divisor into the shift and odd inverse that divide an exact multiple of it</summary>
    /// <remarks>A pointer difference is always a whole number of elements, so it needs no real divide</remarks>
    public static void GetExactDivisorFactors(int divisor, int bits, out int shift, out long inverse)
    {
        if (divisor <= 0)
            throw new ArgumentOutOfRangeException(nameof(divisor));

        shift = CountTrailingZeros((ulong)divisor);
        var odd = (ulong)divisor >> shift;
        // Newton iteration doubles the number of correct bits, and an odd seed starts with three
        var reciprocal = odd;
        for (var i = 0; i < 6; i++)
            reciprocal = unchecked(reciprocal * (2UL - odd * reciprocal));
        inverse = NormalizeConstant(unchecked((long)reciprocal), bits, isSigned: true);
    }

    /// <summary>Sign or zero extends a constant of the given width to the whole 64 bit domain</summary>
    public static long NormalizeConstant(long value, int bits, bool isSigned)
    {
        if (bits >= 64)
            return value;
        var mask = (1UL << bits) - 1;
        var raw = unchecked((ulong)value) & mask;
        if (isSigned && (raw & (1UL << (bits - 1))) != 0)
            raw |= ~mask;
        return unchecked((long)raw);
    }

    // The operation has to run in one machine register: wider is a software sequence over pairs
    private static bool TryGetOperationShape(LirInstruction instruction, TargetInfo target, out int bits, out bool isSigned)
    {
        bits = 0;
        isSigned = false;
        if (instruction.Kind != LirInstructionKind.Binary || instruction.Operands.Length != 2 || instruction.Result is null)
            return false;

        var type = instruction.Operands[0].Type;
        if (type.Type.Kind is not (TypeKind.Builtin or TypeKind.Enum) || IsFloating(type))
            return false;

        var size = Math.Max(1, target.SizeOf(type));
        if (size < 4 || size > Math.Max(1, target.RegisterSize))
            return false;

        bits = size * 8;
        isSigned = IsSignedInteger(type);
        return true;
    }

    private static bool TryGetIntegerConstant(LirOperand operand, int bits, bool isSigned, out long value)
    {
        value = 0;
        if (operand.Kind != LirOperandKind.Immediate || operand.Immediate is string || IsFloating(operand.Type))
            return false;
        value = NormalizeConstant(ToInt64(operand.Immediate), bits, isSigned);
        return true;
    }

    private static bool IsSignedInteger(QualifiedType type)
    {
        if (type.Type is EnumType)
            return true;
        return type.Type is BuiltinType builtin && builtin.BuiltinKind is BuiltinTypeKind.SignedChar or BuiltinTypeKind.Short
            or BuiltinTypeKind.Int or BuiltinTypeKind.Long or BuiltinTypeKind.LongLong or BuiltinTypeKind.Int128;
    }

    private static bool IsFloating(QualifiedType type)
        => type.Type is BuiltinType builtin && builtin.BuiltinKind is BuiltinTypeKind.Float or BuiltinTypeKind.Double or BuiltinTypeKind.LongDouble;

    private static long ToInt64(object? value)
        => value switch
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
            ulong u => unchecked((long)u),
            char c => c,
            _ => Convert.ToInt64(value, CultureInfo.InvariantCulture),
        };

    private static ulong MaskBits(ulong value, int bits)
        => bits >= 64 ? value : value & ((1UL << bits) - 1);

    private static int CountTrailingZeros(ulong value)
    {
        var count = 0;
        while ((value & 1) == 0)
        {
            value >>= 1;
            count++;
        }
        return count;
    }
}

/// <summary>A switch lowered to one indexed branch through a table of block labels</summary>
public readonly struct LirJumpTablePlan
{
    /// <summary>The case value the first table entry stands for; the index is the selector minus this</summary>
    public long Minimum { get; }
    /// <summary>One entry per value in the covered range, gaps filled with the default block</summary>
    public ImmutableArray<LirBlock> Targets { get; }

    internal LirJumpTablePlan(long minimum, ImmutableArray<LirBlock> targets)
    {
        Minimum = minimum;
        Targets = targets;
    }
}

public static class LirJumpTable
{
    // A handful of compares predicts better than an indirect branch, so the table has to earn its place
    private const int MinimumCaseCount = 5;
    private const int MaximumSpreadRatio = 8;
    // A backstop against a crafted range that passes the ratio test only because the switch is huge
    private const int MaximumEntryCount = 1024;

    // A selector narrower than 4 bytes would leave the bits above it undefined in the index register
    public static bool SupportsSelector(TargetInfo target, int selectorSize)
        => selectorSize >= 4 && selectorSize <= target.PointerSize && target.Architecture != TargetArchitectureKind.Arm32;

    /// <summary>Reports whether a table beats a compare chain, and builds it when it does</summary>
    public static bool TryPlan(
        ImmutableArray<LirSwitchCase> cases,
        IReadOnlyList<long> caseValues,
        LirBlock? defaultTarget,
        int selectorSize,
        bool selectorIsSigned,
        out LirJumpTablePlan plan)
    {
        plan = default;
        if (defaultTarget is null || cases.IsDefaultOrEmpty || caseValues is null || caseValues.Count != cases.Length ||
            !TryGetSpan(caseValues, selectorSize, selectorIsSigned, out long[] normalized, out long minimum, out int entryCount))
            return false;

        var targets = new LirBlock[entryCount];
        var assigned = new bool[entryCount];
        for (var i = 0; i < entryCount; i++)
            targets[i] = defaultTarget;
        foreach (var (value, @case) in normalized.Zip(cases))
        {
            // C forbids duplicate case values; should the tree carry one, the chain would take the first
            var index = (int)(value - minimum);
            if (assigned[index])
                continue;
            assigned[index] = true;
            targets[index] = @case.Target;
        }

        plan = new LirJumpTablePlan(minimum, ImmutableArray.Create(targets));
        return true;
    }

    internal static bool IsDense(IReadOnlyList<long> caseValues, int selectorSize, bool selectorIsSigned)
        => TryGetSpan(caseValues, selectorSize, selectorIsSigned, out _, out _, out _);

    private static bool TryGetSpan(IReadOnlyList<long> caseValues, int selectorSize, bool selectorIsSigned,
        out long[] normalized, out long minimum, out int entryCount)
    {
        normalized = [];
        minimum = 0;
        entryCount = 0;
        if (caseValues.Count < MinimumCaseCount || selectorSize <= 0 || selectorSize > 8)
            return false;

        normalized = LirSwitchLowering.Normalize(caseValues, selectorSize, selectorIsSigned, out minimum, out long maximum);
        // Unsigned so that a range spanning the whole selector width fails the cap instead of overflowing
        var spread = unchecked((ulong)maximum - (ulong)minimum);
        if (spread >= MaximumEntryCount)
            return false;

        entryCount = (int)spread + 1;
        return entryCount >= caseValues.Count && entryCount <= (long)caseValues.Count * MaximumSpreadRatio;
    }
}

/// <summary>A switch lowered to a few tests of the bit its selector picks out of one machine word</summary>
internal readonly struct LirBitTestPlan<T>
{
    public long Minimum { get; }
    public ulong Range { get; }
    public ImmutableArray<(T Target, ulong Mask)> Groups { get; }

    internal LirBitTestPlan(long minimum, ulong range, ImmutableArray<(T Target, ulong Mask)> groups)
    {
        Minimum = minimum;
        Range = range;
        Groups = groups;
    }
}

internal static class LirBitTests
{
    private static bool IsBeneficial(int caseCount, int targetCount)
        => targetCount == 1 && caseCount >= 3 || targetCount == 2 && caseCount >= 5 || targetCount == 3 && caseCount >= 6;

    public static bool Fits(TargetInfo target, IReadOnlyList<long> caseValues, int targetCount, int selectorSize, bool selectorIsSigned)
        => TryGetSpan(target, caseValues, targetCount, selectorSize, selectorIsSigned, out _, out _, out _);

    public static bool TryPlan<T>(TargetInfo target, IReadOnlyList<long> caseValues, IReadOnlyList<T> caseTargets, int selectorSize,
        bool selectorIsSigned, out LirBitTestPlan<T> plan)
    {
        plan = default;
        var targets = new List<T>();
        foreach (T caseTarget in caseTargets)
        {
            if (!targets.Contains(caseTarget))
                targets.Add(caseTarget);
        }
        if (!TryGetSpan(target, caseValues, targets.Count, selectorSize, selectorIsSigned, out long[] normalized, out long minimum, out ulong range))
            return false;

        var masks = new ulong[targets.Count];
        var counts = new int[targets.Count];
        for (int i = 0; i < normalized.Length; i++)
        {
            int group = targets.IndexOf(caseTargets[i]);
            masks[group] |= 1UL << (int)(normalized[i] - minimum);
            counts[group]++;
        }

        int[] order = Enumerable.Range(0, targets.Count).OrderByDescending(group => counts[group]).ToArray();
        plan = new LirBitTestPlan<T>(minimum, range, order.Select(group => (targets[group], masks[group])).ToImmutableArray());
        return true;
    }

    private static bool TryGetSpan(TargetInfo target, IReadOnlyList<long> caseValues, int targetCount, int selectorSize, bool selectorIsSigned,
        out long[] normalized, out long minimum, out ulong range)
    {
        normalized = [];
        minimum = 0;
        range = 0;
        int wordBits = target.PointerSize * 8;
        if (target.IsRegisterBytecode || selectorSize <= 0 || selectorSize > target.PointerSize || !IsBeneficial(caseValues.Count, targetCount))
            return false;

        normalized = LirSwitchLowering.Normalize(caseValues, selectorSize, selectorIsSigned, out minimum, out long maximum);
        if (unchecked((ulong)maximum - (ulong)minimum) >= (ulong)wordBits)
            return false;
        if (minimum >= 0 && maximum < wordBits)
            minimum = 0;
        range = unchecked((ulong)maximum - (ulong)minimum);
        return true;
    }
}

internal static class LirSwitchLowering
{
    /// <summary>Reports whether a switch over these cases lowers to anything but a compare a case</summary>
    public static bool AvoidsCompareChain(TargetInfo target, IReadOnlyList<long> caseValues, int targetCount, int selectorSize, bool selectorIsSigned)
        => target.IsRegisterBytecode ||
           LirBitTests.Fits(target, caseValues, targetCount, selectorSize, selectorIsSigned) ||
           LirJumpTable.SupportsSelector(target, selectorSize) && LirJumpTable.IsDense(caseValues, selectorSize, selectorIsSigned);

    public static long[] Normalize(IReadOnlyList<long> caseValues, int selectorSize, bool selectorIsSigned, out long minimum, out long maximum)
    {
        var normalized = new long[caseValues.Count];
        for (int i = 0; i < normalized.Length; i++)
            normalized[i] = Normalize(caseValues[i], selectorSize * 8, selectorIsSigned);

        minimum = normalized.Length == 0 ? 0 : normalized.Min();
        maximum = normalized.Length == 0 ? 0 : normalized.Max();
        return normalized;
    }

    private static long Normalize(long value, int bits, bool signed)
    {
        if (bits >= 64)
            return value;
        var mask = (1UL << bits) - 1;
        var raw = unchecked((ulong)value) & mask;
        if (signed && (raw & (1UL << (bits - 1))) != 0)
            raw |= ~mask;
        return unchecked((long)raw);
    }
}

public sealed class LirInstruction
{
    public int Ordinal { get; }
    public LirInstructionKind Kind { get; }
    public LirVirtualRegister? Result { get; }
    public ImmutableArray<LirOperand> Operands { get; }
    public LirAddress? Address { get; }
    public string Operator { get; }
    /// <summary>Gets the tree code the instruction was selected from</summary>
    public GimpleTreeCode TreeCode { get; }
    public VectorOperation VectorOperation { get; }
    public VectorType? VectorType { get; }
    public LirAtomic Atomic { get; }
    public GimpleConversionKind? ConversionKind { get; }
    public FunctionType? CallSignature { get; }
    public ImmutableArray<LirParallelCopy> ParallelCopies { get; }
    public ImmutableArray<LirSwitchCase> SwitchCases { get; }
    public LirBlock? Target { get; }
    public LirBlock? TrueTarget { get; }
    public LirBlock? FalseTarget { get; }
    public GimpleStatement? SourceStatement { get; }
    public GimpleValue? SourceValue { get; }
    public GimpleStatementAnnotations? SourceInstruction { get; }
    public ValueNumber? ValueNumber { get; }
    public bool IsTerminator => Kind is LirInstructionKind.Jump or LirInstructionKind.Branch or LirInstructionKind.Switch or LirInstructionKind.IndirectJump or
        LirInstructionKind.Return or LirInstructionKind.Unreachable ||
        IsTailCall || (Kind == LirInstructionKind.InlineAssembly && SourceStatement is GimpleAsmStatement assembly && assembly.IsGoto);
    public bool IsTailCall => Kind == LirInstructionKind.Call && Operator == TailCall;
    /// <summary>Gets whether this is a sum of at most a base, a scaled index and a displacement that the target computes in one instruction</summary>
    public bool IsScaledSum => Kind == LirInstructionKind.AddressOf && Operator == ScaledSum;
    /// <summary>Gets whether an exception that leaves this call ends the program</summary>
    public bool TerminatesUnwind => Kind == LirInstructionKind.Call && SourceStatement switch
    {
        GimpleCallStatement call => ReferenceEquals(call.Unwind, GimpleUnwind.Terminate),
        GimpleResumeStatement resume => resume.Terminates,
        _ => false,
    };

    internal LirInstruction(
        int ordinal,
        LirInstructionKind kind,
        LirVirtualRegister? result,
        ImmutableArray<LirOperand> operands,
        LirAddress? address,
        string? op,
        GimpleConversionKind? conversionKind,
        FunctionType? callSignature,
        ImmutableArray<LirParallelCopy> parallelCopies,
        ImmutableArray<LirSwitchCase> switchCases,
        LirBlock? target,
        LirBlock? trueTarget,
        LirBlock? falseTarget,
        GimpleStatement? sourceStatement,
        GimpleValue? sourceValue,
        GimpleStatementAnnotations? sourceInstruction,
        ValueNumber? valueNumber,
        GimpleTreeCode treeCode = GimpleTreeCode.None,
        VectorOperation vectorOperation = default,
        VectorType? vectorType = null,
        LirAtomic atomic = default)
    {
        if (ordinal < 0)
            throw new ArgumentOutOfRangeException(nameof(ordinal));

        Ordinal = ordinal;
        Kind = kind;
        Result = result;
        Operands = operands.IsDefault ? ImmutableArray<LirOperand>.Empty : operands;
        Address = address;
        Operator = op ?? string.Empty;
        TreeCode = treeCode;
        VectorOperation = vectorOperation;
        Atomic = atomic;
        VectorType = vectorType;
        ConversionKind = conversionKind;
        CallSignature = callSignature;
        ParallelCopies = parallelCopies.IsDefault ? ImmutableArray<LirParallelCopy>.Empty : parallelCopies;
        SwitchCases = switchCases.IsDefault ? ImmutableArray<LirSwitchCase>.Empty : switchCases;
        Target = target;
        TrueTarget = trueTarget;
        FalseTarget = falseTarget;
        SourceStatement = sourceStatement;
        SourceValue = sourceValue;
        SourceInstruction = sourceInstruction;
        ValueNumber = valueNumber;
    }

    /// <summary>Marks an aggregate return whose value is already stored through the return buffer</summary>
    public const string BufferReturn = "buffer";

    /// <summary>Marks a call that ends the block: the frame is gone before it, and the callee returns to this function's caller</summary>
    public const string TailCall = "tail";

    /// <summary>Marks an address that is arithmetic of the result's width, its base is zero if only the index and the displacement add up</summary>
    public const string ScaledSum = "sum";

    internal LirInstruction WithResult(LirVirtualRegister result)
        => new LirInstruction(Ordinal, Kind, result, Operands, Address, Operator, ConversionKind, CallSignature,
            ParallelCopies, SwitchCases, Target, TrueTarget, FalseTarget, SourceStatement, SourceValue,
            SourceInstruction, ValueNumber, TreeCode, VectorOperation, VectorType, Atomic);
}

public sealed class LirProblem
{
    public LirProblemKind Kind { get; }
    public ControlFlowBlock? Block { get; }
    public GimpleNode? Node { get; }
    public string Message { get; }

    public LirProblem(LirProblemKind kind, ControlFlowBlock? block, GimpleNode? node, string? message)
    {
        Kind = kind;
        Block = block;
        Node = node;
        Message = message ?? string.Empty;
    }

    public override string ToString() => Message;
}

/// <summary>Names the libgcc routines for the floating formats a target computes in software, softfloat.c defines them under the same conditions</summary>
internal static class SoftFloat
{
    public static bool IsSoftware(TargetInfo target, QualifiedType type)
    {
        if (!GimpleTypes.IsFloating(type))
            return false;

        return target.Architecture switch
        {
            TargetArchitectureKind.RiscV32 or TargetArchitectureKind.RiscV64 => target.SizeOf(type) > RiscVHardwareSize(target),
            TargetArchitectureKind.Arm32 => true,
            _ => false,
        };
    }

    public static bool Involves(TargetInfo target, QualifiedType first, QualifiedType second)
        => IsSoftware(target, first) || IsSoftware(target, second);

    public static bool NeedsRoutine(TargetInfo target, QualifiedType operand, QualifiedType result)
        => Involves(target, operand, result) || ConvertsWideInteger(target, operand, result) || ConvertsWideInteger(target, result, operand);

    public static string? Arithmetic(TargetInfo target, GimpleTreeCode code, QualifiedType type)
    {
        string? operation = code switch
        {
            GimpleTreeCode.PlusExpr => "add",
            GimpleTreeCode.MinusExpr => "sub",
            GimpleTreeCode.MultExpr => "mul",
            GimpleTreeCode.RdivExpr => "div",
            _ => null,
        };
        return operation is null ? null : "__" + operation + Suffix(target, type) + "3";
    }

    public static string? Comparison(TargetInfo target, GimpleTreeCode code, QualifiedType type)
    {
        string? relation = code switch
        {
            GimpleTreeCode.EqExpr => "eq",
            GimpleTreeCode.NeExpr => "ne",
            GimpleTreeCode.LtExpr => "lt",
            GimpleTreeCode.LeExpr => "le",
            GimpleTreeCode.GtExpr => "gt",
            GimpleTreeCode.GeExpr => "ge",
            _ => null,
        };
        return relation is null ? null : "__" + relation + Suffix(target, type) + "2";
    }

    public static string? Conversion(TargetInfo target, QualifiedType source, QualifiedType destination,
        out QualifiedType argument, out QualifiedType result)
    {
        argument = source;
        result = destination;
        bool floatingSource = GimpleTypes.IsFloating(source);
        bool floatingDestination = GimpleTypes.IsFloating(destination);
        if (floatingSource && floatingDestination)
        {
            int sourceSize = target.SizeOf(source);
            int destinationSize = target.SizeOf(destination);
            if (sourceSize == destinationSize)
                return null;
            return sourceSize < destinationSize ? "__extendsfdf2" : "__truncdfsf2";
        }

        if (floatingDestination && GimpleTypes.IsIntegerLike(source))
        {
            bool wide = target.SizeOf(source) > 4;
            bool unsigned = !GimpleTypes.IsSigned(source, target);
            argument = Integer(wide, unsigned);
            return "__float" + (unsigned ? "un" : string.Empty) + (wide ? "di" : "si") + Suffix(target, destination);
        }

        if (floatingSource && GimpleTypes.IsIntegerLike(destination))
        {
            bool wide = target.SizeOf(destination) > 4;
            bool unsigned = !GimpleTypes.IsSigned(destination, target);
            result = Integer(wide, unsigned);
            return "__fix" + (unsigned ? "uns" : string.Empty) + Suffix(target, source) + (wide ? "di" : "si");
        }

        return null;
    }

    // Optimization may still change the operation or the integer type, so a format in use keeps all of its routines
    public static void CollectRoutines(TargetInfo target, GimpleStatement statement, HashSet<string> names)
    {
        switch (statement)
        {
            case GimpleAssignStatement assign when assign.RhsClass is GimpleRhsClass.Unary or GimpleRhsClass.Binary:
                if (WideInteger.Routine(target, assign.Subcode, assign.Operands[0].Type, assign.Lhs.Type) is string wideRoutine)
                    names.Add(wideRoutine);
                AddFormat(target, assign.Lhs.Type, names);
                foreach (GimpleValue operand in assign.Operands)
                    AddFormat(target, operand.Type, names);
                if (assign.RhsClass == GimpleRhsClass.Unary)
                {
                    AddWideConversions(target, assign.Operands[0].Type, assign.Lhs.Type, names);
                    AddWideConversions(target, assign.Lhs.Type, assign.Operands[0].Type, names);
                }
                break;

            case GimpleCondStatement conditional:
                AddFormat(target, conditional.Lhs.Type, names);
                AddFormat(target, conditional.Rhs.Type, names);
                break;
        }
    }

    private static void AddFormat(TargetInfo target, QualifiedType type, HashSet<string> names)
    {
        if (!IsSoftware(target, type))
            return;

        string suffix = Suffix(target, type);
        foreach (string operation in new[] { "add", "sub", "mul", "div" })
            names.Add("__" + operation + suffix + "3");
        foreach (string relation in new[] { "eq", "ne", "lt", "le", "gt", "ge" })
            names.Add("__" + relation + suffix + "2");
        foreach (string integer in new[] { "si", "unsi", "di", "undi" })
            names.Add("__float" + integer + suffix);
        foreach (string integer in new[] { "si", "di" })
        {
            names.Add("__fix" + suffix + integer);
            names.Add("__fixuns" + suffix + integer);
        }
        names.Add("__extendsfdf2");
        names.Add("__truncdfsf2");
    }

    private static void AddWideConversions(TargetInfo target, QualifiedType integer, QualifiedType floating, HashSet<string> names)
    {
        if (!ConvertsWideInteger(target, integer, floating))
            return;

        string suffix = Suffix(target, floating);
        names.Add("__floatdi" + suffix);
        names.Add("__floatundi" + suffix);
        names.Add("__fix" + suffix + "di");
        names.Add("__fixuns" + suffix + "di");
    }

    private static bool ConvertsWideInteger(TargetInfo target, QualifiedType integer, QualifiedType floating)
        => target.IsRiscV && GimpleTypes.IsFloating(floating) && GimpleTypes.IsIntegerLike(integer) && target.SizeOf(integer) > target.RegisterSize;

    private static QualifiedType Integer(bool wide, bool unsigned)
        => TypeCatalog.Instance.Builtin(wide
            ? unsigned ? BuiltinTypeKind.UnsignedLongLong : BuiltinTypeKind.LongLong
            : unsigned ? BuiltinTypeKind.UnsignedInt : BuiltinTypeKind.Int);

    private static string Suffix(TargetInfo target, QualifiedType type)
        => target.SizeOf(type) == 4 ? "sf" : "df";

    private static int RiscVHardwareSize(TargetInfo target)
        => target.HasFeature(TargetArchitectureFeatures.RiscVD) ? 8
            : target.HasFeature(TargetArchitectureFeatures.RiscVF) ? 4
            : 0;
}

internal static class WideInteger
{
    public static string? Routine(TargetInfo target, GimpleTreeCode code, QualifiedType source, QualifiedType destination)
    {
        bool wideSource = GimpleTypes.IsIntegerLike(source) && target.SizeOf(source) == 16;
        bool wideDestination = GimpleTypes.IsIntegerLike(destination) && target.SizeOf(destination) == 16;
        if (code != GimpleTreeCode.ViewConvertExpr && GimpleOperators.IsConversion(code))
        {
            if (wideSource && GimpleTypes.IsFloating(destination))
                return "__float" + (GimpleTypes.IsSigned(source, target) ? "" : "un") + "ti" + (target.SizeOf(destination) == 4 ? "sf" : "df");
            if (wideDestination && GimpleTypes.IsFloating(source))
                return "__fix" + (GimpleTypes.IsSigned(destination, target) ? "" : "uns") + (target.SizeOf(source) == 4 ? "sf" : "df") + "ti";
        }
        if (!wideSource || !wideDestination)
            return null;
        bool signed = GimpleTypes.IsSigned(source, target);
        return code switch
        {
            GimpleTreeCode.MultExpr or GimpleTreeCode.LshiftExpr or GimpleTreeCode.RshiftExpr when HasNativeWords(target) => null,
            GimpleTreeCode.MultExpr => "__multi3",
            GimpleTreeCode.TruncDivExpr or GimpleTreeCode.ExactDivExpr => signed ? "__divti3" : "__udivti3",
            GimpleTreeCode.TruncModExpr => signed ? "__modti3" : "__umodti3",
            GimpleTreeCode.LshiftExpr => "__ashlti3",
            GimpleTreeCode.RshiftExpr => signed ? "__ashrti3" : "__lshrti3",
            _ => null,
        };
    }

    /// <summary>Reports whether an operation that has a routine is better expanded because of its constant operand</summary>
    public static bool ExpandsConstant(TargetInfo target, GimpleTreeCode code, LirOperand right)
        => code switch
        {
            GimpleTreeCode.LshiftExpr or GimpleTreeCode.RshiftExpr => right.Kind == LirOperandKind.Immediate && right.Immediate is not string,
            GimpleTreeCode.TruncDivExpr or GimpleTreeCode.TruncModExpr => HasNativeWords(target) && LirStrengthReduction.TryGetWideDivisor(right, out _),
            _ => false,
        };

    internal static bool HasNativeWords(TargetInfo target)
        => target.RegisterSize == 8 && (target.IsX86 || target.IsArm || target.IsRiscV);
}

internal sealed class LirFunctionBuilder
{
    private const int MaxRotatedLoopHeaderInstructions = 8;
    private const int MaxForwarderSteps = 16;
    private const int MaxLoopValues = 4;
    private const int MaxHoistingLoopAnalysisWork = 100_000;
    private const int MaxSharedSymbolBases = 4;
    private const int MaxComposedLeaves = 16;
    // Both arms then run about four cheap statements, near the issue cost of the branch a well-predicted select replaces
    private const int MaxSpeculatedArmStatements = 2;
    // Two values cover the compare-exchange of a pair, while each further select is another compare and move
    private const int MaxSelectsPerJoin = 2;

    private readonly Dictionary<ControlFlowBlock, SelectPlan?> _selectPlans = new();
    private readonly HashSet<ControlFlowBlock> _absorbedSelectArms = new();
    private readonly HashSet<GimplePhi> _selectedPhis = new();
    private readonly Dictionary<GimpleStatementAnnotations, SelectPlan> _selectProducers = new();
    private readonly Dictionary<(ControlFlowBlock Source, ControlFlowBlock Join), ControlFlowBlock?> _threadedJumps = new();
    private readonly Dictionary<(ControlFlowBlock Source, ControlFlowBlock Join), ImmutableArray<GimplePhi>> _threadedPhis = new();
    private ValueRangeTable? _threadingConstants;
    private readonly Dictionary<LirVirtualRegister, LirVirtualRegister> _widenedIndices = new();
    private readonly Dictionary<(LirVirtualRegister Base, long High), (LirVirtualRegister Register, ControlFlowBlock Block)> _displacedBases = new();
    private readonly Dictionary<(LirVirtualRegister Base, LirVirtualRegister Index, int Scale), (LirVirtualRegister Register, ControlFlowBlock Block)> _indexedBases = new();
    private readonly Dictionary<Symbol, (LirVirtualRegister Register, ControlFlowBlock Block)> _symbolBases = new();
    private readonly HashSet<Symbol> _sharedSymbols = new();
    private readonly Dictionary<ControlFlowBlock, NaturalLoop?> _hoistingLoops = new();
    private readonly Dictionary<ControlFlowBlock, int> _loopDepths = new();
    private readonly Dictionary<LirBlock, bool> _coldBlocks = new();
    private readonly Dictionary<ControlFlowBlock, bool> _followsLandingPad = new();
    private readonly HashSet<ControlFlowBlock> _splitLandingPads = new();
    private bool _hasLandingPads;
    private readonly Dictionary<(NaturalLoop Loop, CType Type, object Value), LirVirtualRegister> _loopConstants = new();
    private readonly Dictionary<NaturalLoop, int> _loopValueCounts = new();
    private readonly HashSet<LirBlock> _preheadersWithValues = new();
    private readonly Dictionary<GimpleStatementAnnotations, GimpleStatementAnnotations> _divisionPartners = new();
    private readonly HashSet<GimpleStatementAnnotations> _answeredDivisions = new();
    private readonly HashSet<object> _sharedAddressKeys = new();
    private readonly Dictionary<GimpleVariableKey, ComposedAggregate> _composedAggregates = new();
    private readonly Dictionary<GimpleStatement, (ComposedAggregate Aggregate, int Leaf)> _composedStores = new();
    private readonly Dictionary<GimpleStatement, ComposedAggregate> _composedZeros = new();
    private readonly Dictionary<GimpleStatement, ComposedAggregate> _composedCopies = new();
    private readonly HashSet<GimpleVariableKey> _inPlaceArguments = new();
    private readonly Dictionary<Symbol, LirVirtualRegister> _indirectParameters = new();
    private readonly Dictionary<Symbol, ImmutableArray<LirVirtualRegister>> _parameterParts = new();
    private readonly Dictionary<GimpleStatement, (ComposedAggregate Parameter, ImmutableArray<LirVirtualRegister> Parts, int Leaf)> _parameterLeafReads = new();
    private readonly Dictionary<string, FunctionSymbol> _softFloatRoutines = new(StringComparer.Ordinal);

    private readonly GimpleFunctionAnnotations _function;
    private readonly ControlFlowFunction _controlFlowFunction;
    private readonly LirOptions _options;
    private readonly TargetInfo _target;
    private readonly bool _splitsWideIntegers;
    private int _wordBytes = 4;
    private readonly Dictionary<LirVirtualRegister, (LirVirtualRegister Low, LirVirtualRegister High)> _wordPairs = new();
    private readonly Dictionary<LirVirtualRegister, LirStackSlot> _wordPairSlots = new();
    private readonly List<LirVirtualRegister> _registers = new();
    private readonly List<LirStackSlot> _stackSlots = new();
    private readonly List<LirBlock> _blocks = new();
    private readonly List<LirProblem> _problems = new();
    private readonly Dictionary<GimpleName, LirVirtualRegister> _registersByName = new();
    private readonly Dictionary<ControlFlowBlock, LirBlock> _blocksByControlFlowBlock = new();
    private readonly Dictionary<Symbol, LirStackSlot> _stackSlotsBySymbol = new();
    private readonly Dictionary<GimpleTemporaryValue, LirStackSlot> _stackSlotsByTemporary = new();
    private readonly Dictionary<Symbol, GimpleVariableDeclaration> _localDeclarationsBySymbol = new();
    private readonly Dictionary<Symbol, GimpleVariable> _promotedSymbols = new();
    private readonly Dictionary<GimpleTemporaryValue, GimpleVariable> _promotedTemporaries = new();
    private readonly Dictionary<(ControlFlowBlock Source, ControlFlowBlock Target), LirBlock> _edgeSplitBlocks = new();
    private readonly Dictionary<(ControlFlowBlock Source, ControlFlowBlock Target), List<LirParallelCopy>> _edgeCopies = new();
    private readonly Dictionary<ControlFlowBlock, List<(LirVirtualRegister Register, LirOperand Value)>> _edgeConstants = new();
    private readonly Dictionary<LirBlock, List<LirInstruction>> _instructions = new();
    private readonly HashSet<GimpleName> _usedGimpleNames = new();
    private readonly Dictionary<GimpleName, FoldedOffset> _foldedPointers = new();
    private readonly Dictionary<GimpleName, FoldedOffset> _foldedIndices = new();
    private readonly Dictionary<GimpleName, LirOperand> _materializedFolds = new();
    private readonly Dictionary<GimpleStatementAnnotations, FusedProduct> _fusedSums = new();
    private readonly Dictionary<GimpleStatementAnnotations, ScaledSum> _scaledSums = new();
    private readonly Dictionary<LirVirtualRegister, LirAddress> _frameAddresses = new();
    private int? _frameLocalBytes;
    private readonly Dictionary<GimpleName, int> _gimpleUseCounts = new();
    private readonly HashSet<ControlFlowBlock> _reachableControlFlowBlocks = new();
    private readonly Dictionary<ControlFlowBlock, GimpleBlockAnnotations> _gimpleBlocksByControlFlowBlock = new();

    private int _nextInstructionOrdinal;
    private GimpleStatementAnnotations? _currentInstruction;
    private LirBlock? _currentBlock;
    private ControlFlowBlock? _currentGimpleBlock;
    private bool _selectPlansSealed;
    private int _coldBlockStart;

    private readonly Dictionary<GimpleLabel, LirLabelSymbol> _labelSymbols = new();
    private readonly ImmutableArray<GimpleLabelAddress> _dataLabelAddresses;

    private LirFunctionBuilder(GimpleFunctionAnnotations function, LirOptions options, TargetInfo target, ImmutableArray<GimpleLabelAddress> dataLabelAddresses)
    {
        _function = function ?? throw new ArgumentNullException(nameof(function));
        _controlFlowFunction = function.ControlFlowFunction;
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _target = target;
        _splitsWideIntegers = target.Architecture is TargetArchitectureKind.I386 or TargetArchitectureKind.Arm32 or TargetArchitectureKind.RiscV32;
        _dataLabelAddresses = dataLabelAddresses.IsDefault ? ImmutableArray<GimpleLabelAddress>.Empty : dataLabelAddresses;
    }

    public static LoweredLirFunction Lower(GimpleFunctionAnnotations function, LirOptions options, TargetInfo? target,
        ImmutableArray<GimpleLabelAddress> dataLabelAddresses = default)
    {
        var builder = new LirFunctionBuilder(function, options, target ?? TargetInfo.Default, dataLabelAddresses);
        return builder.Lower();
    }

    // An address whose landing block was never reached names the labelled block, and failing that the entry, as nothing jumps to it
    private LirLabelSymbol GetLabelSymbol(GimpleLabelAddress address)
    {
        if (_labelSymbols.TryGetValue(address.Label, out LirLabelSymbol? symbol))
            return symbol;

        LirBlock? block = null;
        foreach (GimpleLabel label in new[] { address.Label, address.Body })
        {
            if (block is null && _controlFlowFunction.TryGetBlock(label, out ControlFlowBlock? target) && target is not null)
                _blocksByControlFlowBlock.TryGetValue(target, out block);
        }

        symbol = new LirLabelSymbol(address.Label, block ?? GetBaseBlock(_controlFlowFunction.Entry));
        _labelSymbols.Add(address.Label, symbol);
        return symbol;
    }

    private LirOperand ConstantOperand(GimpleConstantValue constant)
        => constant.Value is GimpleLabelAddress address
            ? LirOperand.ForSymbol(GetLabelSymbol(address), constant.Type)
            : LirOperand.ImmediateValue(constant.Value, constant.Type);

    // Each edge of the jump lands on a block only it enters, so no phi copy ever has to sit on one of them
    private void TranslateIndirectGoto(LirBlock block, GimpleStatementAnnotations instruction, GimpleIndirectGotoStatement indirectGoto)
    {
        ImmutableArray<LirOperand>.Builder operands = ImmutableArray.CreateBuilder<LirOperand>(indirectGoto.Targets.Length + 1);
        operands.Add(TryGetExpression(instruction, 0, out GimpleOperandInfo expression) ? EmitValue(block, expression) : EmitValue(block, indirectGoto.Target));
        foreach (ControlFlowBlock successor in instruction.Block.UniqueSuccessors)
        {
            if (_edgeSplitBlocks.ContainsKey((instruction.Block, successor)))
                throw new InvalidOperationException($"The indirect goto edge to '{successor}' needs copies, which only a block of its own could hold.");
            operands.Add(LirOperand.ForLabel(GetBaseBlock(successor)));
        }

        Emit(block, LirInstructionKind.IndirectJump, null, operands.ToImmutable(), address: null, op: string.Empty, conversionKind: null, callSignature: null,
            parallelCopies: default, switchCases: default, target: null, trueTarget: null, falseTarget: null, sourceStatement: indirectGoto,
            sourceValue: indirectGoto.Target, sourceInstruction: instruction, valueNumber: null);
    }

    private LoweredLirFunction Lower()
    {
        IndexPromotedVariables();
        IndexReachableControlFlowBlocks();
        FindComposedAggregates();
        FindDecomposedParameters();
        ScanLocalDeclarations();
        IndexUsedGimpleNames();
        CreateVirtualRegistersForGimpleNames();
        CreateBaseBlocks();
        CreateParameterStackSlots();
        CreateEdgeSplitBlocksForPhis();
        TranslateBaseBlocks();
        TranslateEdgeSplitBlocks();
        SealBlocks();
        CoalesceCopies();
        LayoutBlocks();

        var entry = _blocksByControlFlowBlock.TryGetValue(_controlFlowFunction.Entry, out var entryBlock)
            ? entryBlock
            : _blocks.First();

        foreach (GimpleLabelAddress address in _dataLabelAddresses)
            _ = GetLabelSymbol(address);

        var function = new LirFunction(
            _function,
            entry,
            _wordPairs.Count == 0 ? _registers.ToImmutableArray() : _registers.Where(register => !_wordPairs.ContainsKey(register)).ToImmutableArray(),
            _stackSlots.ToImmutableArray(),
            _blocks.ToImmutableArray(),
            _coldBlockStart,
            _labelSymbols.Values.ToImmutableArray(),
            _problems.ToImmutableArray());

        return new LoweredLirFunction(function, _problems.ToImmutableArray());
    }

    private void ScanLocalDeclarations()
    {
        var referencedSymbols = new HashSet<Symbol>();
        foreach (var block in _function.Blocks)
        {
            if (_reachableControlFlowBlocks.Count != 0 && !_reachableControlFlowBlocks.Contains(block.ControlFlowBlock))
                continue;

            foreach (var instruction in block.Statements)
            {
                if (instruction.Statement is not GimpleDeclarationStatement)
                    SymbolCollector.Collect(instruction.Statement, referencedSymbols);
            }
        }

        foreach (var block in _function.Blocks)
        {
            if (_reachableControlFlowBlocks.Count != 0 && !_reachableControlFlowBlocks.Contains(block.ControlFlowBlock))
                continue;

            foreach (var instruction in block.Statements)
            {
                if (instruction.Statement is not GimpleDeclarationStatement declarationStatement ||
                    declarationStatement.Symbol is null ||
                    !referencedSymbols.Contains(declarationStatement.Symbol))
                {
                    continue;
                }

                _localDeclarationsBySymbol[declarationStatement.Symbol] = declarationStatement.Declaration;
                if (!_promotedSymbols.ContainsKey(declarationStatement.Symbol) && IsStackAllocatedLocal(declarationStatement.Declaration) &&
                    !_composedAggregates.ContainsKey(GimpleVariableKey.FromSymbol(declarationStatement.Symbol)))
                    _ = GetOrCreateStackSlot(declarationStatement.Declaration);
            }
        }
    }

    private void IndexPromotedVariables()
    {
        foreach (var variable in _function.Variables)
        {
            if (variable.Kind == GimpleVariableKind.Symbol && variable.Symbol is not null && !_promotedSymbols.ContainsKey(variable.Symbol))
                _promotedSymbols.Add(variable.Symbol, variable);
            else if (variable.Kind == GimpleVariableKind.Temporary && variable.Temporary is not null && !_promotedTemporaries.ContainsKey(variable.Temporary))
                _promotedTemporaries.Add(variable.Temporary, variable);
        }
    }

    private void IndexReachableControlFlowBlocks()
    {
        _reachableControlFlowBlocks.Clear();
        _gimpleBlocksByControlFlowBlock.Clear();
        if (_function.Blocks.Length == 0)
            return;

        foreach (var block in _function.Blocks)
        {
            if (!_gimpleBlocksByControlFlowBlock.ContainsKey(block.ControlFlowBlock))
                _gimpleBlocksByControlFlowBlock.Add(block.ControlFlowBlock, block);
        }

        if (!_gimpleBlocksByControlFlowBlock.TryGetValue(_controlFlowFunction.Entry, out var entry))
            entry = _function.Blocks[0];

        var stack = new Stack<GimpleBlockAnnotations>();
        _reachableControlFlowBlocks.Add(entry.ControlFlowBlock);
        stack.Push(entry);

        while (stack.Count != 0)
        {
            var block = stack.Pop();
            foreach (var successor in EnumerateOptimizedSuccessors(block))
            {
                if (successor.IsExit)
                    continue;

                if (!_reachableControlFlowBlocks.Add(successor))
                    continue;

                if (_gimpleBlocksByControlFlowBlock.TryGetValue(successor, out var successorBlock))
                    stack.Push(successorBlock);
            }
        }

        _selectPlansSealed = true;
    }

    private static bool EndsInTailCall(GimpleBlockAnnotations block)
    {
        for (int i = block.Statements.Length - 1; i >= 0; i--)
        {
            switch (block.Statements[i].Statement)
            {
                case GimpleCallStatement call:
                    return call.IsTailCall;
                case GimpleGotoStatement or GimpleReturnStatement or GimpleNopStatement or GimpleDeclarationStatement:
                    continue;
                default:
                    return false;
            }
        }

        return false;
    }

    private IEnumerable<ControlFlowBlock> EnumerateOptimizedSuccessors(GimpleBlockAnnotations block)
    {
        if (EndsInTailCall(block))
            yield break;

        var terminator = block.Statements.Length == 0 ? null : block.Statements[^1].Statement;
        switch (terminator)
        {
            case GimpleGotoStatement gotoStatement:
                if (_controlFlowFunction.TryGetBlock(gotoStatement.Target, out var gotoTarget) && gotoTarget is not null)
                    yield return ThreadedTarget(block.ControlFlowBlock, gotoTarget) ?? gotoTarget;
                yield break;

            case GimpleCondStatement conditional:
                if (GetSelectPlan(block.ControlFlowBlock) is SelectPlan plan)
                {
                    yield return plan.Join;
                    yield break;
                }
                if (_controlFlowFunction.TryGetBlock(conditional.WhenTrue, out var trueTarget) && trueTarget is not null)
                    yield return trueTarget;
                if (_controlFlowFunction.TryGetBlock(conditional.WhenFalse, out var falseTarget) && falseTarget is not null && !ReferenceEquals(falseTarget, trueTarget))
                    yield return falseTarget;
                yield break;

            case GimpleSwitchStatement switchStatement:
                var seen = new HashSet<ControlFlowBlock>();
                foreach (var switchCase in switchStatement.Cases)
                {
                    if (_controlFlowFunction.TryGetBlock(switchCase.Target, out var caseTarget) && caseTarget is not null && seen.Add(caseTarget))
                        yield return caseTarget;
                }

                if (_controlFlowFunction.TryGetBlock(switchStatement.DefaultLabel, out var defaultTarget) && defaultTarget is not null && seen.Add(defaultTarget))
                    yield return defaultTarget;
                yield break;

            case GimpleReturnStatement:
                yield break;
        }

        foreach (var edge in block.ControlFlowBlock.Successors)
        {
            if (!edge.Target.IsExit)
                yield return edge.Target;
        }
    }

    // A jump past a loop header would open a second entry into its loop
    private ControlFlowBlock? ThreadedTarget(ControlFlowBlock source, ControlFlowBlock join)
    {
        if (_threadedJumps.TryGetValue((source, join), out ControlFlowBlock? cached))
            return cached;

        ControlFlowBlock? target = DecideThreadedTarget(source, join);
        _threadedJumps.Add((source, join), target);
        return target;
    }

    private ControlFlowBlock? DecideThreadedTarget(ControlFlowBlock source, ControlFlowBlock join)
    {
        if (ReferenceEquals(source, join) || !_gimpleBlocksByControlFlowBlock.TryGetValue(join, out GimpleBlockAnnotations? block) ||
            block.Phis.Length == 0 || block.Statements.Length == 0 || block.Statements[^1].Statement is not GimpleCondStatement condition ||
            IsLoopHeader(join) || GetSelectPlan(join) is not null)
            return null;
        foreach (GimplePhi phi in block.Phis)
        {
            if (_selectedPhis.Contains(phi))
                return null;
        }
        for (int i = 0; i < block.Statements.Length - 1; i++)
        {
            if (!LaysOutNothing(block.Statements[i].Statement))
                return null;
        }

        if (!TryGetThreadedConstant(block, condition.Lhs, source, out GimpleConstantValue left) ||
            !TryGetThreadedConstant(block, condition.Rhs, source, out GimpleConstantValue right))
            return null;
        _threadingConstants ??= new ValueRangeTable(_target, assertions: null);
        if (_threadingConstants.Evaluate(null, left, condition.Code, right) is not bool taken ||
            !_controlFlowFunction.TryGetBlock(taken ? condition.WhenTrue : condition.WhenFalse, out ControlFlowBlock? target) || target is null ||
            ReferenceEquals(target, join) || IsLoopHeader(target))
            return null;

        return target;
    }

    private bool LaysOutNothing(GimpleStatement statement)
        => statement is GimpleNopStatement ||
           statement is GimpleDeclarationStatement declaration && declaration.Symbol is Symbol symbol && _promotedSymbols.ContainsKey(symbol);

    private bool TryGetThreadedConstant(GimpleBlockAnnotations join, GimpleValue value, ControlFlowBlock source, out GimpleConstantValue constant)
    {
        if (value is GimpleName name)
        {
            foreach (GimplePhi phi in join.Phis)
            {
                if (ReferenceEquals(phi.Result, name))
                {
                    value = FindPhiInput(phi, source) ?? (GimpleValue)name;
                    break;
                }
            }
        }

        switch (value)
        {
            case GimpleConstantValue known:
                constant = known;
                return true;
            case GimpleName input when !input.IsUndefined && _function.ValueNumbering.TryGetConstantValue(input, out object? number):
                constant = new GimpleConstantValue(number, input.Type);
                return true;
            default:
                constant = null!;
                return false;
        }
    }

    private static bool IsLoopHeader(ControlFlowBlock block)
    {
        foreach (ControlFlowBlock predecessor in block.UniquePredecessors)
        {
            if (predecessor.IsReachable && block.Dominates(predecessor))
                return true;
        }

        return false;
    }

    private static bool TryGetSoleStatement(GimpleBlockAnnotations block, out GimpleStatementAnnotations terminator)
    {
        terminator = null!;
        if (block.Statements.Length == 0)
            return false;
        for (var i = 0; i < block.Statements.Length - 1; i++)
        {
            if (block.Statements[i].Statement is not (GimpleDeclarationStatement or GimpleNopStatement))
                return false;
        }

        terminator = block.Statements[^1];
        return true;
    }

    // A branch whose arms only compute the join's phis, from statements cheap and safe enough to run ahead of it
    private sealed class SelectPlan
    {
        public SelectPlan(
            GimpleBlockAnnotations head,
            ImmutableArray<GimpleStatementAnnotations> speculated,
            ControlFlowBlock join,
            ImmutableArray<GimplePhi> phis,
            ControlFlowBlock trueSide,
            ControlFlowBlock falseSide,
            SelectPlan? nested)
        {
            Head = head;
            Speculated = speculated;
            Join = join;
            Phis = phis;
            TrueSide = trueSide;
            FalseSide = falseSide;
            Nested = nested;
        }

        public GimpleBlockAnnotations Head { get; }
        public GimpleStatementAnnotations Condition => Head.Statements[^1];
        public ImmutableArray<GimpleStatementAnnotations> Speculated { get; }
        public ControlFlowBlock Join { get; }
        public ImmutableArray<GimplePhi> Phis { get; }

        public ControlFlowBlock TrueSide { get; }
        public ControlFlowBlock FalseSide { get; }

        public SelectPlan? Nested { get; }

        public bool SpeculatesEarly { get; set; }
    }

    private SelectPlan? GetSelectPlan(ControlFlowBlock head)
    {
        if (_selectPlans.TryGetValue(head, out SelectPlan? plan))
            return plan;
        if (_selectPlansSealed || !_gimpleBlocksByControlFlowBlock.TryGetValue(head, out GimpleBlockAnnotations? block))
            return null;

        plan = PlanSelect(block, allowNested: true);
        _selectPlans.Add(head, plan);
        return plan;
    }

    private SelectPlan? PlanSelect(GimpleBlockAnnotations head, bool allowNested)
    {
        if (!TargetRegisterInfo.HasConditionalSelect(_target) || head.Statements.Length == 0 ||
            head.Statements[^1].Statement is not GimpleCondStatement condition || !IsSelectableCondition(condition) ||
            !_controlFlowFunction.TryGetBlock(condition.WhenTrue, out ControlFlowBlock? whenTrue) || whenTrue is null ||
            !_controlFlowFunction.TryGetBlock(condition.WhenFalse, out ControlFlowBlock? whenFalse) || whenFalse is null ||
            ReferenceEquals(whenTrue, whenFalse) || MayThreadPast(head, condition))
            return null;

        ControlFlowBlock source = head.ControlFlowBlock;
        var trueStatements = new List<GimpleStatementAnnotations>();
        var falseStatements = new List<GimpleStatementAnnotations>();
        ControlFlowBlock? trueJoin = ReadSelectArm(source, whenTrue, trueStatements);
        ControlFlowBlock? falseJoin = ReadSelectArm(source, whenFalse, falseStatements);
        SelectPlan? plan = null;
        SelectPlan? inner = null;
        if (trueJoin is not null && ReferenceEquals(trueJoin, falseJoin))
            plan = CreateSelectPlan(head, [.. trueStatements, .. falseStatements], trueJoin, whenTrue, whenFalse, null);
        else if (ReferenceEquals(trueJoin, whenFalse))
            plan = CreateSelectPlan(head, [.. trueStatements], whenFalse, whenTrue, source, null);
        else if (ReferenceEquals(falseJoin, whenTrue))
            plan = CreateSelectPlan(head, [.. falseStatements], whenTrue, source, whenFalse, null);
        else if (allowNested)
        {
            ImmutableArray<GimpleStatementAnnotations> falseArm = falseJoin is null ? [] : [.. falseStatements];
            ImmutableArray<GimpleStatementAnnotations> trueArm = trueJoin is null ? [] : [.. trueStatements];
            if (TryReadNestedSelectArm(source, whenTrue, falseJoin ?? whenFalse, CountComputing(falseArm), out inner))
                plan = CreateSelectPlan(head, falseArm, falseJoin ?? whenFalse, inner.Join, falseJoin is null ? source : whenFalse, inner);
            else if (TryReadNestedSelectArm(source, whenFalse, trueJoin ?? whenTrue, CountComputing(trueArm), out inner))
                plan = CreateSelectPlan(head, trueArm, trueJoin ?? whenTrue, trueJoin is null ? source : whenTrue, inner.Join, inner);
        }

        if (plan is null)
            return null;

        _selectedPhis.UnionWith(plan.Phis);
        if (!ReferenceEquals(plan.TrueSide, source))
            _absorbedSelectArms.Add(plan.TrueSide);
        if (!ReferenceEquals(plan.FalseSide, source))
            _absorbedSelectArms.Add(plan.FalseSide);
        if (inner is not null)
            _absorbedSelectArms.Add(inner.Head.ControlFlowBlock);
        else if (FindTestedValueProducer(head, condition, plan.Speculated) is GimpleStatementAnnotations producer)
        {
            _selectProducers.Add(producer, plan);
            plan.SpeculatesEarly = true;
        }

        return plan;
    }

    // Jump threading may send an edge past this test straight into an arm, which a select would leave without a block
    private bool MayThreadPast(GimpleBlockAnnotations head, GimpleCondStatement condition)
    {
        if (condition.Code is not (GimpleTreeCode.EqExpr or GimpleTreeCode.NeExpr) || !TryGetSoleStatement(head, out _) ||
            !TryGetExpression(head.Statements[^1], 0, out GimpleOperandInfo left) || left.Name is not GimpleName tested)
            return false;

        foreach (GimplePhi phi in head.Phis)
        {
            if (!ReferenceEquals(phi.Result, tested))
                continue;
            foreach (GimplePhiOperand operand in phi.Operands)
            {
                if (_function.ValueNumbering.TryGetConstantValue(operand, out _))
                    return true;
            }
        }

        return false;
    }

    private SelectPlan? CreateSelectPlan(GimpleBlockAnnotations head, ImmutableArray<GimpleStatementAnnotations> speculated, ControlFlowBlock join,
        ControlFlowBlock trueSide, ControlFlowBlock falseSide, SelectPlan? nested)
    {
        ImmutableArray<ControlFlowBlock> predecessors = join.UniquePredecessors;
        if (predecessors.Length != 2 || !predecessors.Contains(trueSide) || !predecessors.Contains(falseSide) ||
            !_gimpleBlocksByControlFlowBlock.TryGetValue(join, out GimpleBlockAnnotations? block))
            return null;

        ImmutableArray<GimplePhi>.Builder phis = ImmutableArray.CreateBuilder<GimplePhi>();
        foreach (GimplePhi phi in block.Phis)
        {
            if (phi.Variable.Kind == GimpleVariableKind.Memory)
                continue;
            if (phis.Count == MaxSelectsPerJoin || !IsSelectableScalar(phi.Result.Type) ||
                FindPhiInput(phi, trueSide) is not GimpleValue whenTrue || whenTrue is GimpleName trueName && trueName.IsUndefined ||
                FindPhiInput(phi, falseSide) is not GimpleValue whenFalse || whenFalse is GimpleName falseName && falseName.IsUndefined)
                return null;
            phis.Add(phi);
        }

        return phis.Count == 0 ? null : new SelectPlan(head, speculated, join, phis.ToImmutable(), trueSide, falseSide, nested);
    }

    private ControlFlowBlock? ReadSelectArm(ControlFlowBlock head, ControlFlowBlock arm, List<GimpleStatementAnnotations> speculated)
    {
        if (!HasOnlyPredecessor(arm, head) || !_gimpleBlocksByControlFlowBlock.TryGetValue(arm, out GimpleBlockAnnotations? block) ||
            HasValuePhis(block) || block.Statements.Length == 0 || block.Statements[^1].Statement is not GimpleGotoStatement jump ||
            !_controlFlowFunction.TryGetBlock(jump.Target, out ControlFlowBlock? target) || target is null)
            return null;

        var computing = 0;
        for (var i = 0; i < block.Statements.Length - 1; i++)
        {
            GimpleStatementAnnotations statement = block.Statements[i];
            if (statement.Statement is GimpleNopStatement or GimpleDeclarationStatement)
                continue;
            if (!IsSpeculatable(statement) || IsComputing(statement) && ++computing > MaxSpeculatedArmStatements)
                return null;
            speculated.Add(statement);
        }

        return target;
    }

    private bool TryReadNestedSelectArm(ControlFlowBlock head, ControlFlowBlock arm, ControlFlowBlock join, int otherComputing,
        [NotNullWhen(true)] out SelectPlan? inner)
    {
        inner = null;
        if (!HasOnlyPredecessor(arm, head) || !_gimpleBlocksByControlFlowBlock.TryGetValue(arm, out GimpleBlockAnnotations? block) || HasValuePhis(block))
            return false;

        var computing = otherComputing;
        for (var i = 0; i < block.Statements.Length - 1; i++)
        {
            GimpleStatementAnnotations statement = block.Statements[i];
            if (statement.Statement is GimpleNopStatement)
                continue;
            if (!IsSpeculatable(statement))
                return false;
            if (IsComputing(statement))
                computing++;
        }

        if (!_selectPlans.TryGetValue(arm, out SelectPlan? plan))
        {
            plan = PlanSelect(block, allowNested: false);
            if (plan is not null)
                _selectPlans.Add(arm, plan);
        }
        if (plan is null || computing + CountComputing(plan.Speculated) > 2 * MaxSpeculatedArmStatements ||
            !_gimpleBlocksByControlFlowBlock.TryGetValue(plan.Join, out GimpleBlockAnnotations? passing) ||
            !TryGetSoleStatement(passing, out GimpleStatementAnnotations terminator) || terminator.Statement is not GimpleGotoStatement jump ||
            !_controlFlowFunction.TryGetBlock(jump.Target, out ControlFlowBlock? target) || !ReferenceEquals(target, join))
            return false;

        inner = plan;
        return true;
    }

    private static GimpleStatementAnnotations? FindTestedValueProducer(GimpleBlockAnnotations head, GimpleCondStatement condition,
        ImmutableArray<GimpleStatementAnnotations> speculated)
    {
        int index = head.Statements.Length - 2;
        while (index >= 0 && head.Statements[index].Statement is GimpleNopStatement)
            index--;
        if (speculated.Length == 0 || index < 0 || condition.Lhs is not GimpleName tested ||
            head.Statements[index].Statement is not GimpleAssignStatement || (head.Statements[index].Flags & GimpleStatementFlags.ContainsCall) != 0 ||
            head.Statements[index].Definitions.Length != 1 || !ReferenceEquals(head.Statements[index].Definitions[0].Name, tested))
            return null;

        foreach (GimpleStatementAnnotations statement in speculated)
        {
            foreach (GimpleOperandInfo operand in statement.Operands)
            {
                if (ReferenceEquals(operand.Name, tested))
                    return null;
            }
        }

        return head.Statements[index];
    }

    private void EmitSelectRegion(LirBlock block, SelectPlan plan)
    {
        if (plan.Nested is SelectPlan nested)
        {
            for (var i = 0; i < nested.Head.Statements.Length - 1; i++)
                TranslateInstruction(block, nested.Head.Statements[i]);
            EmitSelectRegion(block, nested);
        }
        if (!plan.SpeculatesEarly)
        {
            foreach (GimpleStatementAnnotations statement in plan.Speculated)
                TranslateInstruction(block, statement);
        }

        GimpleStatementAnnotations instruction = plan.Condition;
        var conditional = (GimpleCondStatement)instruction.Statement;
        _currentInstruction = instruction;
        LirOperand left = FindClampedValue(plan) is GimpleName clamped ? EmitValue(block, clamped)
            : TryGetExpression(instruction, 0, out GimpleOperandInfo leftExpression) ? EmitValue(block, leftExpression) : EmitValue(block, conditional.Lhs);
        LirOperand right = TryGetExpression(instruction, 1, out GimpleOperandInfo rightExpression) ? EmitValue(block, rightExpression) : EmitValue(block, conditional.Rhs);
        foreach (GimplePhi phi in plan.Phis)
        {
            if (!IsGimpleNameUsed(phi.Result))
                continue;
            _function.ValueNumbering.TryGetValueNumber(phi.Result, out ValueNumber? valueNumber);
            ImmutableArray<LirOperand> operands = ImmutableArray.Create(left, right,
                SelectInput(block, RequirePhiInput(phi, plan.TrueSide)), SelectInput(block, RequirePhiInput(phi, plan.FalseSide)));
            Emit(block, LirInstructionKind.Select, GetRegister(phi.Result), operands, address: null, op: GimpleOperators.Spelling(conditional.Code),
                conversionKind: null, callSignature: null, parallelCopies: default, switchCases: default, target: null, trueTarget: null,
                falseTarget: null, sourceStatement: conditional, sourceValue: conditional.Lhs, sourceInstruction: instruction,
                valueNumber: valueNumber, treeCode: conditional.Code);
        }
    }

    private LirOperand SelectInput(LirBlock block, GimpleValue input)
        => TryGetSelectConstant(input, out object? value) ? LirOperand.ImmediateValue(value, input.Type) : EmitValue(block, input);

    private bool TryGetSelectConstant(GimpleValue input, [NotNullWhen(true)] out object? value)
    {
        value = input is GimpleConstantValue constant ? constant.Value
            : _function.ValueNumbering.TryGetConstantValue((GimpleName)input, out object? numbered) ? numbered : null;
        return value is not null && ScalarEvolution.TryGetInteger(value, out _);
    }

    // The outer test of a clamp chooses the same on the inner select's result, and a select taking its bound above the input is a min
    private GimpleName? FindClampedValue(SelectPlan outer)
    {
        if (outer.Nested is not SelectPlan inner || outer.Phis.Length != 1 || inner.Phis.Length != 1 ||
            outer.Condition.Statement is not GimpleCondStatement outerTest || inner.Condition.Statement is not GimpleCondStatement innerTest ||
            outerTest.Lhs is not GimpleName input || !ReferenceEquals(innerTest.Lhs, input) ||
            !TryGetBound(outerTest, out long outerBound) || !TryGetBound(innerTest, out long innerBound))
            return null;

        GimplePhi clamped = inner.Phis[0];
        GimplePhi result = outer.Phis[0];
        bool innerBoundOnTrue;
        if (ReferenceEquals(FindPhiInput(clamped, inner.FalseSide), input) && IsConstantInput(FindPhiInput(clamped, inner.TrueSide), innerBound, input.Type))
            innerBoundOnTrue = true;
        else if (ReferenceEquals(FindPhiInput(clamped, inner.TrueSide), input) && IsConstantInput(FindPhiInput(clamped, inner.FalseSide), innerBound, input.Type))
            innerBoundOnTrue = false;
        else
            return null;

        bool outerBoundOnTrue = !ReferenceEquals(outer.TrueSide, inner.Join);
        if (!IsConstantInput(FindPhiInput(result, outerBoundOnTrue ? outer.TrueSide : outer.FalseSide), outerBound, input.Type) ||
            !ReferenceEquals(FindPhiInput(result, inner.Join), clamped.Result))
            return null;

        bool innerMinimum = (innerTest.Code is GimpleTreeCode.GtExpr or GimpleTreeCode.GeExpr) == innerBoundOnTrue;
        bool outerMinimum = (outerTest.Code is GimpleTreeCode.GtExpr or GimpleTreeCode.GeExpr) == outerBoundOnTrue;
        if (innerMinimum == outerMinimum)
            return null;

        int bits = Math.Min(64, Math.Max(1, _target.SizeOf(input.Type)) * 8);
        int order = GimpleTypes.IsSigned(input.Type, _target)
            ? SignExtend(outerBound, bits).CompareTo(SignExtend(innerBound, bits))
            : ZeroExtend(outerBound, bits).CompareTo(ZeroExtend(innerBound, bits));
        return (innerMinimum ? order <= 0 : order >= 0) ? clamped.Result : null;
    }

    private static long SignExtend(long value, int bits)
        => bits == 64 ? value : value << (64 - bits) >> (64 - bits);

    private static ulong ZeroExtend(long value, int bits)
        => bits == 64 ? (ulong)value : (ulong)value & ((1UL << bits) - 1);

    private static bool TryGetBound(GimpleCondStatement test, out long bound)
    {
        bound = 0;
        return test.Code is GimpleTreeCode.LtExpr or GimpleTreeCode.LeExpr or GimpleTreeCode.GtExpr or GimpleTreeCode.GeExpr &&
            test.Rhs is GimpleConstantValue constant && ScalarEvolution.TryGetInteger(constant.Value, out bound);
    }

    private bool IsConstantInput(GimpleValue? input, long expected, QualifiedType type)
    {
        if (input is null || !TryGetSelectConstant(input, out object? value) || !ScalarEvolution.TryGetInteger(value, out long actual))
            return false;

        int bits = Math.Min(64, Math.Max(1, _target.SizeOf(type)) * 8);
        return ZeroExtend(actual ^ expected, bits) == 0;
    }

    private static GimpleValue? FindPhiInput(GimplePhi phi, ControlFlowBlock predecessor)
    {
        foreach (GimplePhiOperand operand in phi.Operands)
        {
            if (ReferenceEquals(operand.Predecessor, predecessor))
                return operand.Value;
        }

        return null;
    }

    private static GimpleValue RequirePhiInput(GimplePhi phi, ControlFlowBlock predecessor)
        => FindPhiInput(phi, predecessor) ?? throw new InvalidOperationException("A selected phi lost the input of one of its sides.");

    private static bool HasOnlyPredecessor(ControlFlowBlock block, ControlFlowBlock predecessor)
        => block.UniquePredecessors.Length == 1 && ReferenceEquals(block.UniquePredecessors[0], predecessor);

    private static bool HasValuePhis(GimpleBlockAnnotations block)
    {
        foreach (GimplePhi phi in block.Phis)
        {
            if (phi.Variable.Kind != GimpleVariableKind.Memory)
                return true;
        }

        return false;
    }

    private bool IsSelectableCondition(GimpleCondStatement condition)
        => condition.Lhs is GimpleName && IsSelectableScalar(condition.Lhs.Type) && IsSelectableScalar(condition.Rhs.Type);

    private bool IsSelectableScalar(QualifiedType type)
        => (GimpleTypes.IsIntegerLike(type) || type.Type.Kind == TypeKind.Pointer) && !GimpleTypes.IsVolatileOrAtomic(type) &&
           _target.SizeOf(type) <= _target.RegisterSize;

    // Arithmetic on a narrow integer is a widening, the operation and a truncation, and only the first two take work
    private bool IsComputing(GimpleStatementAnnotations instruction)
        => instruction.Statement is GimpleAssignStatement assign && assign.RhsClass is GimpleRhsClass.Unary or GimpleRhsClass.Binary &&
           !IsIntegerTruncation(assign);

    private bool IsIntegerTruncation(GimpleAssignStatement assign)
        => assign.Subcode is GimpleTreeCode.NopExpr or GimpleTreeCode.ConvertExpr && assign.Operands.Length == 1 &&
           GimpleTypes.IsIntegerLike(assign.Lhs.Type) && GimpleTypes.IsIntegerLike(assign.Operands[0].Type) &&
           !ValueRangeTable.IsBool(assign.Lhs.Type) && _target.SizeOf(assign.Lhs.Type) <= _target.SizeOf(assign.Operands[0].Type);

    private int CountComputing(ImmutableArray<GimpleStatementAnnotations> statements)
    {
        var count = 0;
        foreach (GimpleStatementAnnotations statement in statements)
        {
            if (IsComputing(statement))
                count++;
        }

        return count;
    }

    private bool IsSpeculatable(GimpleStatementAnnotations instruction)
    {
        if (instruction.Statement is not GimpleAssignStatement assign || assign.IsConstructor || instruction.Flags != GimpleStatementFlags.None ||
            instruction.MemoryOutput is not null || instruction.Definitions.Length != 1 || assign.Lhs is not GimpleName result ||
            !IsSelectableScalar(result.Type) || result.Variable.Symbol is VariableSymbol variable && variable.ExplicitRegisterName is not null)
            return false;
        if (assign.RhsClass is GimpleRhsClass.Unary or GimpleRhsClass.Binary ? !IsSpeculatableCode(assign.Subcode) : assign.RhsClass != GimpleRhsClass.Single)
            return false;

        foreach (GimpleOperandInfo operand in instruction.Operands)
        {
            if (operand.Children.Length != 0 || operand.IsAddress || operand.ReadsMemory || operand.WritesMemory || operand.ContainsCall)
                return false;
            if (operand.Name is null
                ? operand.Original is not GimpleConstantValue || !IsSelectableScalar(operand.Original.Type)
                : operand.Name.IsUndefined || !IsSelectableScalar(operand.Name.Type))
                return false;
        }

        return true;
    }

    private static bool IsSpeculatableCode(GimpleTreeCode code)
        => code is GimpleTreeCode.NegateExpr or GimpleTreeCode.BitNotExpr or GimpleTreeCode.NopExpr or GimpleTreeCode.ConvertExpr or
            GimpleTreeCode.PlusExpr or GimpleTreeCode.MinusExpr or GimpleTreeCode.MultExpr or GimpleTreeCode.PointerPlusExpr or
            GimpleTreeCode.BitAndExpr or GimpleTreeCode.BitIorExpr or GimpleTreeCode.BitXorExpr or GimpleTreeCode.LshiftExpr or
            GimpleTreeCode.RshiftExpr or GimpleTreeCode.LrotateExpr or GimpleTreeCode.RrotateExpr or GimpleTreeCode.MinExpr or
            GimpleTreeCode.MaxExpr or GimpleTreeCode.LtExpr or GimpleTreeCode.LeExpr or GimpleTreeCode.GtExpr or GimpleTreeCode.GeExpr or
            GimpleTreeCode.EqExpr or GimpleTreeCode.NeExpr;

    private void CreateVirtualRegistersForGimpleNames()
    {
        foreach (var definition in _function.Definitions)
        {
            if (definition.Name.Variable.Kind == GimpleVariableKind.Memory || definition.Name.IsUndefined)
                continue;

            if (_registersByName.ContainsKey(definition.Name))
                continue;

            if (!IsGimpleNameUsed(definition.Name))
                continue;

            _function.ValueNumbering.TryGetValueNumber(definition.Name, out var valueNumber);
            var register = NewVirtualRegister(definition.Name.Type, definition.Name, valueNumber);
            _registersByName.Add(definition.Name, register);
        }
    }

    private void IndexUsedGimpleNames()
    {
        var folds = new AddressFolds();
        ProductFusion? fusion = CanFuseProducts ? new ProductFusion() : null;
        SumFolding? sums = TargetRegisterInfo.IsX86(_target) || _target.IsRiscV && TargetRegisterInfo.ScalesIndex(_target, 8) ? new SumFolding(this) : null;
        foreach (var block in _function.Blocks)
        {
            if (_reachableControlFlowBlocks.Count != 0 && !_reachableControlFlowBlocks.Contains(block.ControlFlowBlock) &&
                !_absorbedSelectArms.Contains(block.ControlFlowBlock))
                continue;

            foreach (var phi in block.Phis)
            {
                bool selected = _selectedPhis.Contains(phi);
                foreach (var operand in phi.Operands)
                {
                    if (operand.Name is GimpleName name && !name.IsUndefined && name.Variable.Kind != GimpleVariableKind.Memory &&
                        StillReaches(operand.Predecessor, phi.Block) && !(selected && TryGetSelectConstant(name, out _)))
                        RecordGimpleUse(name);
                }
            }

            foreach (var instruction in block.Statements)
            {
                foreach (var use in instruction.Uses)
                {
                    if (use.Kind != GimpleUseKind.Memory && !use.Name.IsUndefined && use.Name.Variable.Kind != GimpleVariableKind.Memory)
                        RecordGimpleUse(use.Name);
                }
                folds.Collect(this, block.ControlFlowBlock, instruction);
                fusion?.Collect(this, block.ControlFlowBlock, instruction);
                sums?.Collect(block.ControlFlowBlock, instruction);
            }
        }

        IndexThreadedPhiInputs();
        folds.Resolve(this);
        fusion?.Resolve(this);
        sums?.Resolve();
    }

    private bool CanFuseProducts
        => (_function.Symbol is not FunctionSymbol symbol || (symbol.FunctionSpecifiers & FunctionSpecifiers.NoContraction) == 0) &&
           TargetRegisterInfo.HasMultiplyAdd(_target, TypeCatalog.Instance.Builtin(BuiltinTypeKind.Float));

    /// <summary>A sum computed together with one of its operands, a product that no other kind of statement reads</summary>
    private readonly record struct FusedProduct(GimpleOperandInfo Left, GimpleOperandInfo Right, GimpleOperandInfo Addend, GimpleTreeCode Code);

    private sealed class ProductFusion
    {
        private readonly record struct Definition(ControlFlowBlock Block, GimpleStatementAnnotations Instruction, GimpleName? Result, GimpleTreeCode Code,
            GimpleOperandInfo Left, GimpleOperandInfo? Right);

        private readonly List<Definition> _products = [];
        private readonly Dictionary<GimpleName, Definition> _negations = new();
        private readonly Dictionary<GimpleName, List<Definition>> _readers = new();

        public void Collect(LirFunctionBuilder builder, ControlFlowBlock block, GimpleStatementAnnotations instruction)
        {
            GimpleTreeCode code = instruction.Statement switch
            {
                GimpleAssignStatement assign when !assign.IsConstructor => assign.Subcode,
                GimpleVectorStatement vector when vector.Operation == VectorOperation.Binary => vector.Code,
                _ => GimpleTreeCode.None,
            };
            if (code is not (GimpleTreeCode.PlusExpr or GimpleTreeCode.MinusExpr or GimpleTreeCode.MultExpr or GimpleTreeCode.NegateExpr))
                return;

            GimpleName? result = builder.GetPrimaryDefinition(instruction)?.Name;
            int start = result is null ? 1 : 0;
            int count = code == GimpleTreeCode.NegateExpr ? 1 : 2;
            if (instruction.Operands.Length < start + count)
                return;
            GimpleOperandInfo left = instruction.Operands[start];
            GimpleOperandInfo? right = count == 2 ? instruction.Operands[start + 1] : null;
            if (!IsFusable(builder, left) || right is not null && !IsFusable(builder, right) || right is not null && !SameSize(builder, left, right))
                return;

            var definition = new Definition(block, instruction, result, code, left, right);
            if (code is GimpleTreeCode.PlusExpr or GimpleTreeCode.MinusExpr)
            {
                AddReader(left, definition);
                AddReader(right!, definition);
            }
            else if (result is not null && !HasExplicitRegister(result) && ElementSize(builder, result.Type) == ElementSize(builder, left.Original.Type))
            {
                if (code == GimpleTreeCode.MultExpr)
                    _products.Add(definition);
                else
                {
                    AddReader(left, definition);
                    _negations.Add(result, definition);
                }
            }
        }

        public void Resolve(LirFunctionBuilder builder)
        {
            foreach (Definition product in _products)
            {
                if (!TryGetReaders(builder, product.Result!, product.Block, out List<Definition>? sums))
                    continue;
                GimpleName summed = product.Result!;
                bool isNegated = false;
                if (sums.Count == 1 && sums[0].Code == GimpleTreeCode.NegateExpr)
                {
                    summed = sums[0].Result!;
                    isNegated = true;
                    if (!TryGetReaders(builder, summed, product.Block, out sums))
                        continue;
                }
                if (!sums.All(sum => CanFuse(builder, product, summed, sum)))
                    continue;

                GimpleOperandInfo left = SkipNegation(builder, product.Left, product.Block, ref isNegated);
                GimpleOperandInfo right = SkipNegation(builder, product.Right!, product.Block, ref isNegated);
                foreach (Definition sum in sums)
                {
                    bool isLeft = ReferenceEquals(sum.Left.Name, summed);
                    bool subtracts = sum.Code == GimpleTreeCode.MinusExpr;
                    GimpleTreeCode code = (isNegated ^ (subtracts && !isLeft), subtracts && isLeft) switch
                    {
                        (false, false) => GimpleTreeCode.FmaExpr,
                        (false, true) => GimpleTreeCode.FmsExpr,
                        (true, false) => GimpleTreeCode.FnmaExpr,
                        (true, true) => GimpleTreeCode.FnmsExpr,
                    };
                    builder._fusedSums.Add(sum.Instruction, new FusedProduct(left, right, isLeft ? sum.Right! : sum.Left, code));
                }
                builder._usedGimpleNames.Remove(product.Result!);
                builder._usedGimpleNames.Remove(summed);
            }
        }

        // A product with one more reader is computed anyway, and fusing the others would only spend more multiplications
        private bool TryGetReaders(LirFunctionBuilder builder, GimpleName name, ControlFlowBlock block, [NotNullWhen(true)] out List<Definition>? readers)
            => _readers.TryGetValue(name, out readers) && builder._gimpleUseCounts.GetValueOrDefault(name) == readers.Count &&
               readers.All(reader => ReferenceEquals(reader.Block, block));

        private static bool CanFuse(LirFunctionBuilder builder, Definition product, GimpleName summed, Definition sum)
        {
            if (sum.Code == GimpleTreeCode.NegateExpr || builder._fusedSums.ContainsKey(sum.Instruction) || ReferenceEquals(sum.Left.Name, sum.Right!.Name))
                return false;
            if (sum.Instruction.Statement is not GimpleVectorStatement vector)
                return product.Instruction.Statement is GimpleAssignStatement;

            GimpleOperandInfo addend = ReferenceEquals(sum.Left.Name, summed) ? sum.Right : sum.Left;
            ImmutableArray<GimpleOperandInfo> factors = product.Instruction.Operands;
            ImmutableArray<GimpleOperandInfo> terms = sum.Instruction.Operands;
            return product.Instruction.Statement is GimpleVectorStatement multiply && ReferenceEquals(multiply.VectorType, vector.VectorType) &&
                factors.Length == 3 && SameValue(factors[2], terms[2]) && (terms.Length == 3 || SameValue(terms[3], addend));
        }

        private GimpleOperandInfo SkipNegation(LirFunctionBuilder builder, GimpleOperandInfo factor, ControlFlowBlock block, ref bool isNegated)
        {
            if (factor.Name is not GimpleName name || !_negations.TryGetValue(name, out Definition negation) ||
                !ReferenceEquals(negation.Block, block) || builder._gimpleUseCounts.GetValueOrDefault(name) != 1)
                return factor;
            builder._usedGimpleNames.Remove(name);
            isNegated = !isNegated;

            return negation.Left;
        }

        private void AddReader(GimpleOperandInfo operand, Definition reader)
        {
            if (operand.Name is not GimpleName name)
                return;
            if (!_readers.TryGetValue(name, out List<Definition>? readers))
                _readers.Add(name, readers = []);
            readers.Add(reader);
        }

        private static bool SameValue(GimpleOperandInfo left, GimpleOperandInfo right)
            => left.Name is not null ? ReferenceEquals(left.Name, right.Name)
                : left.Original is GimpleConstantValue first && right.Original is GimpleConstantValue second && Equals(first.Value, second.Value);

        private static bool SameSize(LirFunctionBuilder builder, GimpleOperandInfo left, GimpleOperandInfo right)
            => ElementSize(builder, left.Original.Type) == ElementSize(builder, right.Original.Type);

        private static int ElementSize(LirFunctionBuilder builder, QualifiedType type)
            => type.Type is VectorType vector ? vector.ElementSize : builder._target.SizeOf(type);

        private static bool HasExplicitRegister(GimpleName name)
            => name.Variable.Symbol is VariableSymbol variable && variable.ExplicitRegisterName is not null;

        // Both factors are read where the sum stands, which only values that nothing changes in between allow
        private static bool IsFusable(LirFunctionBuilder builder, GimpleOperandInfo operand)
        {
            if (operand.Children.Length != 0 || operand.IsAddress || operand.ReadsMemory || operand.WritesMemory || operand.ContainsCall ||
                (operand.Name is GimpleName name ? name.IsUndefined || HasExplicitRegister(name) : operand.Original is not GimpleConstantValue))
                return false;
            QualifiedType type = operand.Original.Type.Type is VectorType vector ? vector.ElementType : operand.Original.Type;

            return TargetRegisterInfo.HasMultiplyAdd(builder._target, type);
        }
    }

    private void EmitMultiplyAdd(LirBlock block, GimpleStatementAnnotations instruction, FusedProduct fused, LirVirtualRegister result, GimpleVectorStatement? vector)
    {
        ImmutableArray<LirOperand> operands = [EmitValue(block, fused.Left), EmitValue(block, fused.Right), EmitValue(block, fused.Addend)];
        if (vector is not null)
            operands = operands.Add(EmitValue(block, instruction.Operands[2]));
        Emit(block, vector is null ? LirInstructionKind.MultiplyAdd : LirInstructionKind.Vector, result, operands, address: null,
            op: GimpleOperators.Name(fused.Code), conversionKind: null, callSignature: null, parallelCopies: default, switchCases: default, target: null,
            trueTarget: null, falseTarget: null, sourceStatement: instruction.Statement, sourceValue: null, sourceInstruction: instruction,
            valueNumber: GetDefinitionValueNumber(instruction), treeCode: fused.Code,
            vectorOperation: vector is null ? default : VectorOperation.MultiplyAdd, vectorType: vector?.VectorType);
    }

    /// <summary>Base + Index * Scale + Displacement, computed where the last of its operations stands</summary>
    private readonly record struct ScaledSum(GimpleName? Base, GimpleName? Index, int Scale, int Displacement);

    /// <summary>Folds shifts, products and additions into the only operation that reads them, as far as the target computes them all in one instruction</summary>
    private sealed class SumFolding
    {
        private readonly record struct Definition(ControlFlowBlock Block, int Calls, GimpleStatementAnnotations Instruction, GimpleName Name, GimpleTreeCode Code,
            GimpleOperandInfo Left, GimpleOperandInfo? Right);

        // A term that stands for a part of a product is no longer the only reader of its name
        private readonly record struct Term(GimpleName Name, long Scale, bool IsPart = false);

        private readonly LirFunctionBuilder _builder;
        private readonly TargetInfo _target;
        private readonly bool _isX86;
        private readonly List<Definition> _definitions = [];
        private readonly Dictionary<GimpleName, Definition> _byName = new();
        private int _calls;

        public SumFolding(LirFunctionBuilder builder)
        {
            _builder = builder;
            _target = builder._target;
            _isX86 = TargetRegisterInfo.IsX86(_target);
        }

        public void Collect(ControlFlowBlock block, GimpleStatementAnnotations instruction)
        {
            if ((instruction.Flags & GimpleStatementFlags.ContainsCall) != 0)
                _calls++;
            if (instruction.Statement is not GimpleAssignStatement assign || assign.IsConstructor || (instruction.Flags & GimpleStatementFlags.WritesMemory) != 0 ||
                _builder.GetPrimaryDefinition(instruction)?.Name is not GimpleName name || HasExplicitRegister(name) || !IsSummand(name.Type))
            {
                return;
            }

            GimpleTreeCode code = assign.Subcode;
            bool binary = code is GimpleTreeCode.PlusExpr or GimpleTreeCode.PointerPlusExpr or GimpleTreeCode.MinusExpr or GimpleTreeCode.MultExpr or GimpleTreeCode.LshiftExpr;
            if (!binary && code is not (GimpleTreeCode.NopExpr or GimpleTreeCode.ConvertExpr) || instruction.Operands.Length != (binary ? 2 : 1))
                return;
            var definition = new Definition(block, _calls, instruction, name, code, instruction.Operands[0], binary ? instruction.Operands[1] : null);
            _definitions.Add(definition);
            _byName[name] = definition;
        }

        // Later operations come first, so that each takes in the whole chain that leads to it
        public void Resolve()
        {
            for (int i = _definitions.Count - 1; i >= 0; i--)
            {
                Definition sum = _definitions[i];
                if (sum.Right is not null && _builder._usedGimpleNames.Contains(sum.Name))
                    Fold(sum);
            }
        }

        private void Fold(Definition sum)
        {
            int size = _target.SizeOf(sum.Name.Type);
            var terms = new List<Term>();
            long displacement = 0;
            if (!TryExpand(sum, 1, terms, ref displacement) || !Fits(terms, displacement, size))
                return;

            var folded = new List<GimpleName>();
            for (int i = 0; i < terms.Count;)
            {
                Term term = terms[i];
                var expanded = new List<Term>(terms);
                expanded.RemoveAt(i);
                long moved = displacement;
                if (term.IsPart || !_byName.TryGetValue(term.Name, out Definition definition) || !ReferenceEquals(definition.Block, sum.Block) || definition.Calls != sum.Calls ||
                    _builder._gimpleUseCounts.GetValueOrDefault(term.Name) != 1 || !_builder._usedGimpleNames.Contains(term.Name) ||
                    !TryExpand(definition, term.Scale, expanded, ref moved) || !Fits(expanded, moved, size))
                {
                    i++;
                    continue;
                }
                folded.Add(term.Name);
                terms = expanded;
                displacement = moved;
                i = 0;
            }

            if (folded.Count == 0 || !TryArrange(terms, size == 4 ? unchecked((int)displacement) : (int)displacement, out ScaledSum scaled))
                return;
            _builder._scaledSums.Add(sum.Instruction, scaled);
            foreach (GimpleName name in folded)
                _builder._usedGimpleNames.Remove(name);
        }

        private bool TryExpand(Definition definition, long scale, List<Term> terms, ref long displacement)
        {
            GimpleOperandInfo left = definition.Left;
            GimpleOperandInfo? right = definition.Right;
            if (right is null)
                return TryExpandExtension(definition, scale, terms);

            switch (definition.Code)
            {
                case GimpleTreeCode.MultExpr:
                    return TryGetConstant(right, out long factor) ? TryAddProduct(left, scale, factor, terms, ref displacement)
                        : TryGetConstant(left, out factor) && TryAddProduct(right, scale, factor, terms, ref displacement);
                case GimpleTreeCode.LshiftExpr:
                    return TryGetConstant(right, out long shift) && shift is >= 1 and <= 3 && TryAdd(left, scale << (int)shift, terms, ref displacement);
            }

            // A pointer steps over whole elements, and the difference of two pointers is no sum
            long leftScale = scale;
            long rightScale = scale;
            if (left.Original.Type.Type is PointerType leftPointer)
                rightScale *= Math.Max(1, _target.SizeOf(leftPointer.PointeeType));
            else if (right.Original.Type.Type is PointerType rightPointer)
                leftScale *= Math.Max(1, _target.SizeOf(rightPointer.PointeeType));
            if (definition.Code == GimpleTreeCode.MinusExpr)
            {
                if (!TryGetConstant(right, out _))
                    return false;
                rightScale = -rightScale;
            }
            return TryAdd(left, leftScale, terms, ref displacement) && TryAdd(right, rightScale, terms, ref displacement);
        }

        // shNadd.uw zero-extends the word it scales
        private bool TryExpandExtension(Definition definition, long scale, List<Term> terms)
        {
            QualifiedType source = definition.Left.Original.Type;
            if (_isX86 || !_target.Is64Bit || scale == 1 || definition.Name.Type.Type is PointerType || !IsPlainInteger(source) || _target.SizeOf(source) != 4 ||
                GimpleTypes.IsSigned(source, _target) || !TryGetName(definition.Left, out GimpleName? name))
            {
                return false;
            }
            terms.Add(new Term(name, scale, IsPart: true));
            return true;
        }

        private bool TryAddProduct(GimpleOperandInfo operand, long scale, long factor, List<Term> terms, ref long displacement)
        {
            if (factor is 2 or 4 or 8)
                return TryAdd(operand, scale * factor, terms, ref displacement);
            if (!_isX86 || scale != 1 || factor is not (3 or 5 or 9) || !TryGetName(operand, out GimpleName? name) || !IsSummand(name.Type))
                return false;
            terms.Add(new Term(name, 1, IsPart: true));
            terms.Add(new Term(name, factor - 1, IsPart: true));
            return true;
        }

        private bool TryAdd(GimpleOperandInfo operand, long scale, List<Term> terms, ref long displacement)
        {
            if (TryGetConstant(operand, out long value))
            {
                if (value is < int.MinValue or > uint.MaxValue || Math.Abs(scale) > int.MaxValue)
                    return false;
                displacement += value * scale;
                return displacement is > long.MinValue / 2 and < long.MaxValue / 2;
            }
            if (!TryGetName(operand, out GimpleName? name) || !IsSummand(name.Type))
                return false;
            terms.Add(new Term(name, scale));
            return true;
        }

        private bool Fits(List<Term> terms, long displacement, int size)
        {
            if (terms.Count is 0 or > 2 || terms.Any(term => !_isX86 && terms.Count != 2 || _target.SizeOf(term.Name.Type) != size && (_isX86 || !term.IsPart)) ||
                terms.All(static term => term.Scale != 1) && (terms.Count == 2 || !_isX86))
                return false;
            if (terms.Any(static term => term.Scale is not (1 or 2 or 4 or 8)))
                return false;
            return _isX86 ? size == 4 || displacement is >= int.MinValue and <= int.MaxValue : displacement == 0;
        }

        private bool TryArrange(List<Term> terms, int displacement, out ScaledSum sum)
        {
            sum = default;
            if (terms.Count == 1)
            {
                Term only = terms[0];
                if (displacement == 0)
                    return false;
                // Without a base the encoding spends four bytes on the displacement
                sum = only.Scale switch
                {
                    1 => new ScaledSum(only.Name, null, 1, displacement),
                    2 => new ScaledSum(only.Name, only.Name, 1, displacement),
                    _ => new ScaledSum(null, only.Name, (int)only.Scale, displacement),
                };
                return true;
            }

            (Term first, Term second) = terms[0].Scale == 1 ? (terms[0], terms[1]) : (terms[1], terms[0]);
            if (!_isX86 && second.Scale == 1)
                return false;
            // The base is the side that may be a pointer into the frame
            if (second.Scale == 1 && second.Name.Type.Type is PointerType)
                (first, second) = (second, first);
            sum = new ScaledSum(first.Name, second.Name, (int)second.Scale, displacement);
            return true;
        }

        private bool IsSummand(QualifiedType type)
            => (type.Type is PointerType || IsPlainInteger(type)) && (_target.SizeOf(type) == _target.RegisterSize || _isX86 && _target.SizeOf(type) == 4);

        private static bool IsPlainInteger(QualifiedType type)
            => GimpleTypes.IsIntegerLike(type) && (type.Type is not BuiltinType builtin || builtin.BuiltinKind != BuiltinTypeKind.Bool);

        private static bool TryGetName(GimpleOperandInfo operand, [NotNullWhen(true)] out GimpleName? name)
        {
            name = operand.Children.Length != 0 || operand.IsAddress || operand.ReadsMemory || operand.ContainsCall ? null : operand.Name;
            if (name is null || name.IsUndefined || HasExplicitRegister(name))
                name = null;
            return name is not null;
        }

        private static bool TryGetConstant(GimpleOperandInfo operand, out long value)
        {
            value = 0;
            return operand.Original is GimpleConstantValue constant && ScalarEvolution.TryGetInteger(constant.Value, out value);
        }

        private static bool HasExplicitRegister(GimpleName name)
            => name.Variable.Symbol is VariableSymbol variable && variable.ExplicitRegisterName is not null;
    }

    private void EmitScaledSum(LirBlock block, GimpleStatementAnnotations instruction, ScaledSum sum, LirVirtualRegister result)
    {
        LirAddress address = sum.Base is null
            ? LirAddress.Indirect(LirOperand.ImmediateValue(0, result.Type), result.Type)
            : LirAddress.Indirect(GetOperand(sum.Base), result.Type);
        if (sum.Index is not null)
            address = LirAddress.Element(address, GetOperand(sum.Index), result.Type, sum.Scale);
        if (sum.Displacement != 0)
            address = LirAddress.ForField(address, null, result.Type, sum.Displacement);
        Emit(block, LirInstructionKind.AddressOf, result, ImmutableArray<LirOperand>.Empty, address, op: LirInstruction.ScaledSum, conversionKind: null,
            callSignature: null, parallelCopies: default, switchCases: default, target: null, trueTarget: null, falseTarget: null,
            sourceStatement: instruction.Statement, sourceValue: null, sourceInstruction: instruction, valueNumber: GetDefinitionValueNumber(instruction));
    }

    /// <summary>Offset arithmetic whose every use is an access in its own block, which addresses past the operands instead of through the sum</summary>
    private readonly record struct FoldedOffset(GimpleName Base, GimpleName? Index, int Scale, long Displacement);

    private sealed class AddressFolds
    {
        private readonly Dictionary<GimpleName, (ControlFlowBlock Block, FoldedOffset Offset)> _pointers = new();
        private readonly Dictionary<GimpleName, (ControlFlowBlock Block, FoldedOffset Offset)> _indices = new();
        private readonly Dictionary<(GimpleName Name, ControlFlowBlock Block), int> _pointerUses = new();
        private readonly Dictionary<(GimpleName Name, ControlFlowBlock Block), int> _indexUses = new();
        private readonly Dictionary<GimpleName, List<GimpleName>> _aliases = new();

        public void Collect(LirFunctionBuilder builder, ControlFlowBlock block, GimpleStatementAnnotations instruction)
        {
            if (instruction.Statement is GimpleAssignStatement assign && builder.GetPrimaryDefinition(instruction) is GimpleDefinition definition &&
                (instruction.Flags & GimpleStatementFlags.WritesMemory) == 0)
                CollectDefinition(builder, block, assign, definition.Name, instruction);

            bool intrinsic = builder._target.IsX86 && (AtomicIntrinsics.TryGetKind(instruction.Statement, out _) ||
                             instruction.Statement is GimpleCallStatement call && call.Function is GimpleSymbolValue callee &&
                             TargetRegisterInfo.IsInlineVectorIntrinsic(builder._target, callee.Symbol));
            foreach (GimpleOperandInfo operand in instruction.Operands)
            {
                if (intrinsic && operand.Name is GimpleName argument && !operand.IsAddress && argument.Type.Type is PointerType)
                    Count(_pointerUses, argument, block);
                else
                    Visit(operand, block);
            }
        }

        private void Visit(GimpleOperandInfo node, ControlFlowBlock block)
        {
            switch (node.Original)
            {
                case GimpleIndirectExpression when node.Children.Length == 1:
                    CountPointer(node.Children[0], block);
                    return;
                case GimpleMemberAccessExpression member when member.ThroughPointer && node.Children.Length == 1:
                    CountPointer(node.Children[0], block);
                    return;
                case GimpleElementAccessExpression element when element.Expression.Type.Type is PointerType && node.Children.Length >= 1:
                    CountPointer(node.Children[0], block);
                    if (node.Children.Length == 2 && node.Children[1].Name is GimpleName index && !node.Children[1].IsAddress)
                        Count(_indexUses, index, block);
                    else if (node.Children.Length == 2)
                        Visit(node.Children[1], block);
                    return;
                case GimpleElementAccessExpression when node.Children.Length == 2 && node.Children[1].Name is GimpleName arrayIndex && !node.Children[1].IsAddress:
                    Visit(node.Children[0], block);
                    Count(_indexUses, arrayIndex, block);
                    return;
            }
            foreach (GimpleOperandInfo child in node.Children)
                Visit(child, block);
        }

        private void CountPointer(GimpleOperandInfo pointer, ControlFlowBlock block)
        {
            if (pointer.Name is GimpleName name && !pointer.IsAddress)
                Count(_pointerUses, name, block);
            else
                Visit(pointer, block);
        }

        private static void Count(Dictionary<(GimpleName, ControlFlowBlock), int> uses, GimpleName name, ControlFlowBlock block)
        {
            uses.TryGetValue((name, block), out int count);
            uses[(name, block)] = count + 1;
        }

        private void CollectDefinition(LirFunctionBuilder builder, ControlFlowBlock block, GimpleAssignStatement assign, GimpleName name, GimpleStatementAnnotations instruction)
        {
            ImmutableArray<GimpleOperandInfo> operands = instruction.Operands;
            if (name.Type.Type is PointerType && operands.Length == 1 && assign.Subcode is GimpleTreeCode.NopExpr or GimpleTreeCode.ConvertExpr &&
                operands[0].Name is GimpleName source && !operands[0].IsAddress && source.Type.Type is PointerType)
            {
                _pointers[name] = (block, new FoldedOffset(source, null, 0, 0));
                AddAlias(source, name);
                return;
            }
            if (operands.Length != 2 || assign.Subcode is not (GimpleTreeCode.PlusExpr or GimpleTreeCode.PointerPlusExpr or GimpleTreeCode.MinusExpr))
                return;
            bool subtract = assign.Subcode == GimpleTreeCode.MinusExpr;

            if (name.Type.Type is PointerType)
            {
                int pointerSide = operands[0].Original.Type.Type is PointerType ? 0 : subtract ? -1 : 1;
                if (pointerSide < 0 || operands[pointerSide].Name is not GimpleName pointer || operands[pointerSide].IsAddress || pointer.Type.Type is not PointerType pointerType)
                    return;
                GimpleOperandInfo offset = operands[1 - pointerSide];
                int scale = Math.Max(1, builder._target.SizeOf(pointerType.PointeeType));
                if (offset.Original is GimpleConstantValue constant && constant.Value is not string &&
                    ScalarEvolution.TryGetInteger(constant.Value, out long elements) && GimpleTypes.IsIntegerLike(constant.Type))
                {
                    long displacement = (subtract ? -elements : elements) * scale;
                    if (displacement is >= int.MinValue and <= int.MaxValue)
                    {
                        _pointers[name] = (block, new FoldedOffset(pointer, null, scale, displacement));
                        AddAlias(pointer, name);
                    }
                }
                else if (!subtract && offset.Name is GimpleName index && !offset.IsAddress && GimpleTypes.IsIntegerLike(index.Type))
                    _pointers[name] = (block, new FoldedOffset(pointer, index, scale, 0));
                return;
            }

            // An unsigned index narrower than a pointer wraps where the address does not, a signed one never overflows
            if (!GimpleTypes.IsIntegerLike(name.Type) || !GimpleTypes.IsSigned(name.Type, builder._target) && builder._target.SizeOf(name.Type) < builder._target.PointerSize ||
                operands[0].Name is not GimpleName value || operands[0].IsAddress || operands[1].Original is not GimpleConstantValue step || step.Value is string ||
                !ScalarEvolution.TryGetInteger(step.Value, out long amount) || !ReferenceEquals(value.Type.Type, name.Type.Type))
                return;
            _indices[name] = (block, new FoldedOffset(value, null, 0, subtract ? -amount : amount));
        }

        private void AddAlias(GimpleName source, GimpleName name)
        {
            if (!_aliases.TryGetValue(source, out List<GimpleName>? aliases))
                _aliases[source] = aliases = [];
            aliases.Add(name);
        }

        public void Resolve(LirFunctionBuilder builder)
        {
            var accesses = new Dictionary<GimpleName, int>();
            bool changed = true;
            while (changed)
            {
                changed = false;
                foreach ((GimpleName name, (ControlFlowBlock block, FoldedOffset offset)) in _pointers)
                {
                    if (builder._foldedPointers.ContainsKey(name) || !builder._gimpleUseCounts.TryGetValue(name, out int uses))
                        continue;
                    int direct = _pointerUses.GetValueOrDefault((name, block));
                    int folded = direct;
                    int reached = direct;
                    if (_aliases.TryGetValue(name, out List<GimpleName>? aliases))
                    {
                        foreach (GimpleName alias in aliases)
                        {
                            if (!accesses.TryGetValue(alias, out int through) || _pointers[alias].Block != block)
                                continue;
                            folded++;
                            reached += through;
                        }
                    }
                    if (folded != uses || !Fits(builder, offset, reached))
                        continue;
                    builder._foldedPointers.Add(name, offset);
                    accesses.Add(name, reached);
                    changed = true;
                }
            }
            foreach ((GimpleName name, (ControlFlowBlock block, FoldedOffset offset)) in _indices)
            {
                if (builder._gimpleUseCounts.TryGetValue(name, out int uses) && _indexUses.GetValueOrDefault((name, block)) == uses)
                    builder._foldedIndices.Add(name, offset);
            }
            foreach (GimpleName name in builder._foldedPointers.Keys.Concat(builder._foldedIndices.Keys))
                builder._usedGimpleNames.Remove(name);
        }

        // x86 carries base, scaled index and displacement in every access, elsewhere a sum shared by several accesses stays in a register
        private static bool Fits(LirFunctionBuilder builder, FoldedOffset offset, int accesses)
        {
            if (offset.Scale == 0 || accesses == 1)
                return true;
            if (TargetRegisterInfo.IsX86(builder._target))
                return offset.Index is null || TargetRegisterInfo.ScalesIndex(builder._target, offset.Scale);

            return offset.Index is null && !builder._target.IsArm;
        }
    }

    private LirAddress PointerTarget(LirBlock block, GimpleValue original, GimpleOperandInfo? rewritten, QualifiedType type, bool indexed = false)
    {
        GimpleName? name = rewritten is null ? original as GimpleName : rewritten.IsAddress ? null : rewritten.Name;
        if (name is not null && _foldedPointers.TryGetValue(name, out FoldedOffset offset))
            return ShareDisplacedBase(block, FoldedAddress(block, offset, type, indexed));

        return AddressThrough(rewritten is null ? EmitValue(block, original) : EmitValue(block, rewritten), type, indexed);
    }

    private LirAddress AddressThrough(LirOperand pointer, QualifiedType type, bool indexed)
        => pointer.Register is LirVirtualRegister register && _frameAddresses.TryGetValue(register, out LirAddress? slot) &&
           (TargetRegisterInfo.IsX86(_target) || !indexed && FrameLocalBytes() <= ShortFrameLocalBytes)
            ? LirAddress.ForField(slot, null, type, 0)
            : LirAddress.Indirect(pointer, type);

    // Half the 12-bit offset RISC-V and the narrowest ARM accesses reach from the stack pointer, the rest left to spills and outgoing arguments
    private const int ShortFrameLocalBytes = 1024;

    private int FrameLocalBytes()
        => _frameLocalBytes ??= _stackSlots.Sum(slot => AlignTo(slot.Size, Math.Max(1, slot.Alignment)));

    private LirAddress FoldedAddress(LirBlock block, FoldedOffset offset, QualifiedType type, bool indexed = false)
    {
        indexed |= offset.Index is not null;
        LirAddress address = _foldedPointers.TryGetValue(offset.Base, out FoldedOffset inner)
            ? FoldedAddress(block, inner, type, indexed)
            : AddressThrough(GetOperand(offset.Base), type, indexed);
        if (offset.Index is GimpleName index)
        {
            LirOperand? indexOperand = GetOperand(index);
            if (_sharedAddressKeys.Contains(AddressIndexKey(index)!))
                indexOperand = WidenAddressIndex(block, indexOperand);
            address = LirAddress.Element(address, indexOperand, type, offset.Scale);
        }
        if (offset.Displacement != 0)
            address = LirAddress.ForField(address, null, type, checked((int)offset.Displacement));

        return address;
    }

    private LirOperand MaterializeFold(GimpleName name)
    {
        if (_materializedFolds.TryGetValue(name, out LirOperand? cached))
            return cached;
        LirBlock block = _currentBlock ?? throw new InvalidOperationException($"'{name}' was folded into its accesses outside a block.");
        LirVirtualRegister result = NewVirtualRegister(name.Type, name, valueNumber: null);
        if (_foldedPointers.TryGetValue(name, out FoldedOffset offset))
        {
            Emit(block, LirInstructionKind.AddressOf, result, ImmutableArray<LirOperand>.Empty, FoldedAddress(block, offset, ((PointerType)name.Type.Type).PointeeType),
                op: string.Empty, conversionKind: null, callSignature: null, parallelCopies: default, switchCases: default, target: null, trueTarget: null,
                falseTarget: null, sourceStatement: null, sourceValue: null, sourceInstruction: null, valueNumber: null);
        }
        else
        {
            FoldedOffset index = _foldedIndices[name];
            Emit(block, LirInstructionKind.Binary, result, ImmutableArray.Create(GetOperand(index.Base), LirOperand.ImmediateValue(index.Displacement, name.Type)),
                address: null, op: "+", conversionKind: null, callSignature: null, parallelCopies: default, switchCases: default, target: null, trueTarget: null,
                falseTarget: null, sourceStatement: null, sourceValue: null, sourceInstruction: null, valueNumber: null, treeCode: GimpleTreeCode.PlusExpr);
        }
        LirOperand operand = LirOperand.ForRegister(result);
        _materializedFolds[name] = operand;

        return operand;
    }

    // A copied phi uses its input, which may be another skipped phi that nothing else reads, so this runs until no jump copies more
    private void IndexThreadedPhiInputs()
    {
        bool changed;
        do
        {
            changed = false;
            foreach (KeyValuePair<(ControlFlowBlock Source, ControlFlowBlock Join), ControlFlowBlock?> threaded in _threadedJumps)
            {
                (ControlFlowBlock source, ControlFlowBlock join) = threaded.Key;
                if (threaded.Value is null || !_reachableControlFlowBlocks.Contains(source))
                    continue;

                GimpleBlockAnnotations block = _gimpleBlocksByControlFlowBlock[join];
                var condition = (GimpleCondStatement)block.Statements[^1].Statement;
                bool tested = _reachableControlFlowBlocks.Contains(join);
                ImmutableArray<GimplePhi> copied = _threadedPhis.GetValueOrDefault((source, join), ImmutableArray<GimplePhi>.Empty);
                ImmutableArray<GimplePhi>.Builder phis = ImmutableArray.CreateBuilder<GimplePhi>();
                foreach (GimplePhi phi in block.Phis)
                {
                    if (copied.Contains(phi))
                    {
                        phis.Add(phi);
                        continue;
                    }
                    if (phi.Result.Variable.Kind == GimpleVariableKind.Memory || !_gimpleUseCounts.TryGetValue(phi.Result, out int uses))
                        continue;
                    int testUses = !tested ? 0 : (ReferenceEquals(condition.Lhs, phi.Result) ? 1 : 0) + (ReferenceEquals(condition.Rhs, phi.Result) ? 1 : 0);
                    if (uses <= testUses)
                        continue;
                    phis.Add(phi);
                    changed = true;
                    if (RequirePhiInput(phi, source) is GimpleName input && !input.IsUndefined)
                        RecordGimpleUse(input);
                }

                _threadedPhis[(source, join)] = phis.ToImmutable();
            }
        }
        while (changed);
    }

    private void RecordGimpleUse(GimpleName name)
    {
        _usedGimpleNames.Add(name);
        _gimpleUseCounts.TryGetValue(name, out var count);
        _gimpleUseCounts[name] = count + 1;
    }

    private bool IsGimpleNameUsed(GimpleName name)
        => _usedGimpleNames.Contains(name);

    private void CreateBaseBlocks()
    {
        foreach (var controlFlowBlock in _controlFlowFunction.RealBlocks)
        {
            if (_absorbedSelectArms.Contains(controlFlowBlock))
                continue;
            if (!_options.PreserveUnreachableBlocks)
            {
                if (!controlFlowBlock.IsReachable)
                    continue;

                if (_reachableControlFlowBlocks.Count != 0 && !_reachableControlFlowBlocks.Contains(controlFlowBlock))
                    continue;
            }

            var block = NewBlock(GetBlockName(controlFlowBlock), controlFlowBlock, isEdgeSplit: false);
            _blocksByControlFlowBlock.Add(controlFlowBlock, block);
        }
    }

    private void CreateParameterStackSlots()
    {
        var functionType = _function.Symbol?.FunctionType;
        if (functionType is null)
            return;

        foreach (var parameter in functionType.Parameters)
        {
            if (_promotedSymbols.ContainsKey(parameter) || _indirectParameters.ContainsKey(parameter) || _parameterParts.ContainsKey(parameter))
                continue;

            _ = GetOrCreateStackSlot(parameter, parameter.Type, isParameter: true, storageClass: StorageClass.Auto);
        }
    }

    private void CreateEdgeSplitBlocksForPhis()
    {
        foreach (var block in _function.Blocks)
        {
            if (block.Phis.Length == 0)
                continue;

            foreach (var phi in block.Phis)
            {
                if (phi.Result.Variable.Kind == GimpleVariableKind.Memory || !IsGimpleNameUsed(phi.Result) || _selectedPhis.Contains(phi))
                    continue;

                if (!_blocksByControlFlowBlock.ContainsKey(phi.Block))
                    continue;

                var destination = GetRegister(phi.Result);
                var seenPredecessors = new HashSet<ControlFlowBlock>();
                foreach (var operand in phi.Operands)
                {
                    if (!seenPredecessors.Add(operand.Predecessor) ||
                        !_blocksByControlFlowBlock.ContainsKey(operand.Predecessor) ||
                        !StillReaches(operand.Predecessor, phi.Block))
                        continue;

                    var source = GetPhiInputOperand(operand.Value);
                    if (source.ReferencesSameRegister(destination))
                        continue;

                    var key = (operand.Predecessor, phi.Block);
                    if (!_edgeCopies.TryGetValue(key, out var copies))
                    {
                        copies = new List<LirParallelCopy>();
                        _edgeCopies.Add(key, copies);
                    }

                    copies.Add(new LirParallelCopy(destination, source));
                }
            }
        }

        foreach (var pair in _edgeCopies.ToList())
        {
            if (RequiresEdgeSplitForCopies(pair.Key.Source, pair.Key.Target))
                MoveEdgeConstantsBeforeBranch(pair.Key.Source, pair.Key.Target, pair.Value);
        }

        foreach (var pair in _edgeCopies)
        {
            var source = pair.Key.Source;
            var target = pair.Key.Target;
            if (!RequiresEdgeSplitForCopies(source, target))
                continue;

            var name = "edge_" + source.Ordinal.ToString(CultureInfo.InvariantCulture) + "_to_" + target.Ordinal.ToString(CultureInfo.InvariantCulture);
            var split = NewBlock(name, sourceBlock: source, isEdgeSplit: true);
            _edgeSplitBlocks.Add(pair.Key, split);
        }

        // The copies of one edge come behind the landing pad, so every other edge into it needs a block that lands as well
        foreach (ControlFlowBlock landingPad in _edgeSplitBlocks.Keys.Select(static edge => edge.Target).Where(IsLandingPad).Distinct().ToList())
        {
            foreach (ControlFlowBlock source in landingPad.UniquePredecessors)
            {
                if (_blocksByControlFlowBlock.ContainsKey(source) && StillReaches(source, landingPad) && !_edgeSplitBlocks.ContainsKey((source, landingPad)))
                    _edgeSplitBlocks.Add((source, landingPad), NewBlock($"edge_{source.Ordinal}_to_{landingPad.Ordinal}", sourceBlock: source, isEdgeSplit: true));
            }
            _splitLandingPads.Add(landingPad);
        }
    }

    private static bool IsLandingPad(ControlFlowBlock block)
        => block.Statements.Length != 0 && block.Statements[0] is GimpleLandingPadStatement;

    private void EmitLandingPad(LirBlock block, GimpleStatementAnnotations instruction, GimpleLandingPadStatement landingPad)
    {
        GimpleName exception = instruction.Definitions[0].Name, selector = instruction.Definitions[1].Name;
        Emit(block, LirInstructionKind.LandingPad, IsGimpleNameUsed(exception) ? GetRegister(exception) : null, ImmutableArray<LirOperand>.Empty,
            address: null, op: string.Empty, conversionKind: null, callSignature: null,
            parallelCopies: IsGimpleNameUsed(selector) ? [new LirParallelCopy(GetRegister(selector), LirOperand.Void)] : [],
            switchCases: default, target: null, trueTarget: null, falseTarget: null,
            sourceStatement: landingPad, sourceValue: null, sourceInstruction: instruction, valueNumber: null);
    }

    private void TranslateResume(LirBlock block, GimpleStatementAnnotations instruction, GimpleResumeStatement resume)
    {
        LirOperand exception = TryGetExpression(instruction, 0, out GimpleOperandInfo expression) ? EmitValue(block, expression) : EmitValue(block, resume.Exception);
        Emit(block, LirInstructionKind.Call, null, ImmutableArray.Create(EmitValue(block, resume.Function), exception), address: null, op: string.Empty,
            conversionKind: null, callSignature: ((FunctionSymbol)resume.Function.Symbol).FunctionType, parallelCopies: default, switchCases: default,
            target: null, trueTarget: null, falseTarget: null, sourceStatement: resume, sourceValue: null, sourceInstruction: instruction,
            valueNumber: null, treeCode: GimpleTreeCode.CallExpr);
        Emit(block, LirInstructionKind.Unreachable, null, ImmutableArray<LirOperand>.Empty, address: null, op: string.Empty, conversionKind: null,
            callSignature: null, parallelCopies: default, switchCases: default, target: null, trueTarget: null, falseTarget: null,
            sourceStatement: resume, sourceValue: null, sourceInstruction: null, valueNumber: null);
    }

    // Unless its block dominates the branch the phi result is dead on the other side and can take the constant before it
    private void MoveEdgeConstantsBeforeBranch(ControlFlowBlock source, ControlFlowBlock target, List<LirParallelCopy> copies)
    {
        if (target.Dominates(source) || !_gimpleBlocksByControlFlowBlock.TryGetValue(source, out var sourceBlock) ||
            sourceBlock.Statements.Length == 0 || sourceBlock.Statements[^1].Statement is not GimpleCondStatement)
            return;

        for (var i = copies.Count - 1; i >= 0; i--)
        {
            if (copies[i].Source.Kind != LirOperandKind.Immediate)
                continue;
            if (!_edgeConstants.TryGetValue(source, out var constants))
            {
                constants = new List<(LirVirtualRegister Register, LirOperand Value)>();
                _edgeConstants.Add(source, constants);
            }
            constants.Add((copies[i].Destination, copies[i].Source));
            copies.RemoveAt(i);
        }

        if (copies.Count == 0)
            _edgeCopies.Remove((source, target));
    }

    // A load the x86 emitter would fold into the branch stays next to it
    private void EmitEdgeConstants(LirBlock block, ControlFlowBlock source)
    {
        if (!_edgeConstants.TryGetValue(source, out var constants))
            return;

        var start = _instructions.TryGetValue(block, out var emitted) ? emitted.Count : 0;
        foreach (var (register, value) in constants)
        {
            Emit(block, LirInstructionKind.Constant, register, ImmutableArray.Create(value), address: null, op: string.Empty, conversionKind: null,
                callSignature: null, parallelCopies: default, switchCases: default, target: null, trueTarget: null, falseTarget: null,
                sourceStatement: null, sourceValue: null, sourceInstruction: null, valueNumber: null);
        }

        var instructions = _instructions[block];
        if (start != 0 && instructions[start - 1] is LirInstruction load && load.Kind == LirInstructionKind.Load)
        {
            instructions.RemoveAt(start - 1);
            instructions.Add(load);
        }
    }

    // A branch folded after SSA construction leaves the phi an input for an edge nothing takes any more
    private bool StillReaches(ControlFlowBlock source, ControlFlowBlock target)
    {
        if (!_gimpleBlocksByControlFlowBlock.TryGetValue(source, out var block))
            return true;
        foreach (var successor in EnumerateOptimizedSuccessors(block))
        {
            if (ReferenceEquals(successor, target))
                return true;
        }
        return false;
    }

    private bool RequiresEdgeSplitForCopies(ControlFlowBlock source, ControlFlowBlock target)
    {
        if (!_edgeCopies.ContainsKey((source, target)))
            return false;

        return !CanInlineEdgeCopies(source, target);
    }

    private bool CanInlineEdgeCopies(ControlFlowBlock source, ControlFlowBlock target)
    {
        if (!_gimpleBlocksByControlFlowBlock.TryGetValue(source, out var sourceBlock))
            return source.UniqueSuccessors.Length == 1 && ReferenceEquals(source.UniqueSuccessors[0], target);

        var successorCount = 0;
        foreach (var successor in EnumerateOptimizedSuccessors(sourceBlock))
        {
            if (successor.IsExit)
                continue;

            if (!ReferenceEquals(successor, target))
                return false;

            successorCount++;
        }

        if (successorCount != 1)
            return false;

        var terminator = sourceBlock.Statements.Length == 0 ? null : sourceBlock.Statements[^1].Statement;
        return terminator is null or GimpleGotoStatement or GimpleCondStatement;
    }

    private void TranslateBaseBlocks()
    {
        CountSharedSymbols();
        FindDivisionPairs();
        IndexHoistingLoops();
        _symbolBases.Clear();
        _displacedBases.Clear();
        _indexedBases.Clear();
        foreach (var gimpleBlock in _function.Blocks)
        {
            if (!_blocksByControlFlowBlock.TryGetValue(gimpleBlock.ControlFlowBlock, out var block))
                continue;

            _currentBlock = block;
            _currentGimpleBlock = gimpleBlock.ControlFlowBlock;
            _widenedIndices.Clear();
            CountSharedAddressKeys(gimpleBlock);

            if (ReferenceEquals(gimpleBlock.ControlFlowBlock, _controlFlowFunction.Entry))
                EmitEntryParameters(block);

            foreach (var instruction in gimpleBlock.Statements)
            {
                TranslateInstruction(block, instruction);
                if (instruction.Statement is GimpleCallStatement call && call.IsTailCall)
                    break;
            }

            EnsureTerminator(block, gimpleBlock.ControlFlowBlock);
            _currentBlock = null;
            _currentGimpleBlock = null;
        }

        // A preheader translated before its loop got the hoisted values after its jump
        foreach (var preheader in _preheadersWithValues)
        {
            var instructions = _instructions[preheader];
            var jump = instructions.FindLastIndex(static instruction => instruction.Kind == LirInstructionKind.Jump);
            if (jump < 0 || jump == instructions.Count - 1)
                continue;
            var terminator = instructions[jump];
            instructions.RemoveAt(jump);
            instructions.Add(terminator);
        }
    }

    // A block takes values from the preheader of the smallest loop around it; a loop with a call keeps none
    private void IndexHoistingLoops()
    {
        _hoistingLoops.Clear();
        _loopConstants.Clear();
        _loopValueCounts.Clear();
        _preheadersWithValues.Clear();
        if (!TargetRegisterInfo.HoistsLoopValues(_target))
            return;

        var analysis = new NaturalLoopAnalysis(_controlFlowFunction, MaxHoistingLoopAnalysisWork);
        foreach (var loop in analysis.Loops)
        {
            var usable = loop.Preheader is not null && _blocksByControlFlowBlock.ContainsKey(loop.Preheader) && !ContainsCall(loop);
            foreach (var block in loop.Blocks)
                _hoistingLoops.TryAdd(block, usable ? loop : null);
        }
    }

    private bool ContainsCall(NaturalLoop loop)
    {
        foreach (var block in loop.Blocks)
        {
            if (!_gimpleBlocksByControlFlowBlock.TryGetValue(block, out var gimpleBlock))
                continue;
            foreach (var instruction in gimpleBlock.Statements)
            {
                if ((instruction.Flags & GimpleStatementFlags.ContainsCall) != 0 &&
                    !(instruction.Statement is GimpleCallStatement call && call.Function is GimpleSymbolValue callee &&
                      TargetRegisterInfo.IsInlineVectorIntrinsic(_target, callee.Symbol)))
                    return true;
            }
        }

        return false;
    }

    private bool TryGetHoistingLoop(out NaturalLoop loop, out LirBlock preheader)
    {
        loop = null!;
        preheader = null!;
        if (_currentGimpleBlock is null || !_hoistingLoops.TryGetValue(_currentGimpleBlock, out var found) || found is null)
            return false;

        loop = found;
        preheader = _blocksByControlFlowBlock[found.Preheader!];
        return true;
    }

    private bool TryReserveLoopValue(NaturalLoop loop, LirBlock preheader)
    {
        _loopValueCounts.TryGetValue(loop, out var count);
        if (count >= MaxLoopValues)
            return false;

        _loopValueCounts[loop] = count + 1;
        _preheadersWithValues.Add(preheader);
        return true;
    }

    private ImmutableArray<LirOperand> HoistLoopConstants(LirInstructionKind kind, string? op, ImmutableArray<LirOperand> operands)
    {
        if (!TryGetHoistingLoop(out var loop, out var preheader))
            return operands;

        ImmutableArray<LirOperand>.Builder? hoisted = null;
        for (var i = 0; i < operands.Length; i++)
        {
            var constant = operands[i];
            if (!TargetRegisterInfo.MaterializesConstant(_target, kind, op, operands, i))
                continue;

            var key = (loop, constant.Type.Type, LoopConstantKey(constant.Immediate!));
            if (!_loopConstants.TryGetValue(key, out var register))
            {
                if (!TryReserveLoopValue(loop, preheader))
                    continue;
                register = NewVirtualRegister(constant.Type, sourceName: null, valueNumber: null);
                Emit(preheader, LirInstructionKind.Constant, register, ImmutableArray.Create(constant), address: null, op: string.Empty,
                    conversionKind: null, callSignature: null, parallelCopies: default, switchCases: default, target: null, trueTarget: null,
                    falseTarget: null, sourceStatement: null, sourceValue: null, sourceInstruction: null, valueNumber: null);
                _loopConstants.Add(key, register);
            }

            hoisted ??= operands.ToBuilder();
            hoisted[i] = LirOperand.ForRegister(register);
        }

        return hoisted?.ToImmutable() ?? operands;
    }

    // Equals would pool 0.0 with -0.0 and every NaN with every other, so floating constants pool by their bits
    private static object LoopConstantKey(object value)
        => value switch
        {
            double number => ValueTuple.Create(BitConverter.DoubleToInt64Bits(number)),
            float number => ValueTuple.Create(BitConverter.SingleToInt32Bits(number)),
            _ => value,
        };

    private void EmitEntryParameters(LirBlock block)
    {
        var functionType = _function.Symbol?.FunctionType;
        if (functionType is null)
            return;

        for (var i = 0; i < functionType.Parameters.Length; i++)
        {
            var parameter = functionType.Parameters[i];
            if (_indirectParameters.TryGetValue(parameter, out var pointer))
            {
                EmitParameterPart(block, parameter, pointer, 0);
                continue;
            }
            if (_parameterParts.TryGetValue(parameter, out var parts))
            {
                for (var segment = 0; segment < parts.Length; segment++)
                    EmitParameterPart(block, parameter, parts[segment], segment);
                continue;
            }

            var definition = _function.Definitions.FirstOrDefault(d =>
                d.Kind == GimpleDefinitionKind.Entry &&
                ReferenceEquals(d.Parameter, parameter) &&
                d.Name.Variable.Kind != GimpleVariableKind.Memory);

            if (definition is not null && _registersByName.TryGetValue(definition.Name, out var register))
            {
                _function.ValueNumbering.TryGetValueNumber(definition, out var valueNumber);
                Emit(block, LirInstructionKind.Parameter, register, ImmutableArray<LirOperand>.Empty, address: null, op: parameter.Name, conversionKind: null, callSignature: null, parallelCopies: default, switchCases: default, target: null, trueTarget: null, falseTarget: null, sourceStatement: null, sourceValue: null, sourceInstruction: null, valueNumber: valueNumber);
                continue;
            }

            if (_stackSlotsBySymbol.TryGetValue(parameter, out var slot))
            {
                var temporary = NewVirtualRegister(parameter.Type, sourceName: null, valueNumber: null);

                // An aggregate lands in the slot the body reads, with no home of its own in between
                if (GimpleTypes.IsAggregate(parameter.Type))
                {
                    temporary.HomeSlot = slot;
                    Emit(block, LirInstructionKind.Parameter, temporary, ImmutableArray<LirOperand>.Empty, address: null, op: parameter.Name, conversionKind: null, callSignature: null, parallelCopies: default, switchCases: default, target: null, trueTarget: null, falseTarget: null, sourceStatement: null, sourceValue: null, sourceInstruction: null, valueNumber: null);
                    continue;
                }

                Emit(block, LirInstructionKind.Parameter, temporary, ImmutableArray<LirOperand>.Empty, address: null, op: parameter.Name, conversionKind: null, callSignature: null, parallelCopies: default, switchCases: default, target: null, trueTarget: null, falseTarget: null, sourceStatement: null, sourceValue: null, sourceInstruction: null, valueNumber: null);
                Emit(block, LirInstructionKind.Store, null, ImmutableArray.Create(LirOperand.ForRegister(temporary)), LirAddress.ForStackSlot(slot), op: string.Empty, conversionKind: null, callSignature: null, parallelCopies: default, switchCases: default, target: null, trueTarget: null, falseTarget: null, sourceStatement: null, sourceValue: null, sourceInstruction: null, valueNumber: null);
            }
        }
    }

    // The operand picks the ABI segment, or for a parameter passed by reference the pointer to it
    private void EmitParameterPart(LirBlock block, ParameterSymbol parameter, LirVirtualRegister part, int segment)
        => Emit(block, LirInstructionKind.Parameter, part, ImmutableArray.Create(LirOperand.ImmediateValue(segment, new QualifiedType(TypeCatalog.Instance.Int))),
            address: null, op: parameter.Name, conversionKind: null, callSignature: null, parallelCopies: default, switchCases: default,
            target: null, trueTarget: null, falseTarget: null, sourceStatement: null, sourceValue: null, sourceInstruction: null, valueNumber: null);

    private void TranslateEdgeSplitBlocks()
    {
        foreach (var pair in _edgeSplitBlocks)
        {
            var key = pair.Key;
            var block = pair.Value;
            if (_splitLandingPads.Contains(key.Target))
            {
                GimpleStatementAnnotations receiver = _gimpleBlocksByControlFlowBlock[key.Target].Statements[0];
                EmitLandingPad(block, receiver, (GimpleLandingPadStatement)receiver.Statement);
            }
            if (_edgeCopies.TryGetValue(key, out var copies))
                EmitParallelCopies(block, copies);

            Emit(block, LirInstructionKind.Jump, null, ImmutableArray<LirOperand>.Empty, address: null, op: string.Empty, conversionKind: null, callSignature: null, parallelCopies: default, switchCases: default, target: GetBaseBlock(key.Target), trueTarget: null, falseTarget: null, sourceStatement: null, sourceValue: null, sourceInstruction: null, valueNumber: null);
        }
    }

    private void TranslateInstruction(LirBlock block, GimpleStatementAnnotations instruction)
    {
        if (_selectProducers.TryGetValue(instruction, out SelectPlan? early))
        {
            foreach (GimpleStatementAnnotations statement in early.Speculated)
                TranslateInstruction(block, statement);
        }
        _currentInstruction = instruction;
        if (_composedStores.TryGetValue(instruction.Statement, out var composed))
        {
            RecordComposedLeaf(block, instruction, composed.Aggregate, composed.Leaf);
            _currentInstruction = null;
            return;
        }
        if (_composedZeros.TryGetValue(instruction.Statement, out var zeroed))
        {
            BeginComposedBlock(zeroed);
            for (var i = 0; i < zeroed.Leaves.Length; i++)
                zeroed.Values[i] = LirOperand.ImmediateValue(GimpleTypes.IsFloating(zeroed.Leaves[i].Type) ? 0.0 : 0L, zeroed.Leaves[i].Type);
            _currentInstruction = null;
            return;
        }
        if (_composedCopies.TryGetValue(instruction.Statement, out var copied))
        {
            EmitComposedCopy(block, instruction, (GimpleAssignStatement)instruction.Statement, copied);
            _currentInstruction = null;
            return;
        }

        switch (instruction.Statement)
        {
            case GimpleDeclarationStatement declaration:
                if (_options.KeepNops)
                    EmitNop(block, declaration);
                break;

            case GimpleAssignStatement assign:
                TranslateAssign(block, instruction, assign);
                break;

            case GimpleVectorStatement vector when _fusedSums.TryGetValue(instruction, out FusedProduct fused):
                EmitMultiplyAdd(block, instruction, fused, GetRegister(vector.Result!), vector);
                break;

            case GimpleVectorStatement vector:
                if (vector.Result is not null && !IsGimpleNameUsed(vector.Result))
                    break;
                Emit(block, LirInstructionKind.Vector, vector.Result is null ? null : GetRegister(vector.Result),
                    instruction.Operands.Select(operand => EmitValue(block, operand)).ToImmutableArray(),
                    address: null, op: string.Empty, conversionKind: null, callSignature: null,
                    parallelCopies: default, switchCases: default, target: null, trueTarget: null, falseTarget: null,
                    sourceStatement: vector, sourceValue: null, sourceInstruction: instruction, valueNumber: null, treeCode: vector.Code,
                    vectorOperation: vector.Operation, vectorType: vector.VectorType);
                break;

            case GimpleCallStatement call:
                TranslateCall(block, instruction, call);
                break;

            case GimpleLandingPadStatement landingPad:
                _hasLandingPads = true;
                if (!_splitLandingPads.Contains(instruction.Block))
                    EmitLandingPad(block, instruction, landingPad);
                break;

            case GimpleResumeStatement resume:
                TranslateResume(block, instruction, resume);
                break;

            case GimpleGotoStatement gotoStatement:
                if (_controlFlowFunction.TryGetBlock(gotoStatement.Target, out var gotoTarget) && gotoTarget is not null)
                {
                    if (ThreadedTarget(instruction.Block, gotoTarget) is ControlFlowBlock threaded)
                        EmitThreadedJump(block, instruction.Block, gotoTarget, threaded, gotoStatement, instruction);
                    else
                        EmitJumpToControlFlowTarget(block, instruction.Block, gotoTarget, gotoStatement, instruction);
                }
                else
                    EmitJump(block, instruction.Block, gotoStatement.Target, gotoStatement);
                break;

            case GimpleCondStatement conditional:
                EmitEdgeConstants(block, instruction.Block);
                if (GetSelectPlan(instruction.Block) is SelectPlan plan)
                {
                    EmitSelectRegion(block, plan);
                    EmitJumpToControlFlowTarget(block, instruction.Block, plan.Join, conditional, instruction);
                }
                else
                {
                    TranslateCond(block, instruction, conditional);
                }
                break;

            case GimpleSwitchStatement switchStatement:
                TranslateSwitch(block, instruction, switchStatement);
                break;

            case GimpleIndirectGotoStatement indirectGoto:
                TranslateIndirectGoto(block, instruction, indirectGoto);
                break;

            case GimpleReturnStatement returnStatement:
                TranslateReturn(block, instruction, returnStatement);
                break;

            case GimpleAsmStatement asmStatement:
                TranslateAsm(block, instruction, asmStatement);
                break;

            case GimpleNopStatement nop:
                if (_options.KeepNops)
                    EmitNop(block, nop);
                break;

            default:
                _problems.Add(new LirProblem(LirProblemKind.UnsupportedNode, instruction.Block, instruction.Statement, "Unsupported GIMPLE statement in LIR lowering: " + instruction.Statement.Kind));
                if (_options.KeepNops)
                    EmitNop(block, instruction.Statement);
                break;
        }

        _currentInstruction = null;
    }

    private void TranslateAssign(LirBlock block, GimpleStatementAnnotations instruction, GimpleAssignStatement assign)
    {
        var definition = GetPrimaryDefinition(instruction);
        var operandStart = definition is null ? 1 : 0;

        if (assign.IsConstructor)
        {
            TranslateConstructor(block, instruction, assign, definition);
            return;
        }

        // A read of a volatile object counts as a memory write here and happens even when nothing uses the value
        if (definition is not null && !IsGimpleNameUsed(definition.Name) && (instruction.Flags & GimpleStatementFlags.WritesMemory) == 0 ||
            _answeredDivisions.Contains(instruction))
            return;

        var destination = definition is null ? null : GetRegister(definition.Name);
        if (definition is null &&
            assign.RhsClass == GimpleRhsClass.Single &&
            assign.Operands.Length != 0 &&
            TryEmitAggregateInPlace(block, instruction, operandStart, assign.Operands[0], out var inPlace))
        {
            var inPlaceAddress = TryGetExpression(instruction, 0, out var lhsExpression)
                ? EmitAddress(block, lhsExpression)
                : EmitAddress(block, assign.Lhs);
            Emit(block, LirInstructionKind.Store, null, ImmutableArray.Create(inPlace), inPlaceAddress, op: string.Empty, conversionKind: null, callSignature: null, parallelCopies: default, switchCases: default, target: null, trueTarget: null, falseTarget: null, sourceStatement: assign, sourceValue: assign.Op1, sourceInstruction: instruction, valueNumber: null);
            return;
        }

        var value = _parameterLeafReads.TryGetValue(assign, out var read)
            ? EmitParameterLeaf(block, read.Parameter, read.Parts, read.Leaf)
            : EmitRhs(block, instruction, assign, operandStart, destination);

        if (IsVoid(assign.Lhs.Type) || value.Kind == LirOperandKind.Void || IsVoid(value.Type))
            return;

        if (definition is not null && destination is not null)
        {
            if (value.ReferencesSameRegister(destination))
                return;

            _function.ValueNumbering.TryGetValueNumber(definition, out var definitionValueNumber);
            Emit(block, LirInstructionKind.Copy, destination, ImmutableArray.Create(value), address: null, op: string.Empty, conversionKind: null, callSignature: null, parallelCopies: default, switchCases: default, target: null, trueTarget: null, falseTarget: null, sourceStatement: assign, sourceValue: assign.Op1, sourceInstruction: instruction, valueNumber: definitionValueNumber);
            return;
        }

        var address = TryGetExpression(instruction, 0, out var addressExpression)
            ? EmitAddress(block, addressExpression)
            : EmitAddress(block, assign.Lhs);

        Emit(block, LirInstructionKind.Store, null, ImmutableArray.Create(value), address, op: string.Empty, conversionKind: null, callSignature: null, parallelCopies: default, switchCases: default, target: null, trueTarget: null, falseTarget: null, sourceStatement: assign, sourceValue: assign.Op1, sourceInstruction: instruction, valueNumber: null);
    }

    /// <summary>Selects the instruction that computes an assignment right-hand side</summary>
    private LirOperand EmitRhs(
        LirBlock block,
        GimpleStatementAnnotations instruction,
        GimpleAssignStatement assign,
        int operandStart,
        LirVirtualRegister? destination)
    {
        switch (assign.RhsClass)
        {
            case GimpleRhsClass.Single:
                return EmitOperand(block, instruction, assign, operandStart, destination);

            case GimpleRhsClass.Unary:
                return EmitUnaryRhs(block, instruction, assign, operandStart, destination);

            case GimpleRhsClass.Binary:
                return EmitBinaryRhs(block, instruction, assign, operandStart, destination);

            default:
                _problems.Add(new LirProblem(
                    LirProblemKind.UnsupportedNode,
                    instruction.Block,
                    assign,
                    "Unsupported GIMPLE assignment subcode in LIR lowering: " + GimpleOperators.Name(assign.Subcode)));
                return LirOperand.Undefined(null, assign.Lhs.Type);
        }
    }

    private LirOperand EmitOperand(
        LirBlock block,
        GimpleStatementAnnotations instruction,
        GimpleAssignStatement assign,
        int index,
        LirVirtualRegister? destination)
    {
        return TryGetExpression(instruction, index, out var expression)
            ? EmitValue(block, expression, destination: destination)
            : EmitValue(block, assign.Operands[0], expression: null, destination: destination);
    }

    private LirOperand EmitUnaryRhs(
        LirBlock block,
        GimpleStatementAnnotations instruction,
        GimpleAssignStatement assign,
        int operandStart,
        LirVirtualRegister? destination)
    {
        var operandExpression = TryGetExpression(instruction, operandStart, out var rewritten) ? rewritten : null;
        var operand = operandExpression is null
            ? EmitValue(block, assign.Operands[0])
            : EmitValue(block, operandExpression);

        if (IsVoid(assign.Lhs.Type))
            return LirOperand.Void;

        var result = GetResultRegister(assign.Lhs.Type, GetDefinitionValueNumber(instruction), destination);

        if (WideInteger.Routine(_target, assign.Subcode, operand.Type, result.Type) is string wideRoutine)
        {
            EmitSoftFloatCall(block, instruction, wideRoutine, result.Type, result, GetDefinitionValueNumber(instruction), (operand, operand.Type));
            return LirOperand.ForRegister(result);
        }
        if (assign.Subcode != GimpleTreeCode.ViewConvertExpr && SoftFloat.NeedsRoutine(_target, assign.Operands[0].Type, assign.Lhs.Type) &&
            TryEmitSoftFloatUnary(block, instruction, assign, operand, result))
        {
            return LirOperand.ForRegister(result);
        }

        if (GimpleOperators.IsConversion(assign.Subcode))
        {
            var kind = assign.Subcode == GimpleTreeCode.ViewConvertExpr
                ? LirInstructionKind.Cast
                : LirInstructionKind.Convert;

            Emit(block, kind, result, ImmutableArray.Create(operand), address: null, op: GimpleOperators.Name(assign.Subcode),
                conversionKind: ConversionKindOf(assign.Subcode), callSignature: null, parallelCopies: default, switchCases: default,
                target: null, trueTarget: null, falseTarget: null, sourceStatement: assign, sourceValue: assign.Op1,
                sourceInstruction: instruction, valueNumber: GetDefinitionValueNumber(instruction), treeCode: assign.Subcode);
            return LirOperand.ForRegister(result);
        }

        Emit(block, LirInstructionKind.Unary, result, ImmutableArray.Create(operand), address: null, op: GimpleOperators.Spelling(assign.Subcode),
            conversionKind: null, callSignature: null, parallelCopies: default, switchCases: default, target: null, trueTarget: null,
            falseTarget: null, sourceStatement: assign, sourceValue: assign.Op1, sourceInstruction: instruction,
            valueNumber: GetDefinitionValueNumber(instruction), treeCode: assign.Subcode);
        return LirOperand.ForRegister(result);
    }

    private LirOperand EmitBinaryRhs(
        LirBlock block,
        GimpleStatementAnnotations instruction,
        GimpleAssignStatement assign,
        int operandStart,
        LirVirtualRegister? destination)
    {
        if (_fusedSums.TryGetValue(instruction, out FusedProduct fused))
        {
            LirVirtualRegister sum = GetResultRegister(assign.Lhs.Type, GetDefinitionValueNumber(instruction), destination);
            EmitMultiplyAdd(block, instruction, fused, sum, vector: null);
            return LirOperand.ForRegister(sum);
        }
        if (_scaledSums.TryGetValue(instruction, out ScaledSum scaled))
        {
            LirVirtualRegister sum = GetResultRegister(assign.Lhs.Type, GetDefinitionValueNumber(instruction), destination);
            EmitScaledSum(block, instruction, scaled, sum);
            return LirOperand.ForRegister(sum);
        }

        var leftExpression = TryGetExpression(instruction, operandStart, out var rewrittenLeft) ? rewrittenLeft : null;
        var rightExpression = TryGetExpression(instruction, operandStart + 1, out var rewrittenRight) ? rewrittenRight : null;
        var left = leftExpression is null ? EmitValue(block, assign.Operands[0]) : EmitValue(block, leftExpression);
        var right = rightExpression is null ? EmitValue(block, assign.Operands[1]) : EmitValue(block, rightExpression);

        if (IsVoid(assign.Lhs.Type))
            return LirOperand.Void;

        var result = GetResultRegister(assign.Lhs.Type, GetDefinitionValueNumber(instruction), destination);
        if (_divisionPartners.TryGetValue(instruction, out var partner))
            EmitDivisionPair(block, instruction, left, right, result, partner);
        else
            EmitBinary(block, instruction, assign.Subcode, left, right, result, GetDefinitionValueNumber(instruction));
        return LirOperand.ForRegister(result);
    }

    private void EmitBinary(LirBlock block, GimpleStatementAnnotations instruction, GimpleTreeCode code, LirOperand left, LirOperand right,
        LirVirtualRegister result, ValueNumber? valueNumber)
    {
        var assign = (GimpleAssignStatement)instruction.Statement;
        if (TryEmitPowerOfTwoArithmetic(block, instruction, code, assign.Operands[0].Type, left, right, result, valueNumber))
            return;
        if (WideInteger.Routine(_target, code, left.Type, result.Type) is string wideRoutine && !WideInteger.ExpandsConstant(_target, code, right))
        {
            if (code is GimpleTreeCode.LshiftExpr or GimpleTreeCode.RshiftExpr)
                right = EmitSoftFloatStep(block, instruction, LirInstructionKind.Convert, GimpleTreeCode.NopExpr, new QualifiedType(TypeCatalog.Instance.Int), null, null, right);
            EmitSoftFloatCall(block, instruction, wideRoutine, result.Type, result, valueNumber, (left, left.Type), (right, right.Type));
            return;
        }
        // Only a shift may have an operand wider than its result, and a register holds every count that is defined
        if (code is GimpleTreeCode.LshiftExpr or GimpleTreeCode.RshiftExpr && _target.SizeOf(right.Type) > _target.RegisterSize && _target.SizeOf(result.Type) <= _target.RegisterSize)
        {
            var countType = new QualifiedType(TypeCatalog.Instance.Int);
            right = right.Kind == LirOperandKind.Immediate
                ? LirOperand.ImmediateValue((long)(IntegerConstantEvaluator.Bits128(right.Immediate) & 0xff), countType)
                : EmitSoftFloatStep(block, instruction, LirInstructionKind.Convert, GimpleTreeCode.NopExpr, countType, null, null, right);
        }
        // An address wraps at the width of a pointer, so an index has no use for the bits above it
        if (result.Type.Type is PointerType && GimpleTypes.IsIntegerLike(right.Type) && right.Kind == LirOperandKind.Register && _target.SizeOf(right.Type) > _target.PointerSize)
            right = EmitSoftFloatStep(block, instruction, LirInstructionKind.Convert, GimpleTreeCode.NopExpr, new QualifiedType(TypeCatalog.Instance.Int), null, null, right);
        if (SoftFloat.Involves(_target, assign.Operands[0].Type, assign.Operands[1].Type) &&
            TryEmitSoftFloatBinary(block, instruction, code, assign.Operands[0].Type, left, right, result, valueNumber))
        {
            return;
        }

        Emit(block, LirInstructionKind.Binary, result, ImmutableArray.Create(left, right), address: null,
            op: GimpleOperators.Spelling(code), conversionKind: null, callSignature: null, parallelCopies: default,
            switchCases: default, target: null, trueTarget: null, falseTarget: null, sourceStatement: assign,
            sourceValue: assign.Op1, sourceInstruction: instruction, valueNumber: valueNumber, treeCode: code);
    }

    // A power-of-two factor or divisor becomes shifts, with a bias that rounds a negative dividend toward zero
    private bool TryEmitPowerOfTwoArithmetic(LirBlock block, GimpleStatementAnnotations instruction, GimpleTreeCode code, QualifiedType type,
        LirOperand left, LirOperand right, LirVirtualRegister result, ValueNumber? valueNumber)
    {
        if (code == GimpleTreeCode.MultExpr && left.Kind == LirOperandKind.Immediate && right.Kind != LirOperandKind.Immediate)
            (left, right) = (right, left);
        if (code is not (GimpleTreeCode.MultExpr or GimpleTreeCode.TruncDivExpr or GimpleTreeCode.TruncModExpr or GimpleTreeCode.ExactDivExpr) ||
            !GimpleTypes.IsIntegerLike(type) || !LirStrengthReduction.TryGetPowerOfTwo(right, type, _target, out int shift, out bool negative))
        {
            return false;
        }

        var countType = new QualifiedType(TypeCatalog.Instance.Int);
        LirOperand shiftCount = LirOperand.ImmediateValue(shift, countType);
        bool remainder = code == GimpleTreeCode.TruncModExpr;
        bool exact = code == GimpleTreeCode.ExactDivExpr;
        if (code == GimpleTreeCode.MultExpr || !GimpleTypes.IsSigned(type, _target) || exact && !negative)
        {
            if (code == GimpleTreeCode.MultExpr && negative)
                return false;
            GimpleTreeCode reduced = code == GimpleTreeCode.MultExpr ? GimpleTreeCode.LshiftExpr : remainder ? GimpleTreeCode.BitAndExpr : GimpleTreeCode.RshiftExpr;
            LirOperand operand = remainder ? Mask((Int128.One << shift) - 1) : shiftCount;
            EmitSoftFloatStep(block, instruction, LirInstructionKind.Binary, reduced, type, result, valueNumber, left, operand);
            return true;
        }

        // A signed quotient or remainder takes one bytecode dispatch as a division and four as shifts, but a wide one is a call
        if (_target.IsRegisterBytecode && _target.SizeOf(type) <= 8)
            return false;

        LirOperand biased = exact ? left : EmitSignedDivisionBias(block, instruction, type, left, shift);
        if (remainder)
        {
            LirOperand truncated = EmitSoftFloatStep(block, instruction, LirInstructionKind.Binary, GimpleTreeCode.BitAndExpr, type, null, null,
                biased, Mask(-(Int128.One << shift)));
            EmitSoftFloatStep(block, instruction, LirInstructionKind.Binary, GimpleTreeCode.MinusExpr, type, result, valueNumber, left, truncated);
            return true;
        }

        if (!negative)
        {
            EmitSoftFloatStep(block, instruction, LirInstructionKind.Binary, GimpleTreeCode.RshiftExpr, type, result, valueNumber, biased, shiftCount);
            return true;
        }

        LirOperand quotient = EmitSoftFloatStep(block, instruction, LirInstructionKind.Binary, GimpleTreeCode.RshiftExpr, type, null, null, biased, shiftCount);
        EmitSoftFloatStep(block, instruction, LirInstructionKind.Binary, GimpleTreeCode.MinusExpr, type, result, valueNumber,
            LirOperand.ImmediateValue(0L, type), quotient);
        return true;

        LirOperand Mask(Int128 bits)
            => LirOperand.ImmediateValue(_target.SizeOf(type) == 16 ? (object)bits : unchecked((long)bits), type);
    }

    private LirOperand EmitSignedDivisionBias(LirBlock block, GimpleStatementAnnotations instruction, QualifiedType type, LirOperand dividend, int shift)
    {
        var countType = new QualifiedType(TypeCatalog.Instance.Int);
        int bits = _target.SizeOf(type) * 8;
        QualifiedType unsignedType = UnsignedOfSize(bits / 8);
        LirOperand signBits = shift == 1
            ? dividend
            : EmitSoftFloatStep(block, instruction, LirInstructionKind.Binary, GimpleTreeCode.RshiftExpr, type, null, null,
                dividend, LirOperand.ImmediateValue(bits - 1, countType));
        LirOperand unsignedSign = EmitSoftFloatStep(block, instruction, LirInstructionKind.Convert, GimpleTreeCode.NopExpr, unsignedType, null, null, signBits);
        LirOperand unsignedBias = EmitSoftFloatStep(block, instruction, LirInstructionKind.Binary, GimpleTreeCode.RshiftExpr, unsignedType, null, null,
            unsignedSign, LirOperand.ImmediateValue(bits - shift, countType));
        LirOperand bias = EmitSoftFloatStep(block, instruction, LirInstructionKind.Convert, GimpleTreeCode.NopExpr, type, null, null, unsignedBias);
        return EmitSoftFloatStep(block, instruction, LirInstructionKind.Binary, GimpleTreeCode.PlusExpr, type, null, null, dividend, bias);
    }

    private bool TryEmitSoftFloatBinary(LirBlock block, GimpleStatementAnnotations instruction, GimpleTreeCode code, QualifiedType operandType,
        LirOperand left, LirOperand right, LirVirtualRegister result, ValueNumber? valueNumber)
    {
        if (SoftFloat.Arithmetic(_target, code, operandType) is string routine)
        {
            EmitSoftFloatCall(block, instruction, routine, operandType, result, valueNumber, (left, operandType), (right, operandType));
            return true;
        }

        if (SoftFloat.Comparison(_target, code, operandType) is null)
            return false;

        LirOperand outcome = EmitSoftFloatComparison(block, instruction, code, operandType, left, right);
        EmitSoftFloatStep(block, instruction, LirInstructionKind.Binary, code, result.Type, result, valueNumber,
            outcome, LirOperand.ImmediateValue(0, outcome.Type));
        return true;
    }

    private bool TryEmitSoftFloatUnary(LirBlock block, GimpleStatementAnnotations instruction, GimpleAssignStatement assign, LirOperand operand,
        LirVirtualRegister result)
    {
        QualifiedType source = assign.Operands[0].Type;
        ValueNumber? valueNumber = GetDefinitionValueNumber(instruction);
        if (assign.Subcode == GimpleTreeCode.TruthNotExpr ||
            GimpleOperators.IsConversion(assign.Subcode) && ValueRangeTable.IsBool(assign.Lhs.Type))
        {
            GimpleTreeCode code = assign.Subcode == GimpleTreeCode.TruthNotExpr ? GimpleTreeCode.EqExpr : GimpleTreeCode.NeExpr;
            LirOperand outcome = EmitSoftFloatComparison(block, instruction, code, source, operand, LirOperand.ImmediateValue(0.0, source));
            EmitSoftFloatStep(block, instruction, LirInstructionKind.Binary, code, result.Type, result, valueNumber,
                outcome, LirOperand.ImmediateValue(0, outcome.Type));
            return true;
        }

        if (assign.Subcode == GimpleTreeCode.NegateExpr)
        {
            LirOperand image = EmitSoftFloatImage(block, instruction, operand, source);
            LirOperand flipped = EmitSoftFloatStep(block, instruction, LirInstructionKind.Binary, GimpleTreeCode.BitXorExpr, image.Type, null, null,
                image, ImageConstant(image.Type, SignBit(image.Type)));
            EmitSoftFloatStep(block, instruction, LirInstructionKind.Cast, GimpleTreeCode.ViewConvertExpr, source, result, valueNumber, flipped);
            return true;
        }

        if (!GimpleOperators.IsConversion(assign.Subcode) ||
            SoftFloat.Conversion(_target, source, assign.Lhs.Type, out QualifiedType argumentType, out QualifiedType resultType) is not string routine)
        {
            return false;
        }

        LirOperand argument = SameType(source, argumentType)
            ? operand
            : EmitSoftFloatStep(block, instruction, LirInstructionKind.Convert, GimpleTreeCode.NopExpr, argumentType, null, null, operand);
        if (SameType(resultType, assign.Lhs.Type))
        {
            EmitSoftFloatCall(block, instruction, routine, resultType, result, valueNumber, (argument, argumentType));
            return true;
        }

        LirVirtualRegister converted = EmitSoftFloatCall(block, instruction, routine, resultType, null, null, (argument, argumentType));
        EmitSoftFloatStep(block, instruction, LirInstructionKind.Convert, GimpleTreeCode.NopExpr, assign.Lhs.Type, result, valueNumber,
            LirOperand.ForRegister(converted));
        return true;
    }

    private LirOperand EmitSoftFloatComparison(LirBlock block, GimpleStatementAnnotations instruction, GimpleTreeCode code, QualifiedType type,
        LirOperand left, LirOperand right)
    {
        if (code is GimpleTreeCode.EqExpr or GimpleTreeCode.NeExpr && (IsFloatingZero(left) || IsFloatingZero(right)))
        {
            LirOperand image = EmitSoftFloatImage(block, instruction, IsFloatingZero(right) ? left : right, type);
            return EmitSoftFloatStep(block, instruction, LirInstructionKind.Binary, GimpleTreeCode.BitAndExpr, image.Type, null, null,
                image, ImageConstant(image.Type, SignBit(image.Type) - 1));
        }

        string routine = SoftFloat.Comparison(_target, code, type)
            ?? throw new NotSupportedException("No software comparison exists for " + GimpleOperators.Name(code) + ".");
        QualifiedType integer = TypeCatalog.Instance.Builtin(BuiltinTypeKind.Int);
        return LirOperand.ForRegister(EmitSoftFloatCall(block, instruction, routine, integer, null, null, (left, type), (right, type)));
    }

    // The sign is the top bit of the image, so a negation flips it and a test against zero masks it off without a call
    private LirOperand EmitSoftFloatImage(LirBlock block, GimpleStatementAnnotations instruction, LirOperand value, QualifiedType type)
        => EmitSoftFloatStep(block, instruction, LirInstructionKind.Cast, GimpleTreeCode.ViewConvertExpr, UnsignedOfSize(_target.SizeOf(type)),
            null, null, value);

    private ulong SignBit(QualifiedType image)
        => 1UL << (_target.SizeOf(image) * 8 - 1);

    private LirOperand ImageConstant(QualifiedType image, ulong value)
        => LirOperand.ImmediateValue(_target.SizeOf(image) == 8 ? value : (object)(uint)value, image);

    private static bool IsFloatingZero(LirOperand operand)
        => operand.Kind == LirOperandKind.Immediate && operand.Immediate is not (null or string) &&
           Convert.ToDouble(operand.Immediate, CultureInfo.InvariantCulture) == 0.0;

    private LirOperand EmitSoftFloatStep(LirBlock block, GimpleStatementAnnotations instruction, LirInstructionKind kind, GimpleTreeCode code,
        QualifiedType type, LirVirtualRegister? destination, ValueNumber? valueNumber, params LirOperand[] operands)
    {
        LirVirtualRegister result = destination ?? NewVirtualRegister(type, sourceName: null, valueNumber: null);
        bool binary = kind == LirInstructionKind.Binary;
        Emit(block, kind, result, ImmutableArray.Create(operands), address: null,
            op: binary ? GimpleOperators.Spelling(code) : GimpleOperators.Name(code), conversionKind: binary ? null : ConversionKindOf(code),
            callSignature: null, parallelCopies: default, switchCases: default, target: null, trueTarget: null, falseTarget: null,
            sourceStatement: instruction.Statement, sourceValue: null, sourceInstruction: instruction, valueNumber: valueNumber, treeCode: code);
        return LirOperand.ForRegister(result);
    }

    private LirVirtualRegister EmitSoftFloatCall(LirBlock block, GimpleStatementAnnotations instruction, string name, QualifiedType returnType,
        LirVirtualRegister? destination, ValueNumber? valueNumber, params (LirOperand Value, QualifiedType Type)[] arguments)
    {
        if (!_softFloatRoutines.TryGetValue(name, out FunctionSymbol? routine))
        {
            var parameters = ImmutableArray.CreateBuilder<ParameterSymbol>(arguments.Length);
            foreach ((LirOperand _, QualifiedType type) in arguments)
                parameters.Add(new ParameterSymbol(string.Empty, type, declaringSyntax: null));
            FunctionType signature = TypeCatalog.Instance.FunctionReturning(returnType, parameters.MoveToImmutable(), hasPrototype: true, isVariadic: false);
            routine = new FunctionSymbol(name, new QualifiedType(signature), StorageClass.Extern, FunctionSpecifiers.None, isDefinition: false,
                declaringSyntax: null);
            _softFloatRoutines.Add(name, routine);
        }

        var operands = ImmutableArray.CreateBuilder<LirOperand>(arguments.Length + 1);
        operands.Add(LirOperand.ForSymbol(routine, new QualifiedType(TypeCatalog.Instance.PointerTo(routine.Type))));
        foreach ((LirOperand value, QualifiedType _) in arguments)
            operands.Add(value);
        LirVirtualRegister result = destination ?? NewVirtualRegister(returnType, sourceName: null, valueNumber: null);
        Emit(block, LirInstructionKind.Call, result, operands.MoveToImmutable(), address: null, op: string.Empty, conversionKind: null,
            callSignature: routine.FunctionType, parallelCopies: default, switchCases: default, target: null, trueTarget: null, falseTarget: null,
            sourceStatement: instruction.Statement, sourceValue: null, sourceInstruction: instruction, valueNumber: valueNumber,
            treeCode: GimpleTreeCode.CallExpr);
        _symbolBases.Clear();
        _displacedBases.Clear();
        _indexedBases.Clear();
        return result;
    }

    // x86 divides once for an adjacent quotient and remainder; elsewhere the remainder is a - q*b
    private void EmitDivisionPair(LirBlock block, GimpleStatementAnnotations instruction, LirOperand left, LirOperand right,
        LirVirtualRegister result, GimpleStatementAnnotations partner)
    {
        var partnerResult = GetRegister(GetPrimaryDefinition(partner)!.Name);
        var quotientFirst = ((GimpleAssignStatement)instruction.Statement).Subcode == GimpleTreeCode.TruncDivExpr;
        var (quotient, quotientSource) = quotientFirst ? (result, instruction) : (partnerResult, partner);
        var (remainder, remainderSource) = quotientFirst ? (partnerResult, partner) : (result, instruction);
        EmitBinary(block, quotientSource, GimpleTreeCode.TruncDivExpr, left, right, quotient, GetDefinitionValueNumber(quotientSource));
        if (TargetRegisterInfo.IsX86(_target) && _target.SizeOf(left.Type) <= 8)
        {
            EmitBinary(block, remainderSource, GimpleTreeCode.TruncModExpr, left, right, remainder, GetDefinitionValueNumber(remainderSource));
            return;
        }

        var product = NewVirtualRegister(remainder.Type, sourceName: null, valueNumber: null);
        EmitBinary(block, remainderSource, GimpleTreeCode.MultExpr, LirOperand.ForRegister(quotient), right, product, valueNumber: null);
        EmitBinary(block, remainderSource, GimpleTreeCode.MinusExpr, left, LirOperand.ForRegister(product), remainder,
            GetDefinitionValueNumber(remainderSource));
    }

    private void FindDivisionPairs()
    {
        _divisionPartners.Clear();
        _answeredDivisions.Clear();
        if (_target.IsRegisterBytecode)
            return;

        var divisions = new Dictionary<(GimpleName Dividend, object Divisor), List<(GimpleStatementAnnotations Instruction, int Index)>>();
        foreach (var gimpleBlock in _function.Blocks)
        {
            if (!_blocksByControlFlowBlock.ContainsKey(gimpleBlock.ControlFlowBlock))
                continue;
            for (var i = 0; i < gimpleBlock.Statements.Length; i++)
            {
                var instruction = gimpleBlock.Statements[i];
                if (!TryGetDivisionKey(instruction, out var key))
                    continue;
                if (!divisions.TryGetValue(key, out var list))
                    divisions.Add(key, list = new List<(GimpleStatementAnnotations, int)>());
                list.Add((instruction, i));
            }
        }

        foreach (var list in divisions.Values)
        {
            for (var i = 0; i < list.Count; i++)
            {
                for (var j = i + 1; j < list.Count; j++)
                {
                    var (first, firstIndex) = list[i];
                    var (second, secondIndex) = list[j];
                    var firstAssign = (GimpleAssignStatement)first.Statement;
                    var secondAssign = (GimpleAssignStatement)second.Statement;
                    if (IsPaired(first) || IsPaired(second) || firstAssign.Subcode == secondAssign.Subcode ||
                        !SameType(firstAssign.Lhs.Type, secondAssign.Lhs.Type))
                        continue;
                    if (Precedes(first.Block, firstIndex, second.Block, secondIndex))
                        Pair(first, second);
                    else if (Precedes(second.Block, secondIndex, first.Block, firstIndex))
                        Pair(second, first);
                }
            }
        }
    }

    private bool IsPaired(GimpleStatementAnnotations instruction)
        => _divisionPartners.ContainsKey(instruction) || _answeredDivisions.Contains(instruction);

    private void Pair(GimpleStatementAnnotations earlier, GimpleStatementAnnotations later)
    {
        _divisionPartners.Add(earlier, later);
        _answeredDivisions.Add(later);
    }

    private static bool Precedes(ControlFlowBlock block, int index, ControlFlowBlock other, int otherIndex)
        => ReferenceEquals(block, other) ? index < otherIndex : block.Dominates(other);

    private bool TryGetDivisionKey(GimpleStatementAnnotations instruction, out (GimpleName Dividend, object Divisor) key)
    {
        key = default;
        if (instruction.Statement is not GimpleAssignStatement assign || assign.RhsClass != GimpleRhsClass.Binary ||
            assign.Subcode is not (GimpleTreeCode.TruncDivExpr or GimpleTreeCode.TruncModExpr) ||
            GetPrimaryDefinition(instruction) is not GimpleDefinition definition || !IsGimpleNameUsed(definition.Name) ||
            instruction.Operands.Length != 2 || instruction.Operands[0].Name is not GimpleName dividend ||
            !GimpleTypes.IsIntegerLike(assign.Lhs.Type) || _target.SizeOf(assign.Lhs.Type) > _target.RegisterSize && !WideInteger.HasNativeWords(_target))
            return false;

        var divisor = instruction.Operands[1];
        if (divisor.Name is GimpleName name)
        {
            key = (dividend, name);
            return true;
        }
        if (divisor.Original is not GimpleConstantValue constant || constant.Value is string)
            return false;
        UInt128 value = IntegerConstantEvaluator.Bits128(constant.Value);
        UInt128 magnitude = unchecked((Int128)value) < 0 ? unchecked(UInt128.Zero - value) : value;
        if (magnitude == 0 || UInt128.IsPow2(magnitude))
            return false;
        key = (dividend, value);
        return true;
    }

    private void TranslateConstructor(
        LirBlock block,
        GimpleStatementAnnotations instruction,
        GimpleAssignStatement assign,
        GimpleDefinition? definition)
    {
        if (definition is not null)
        {
            var destination = GetRegister(definition.Name);
            _function.ValueNumbering.TryGetValueNumber(definition, out var valueNumber);
            Emit(block, LirInstructionKind.Zero, destination, ImmutableArray<LirOperand>.Empty, address: null, op: string.Empty, conversionKind: null, callSignature: null, parallelCopies: default, switchCases: default, target: null, trueTarget: null, falseTarget: null, sourceStatement: assign, sourceValue: null, sourceInstruction: instruction, valueNumber: valueNumber);
            return;
        }

        var address = TryGetExpression(instruction, 0, out var addressExpression)
            ? EmitAddress(block, addressExpression)
            : EmitAddress(block, assign.Lhs);
        var size = _target.SizeOf(assign.Lhs.Type);
        Emit(block, LirInstructionKind.ZeroMemory, null, ImmutableArray.Create(LirOperand.ImmediateValue(size, TypeCatalog.Instance.Builtin(BuiltinTypeKind.Int))), address, op: string.Empty, conversionKind: null, callSignature: null, parallelCopies: default, switchCases: default, target: null, trueTarget: null, falseTarget: null, sourceStatement: assign, sourceValue: null, sourceInstruction: instruction, valueNumber: null);
    }

    private void TranslateCall(LirBlock block, GimpleStatementAnnotations instruction, GimpleCallStatement call)
    {
        if (call.IsTailCall)
        {
            EmitCall(block, instruction, call, functionIndex: 0, destination: null);
            return;
        }

        var definition = GetPrimaryDefinition(instruction);
        var hasLhsAddress = call.Lhs is not null && definition is null;
        var functionIndex = hasLhsAddress ? 1 : 0;

        var destination = definition is not null && IsGimpleNameUsed(definition.Name)
            ? GetRegister(definition.Name)
            : null;
        var home = hasLhsAddress ? TryGetCallResultHome(block, call) : null;

        var value = EmitCall(block, instruction, call, functionIndex, destination ?? home);

        if (call.Lhs is null || value.Kind == LirOperandKind.Void || IsVoid(call.Type) || home is not null)
            return;

        if (definition is not null)
        {
            if (destination is null || value.ReferencesSameRegister(destination))
                return;

            _function.ValueNumbering.TryGetValueNumber(definition, out var valueNumber);
            Emit(block, LirInstructionKind.Copy, destination, ImmutableArray.Create(value), address: null, op: string.Empty, conversionKind: null, callSignature: null, parallelCopies: default, switchCases: default, target: null, trueTarget: null, falseTarget: null, sourceStatement: call, sourceValue: null, sourceInstruction: instruction, valueNumber: valueNumber);
            return;
        }

        var address = TryGetExpression(instruction, 0, out var addressExpression)
            ? EmitAddress(block, addressExpression)
            : EmitAddress(block, call.Lhs);

        Emit(block, LirInstructionKind.Store, null, ImmutableArray.Create(value), address, op: string.Empty, conversionKind: null, callSignature: null, parallelCopies: default, switchCases: default, target: null, trueTarget: null, falseTarget: null, sourceStatement: call, sourceValue: null, sourceInstruction: instruction, valueNumber: null);
    }

    // A local aggregate takes the result in its own slot, though a hidden buffer only when nothing else can reach that slot
    private LirVirtualRegister? TryGetCallResultHome(LirBlock block, GimpleCallStatement call)
    {
        if (call.Lhs is null || !GimpleTypes.IsAggregate(call.Type) || GimpleTypes.IsVolatileOrAtomic(call.Lhs.Type) ||
            !TryGetLocalAggregateKey(call.Lhs, out var key) || CAbi.RequiresHiddenReturnBuffer(_target, call.Type) && key.Temporary is null)
            return null;

        var address = EmitAddress(block, call.Lhs);
        if (address.Kind != LirAddressKind.StackSlot || address.StackSlot is null)
            return null;

        var home = NewVirtualRegister(call.Type, sourceName: null, valueNumber: null);
        home.HomeSlot = address.StackSlot;
        return home;
    }

    private void TranslateCond(LirBlock block, GimpleStatementAnnotations instruction, GimpleCondStatement conditional)
    {
        var trueTarget = ResolveTarget(instruction.Block, conditional.WhenTrue, conditional);
        var falseTarget = ResolveTarget(instruction.Block, conditional.WhenFalse, conditional);

        if (ReferenceEquals(trueTarget, falseTarget))
        {
            EmitJump(block, instruction.Block, conditional.WhenTrue, conditional);
            return;
        }

        var leftExpression = TryGetExpression(instruction, 0, out var rewrittenLeft) ? rewrittenLeft : null;
        var rightExpression = TryGetExpression(instruction, 1, out var rewrittenRight) ? rewrittenRight : null;
        var left = leftExpression is null ? EmitValue(block, conditional.Lhs) : EmitValue(block, leftExpression);

        // A test against zero stays a single-operand branch so the target keeps its truth test
        if (conditional.Code == GimpleTreeCode.NeExpr && IsZeroConstant(conditional.Rhs))
        {
            if (TryGetImmediateTruth(left, out var truth))
            {
                EmitJump(block, instruction.Block, truth ? conditional.WhenTrue : conditional.WhenFalse, conditional);
                return;
            }

            if (SoftFloat.IsSoftware(_target, conditional.Lhs.Type))
                left = EmitSoftFloatComparison(block, instruction, GimpleTreeCode.NeExpr, conditional.Lhs.Type, left,
                    LirOperand.ImmediateValue(0.0, conditional.Lhs.Type));

            Emit(block, LirInstructionKind.Branch, null, ImmutableArray.Create(left), address: null, op: string.Empty, conversionKind: null,
                callSignature: null, parallelCopies: default, switchCases: default, target: null, trueTarget: trueTarget,
                falseTarget: falseTarget, sourceStatement: conditional, sourceValue: conditional.Lhs, sourceInstruction: instruction,
                valueNumber: null, treeCode: conditional.Code);
            return;
        }

        var right = rightExpression is null ? EmitValue(block, conditional.Rhs) : EmitValue(block, rightExpression);
        if (SoftFloat.Involves(_target, conditional.Lhs.Type, conditional.Rhs.Type))
        {
            left = EmitSoftFloatComparison(block, instruction, conditional.Code, conditional.Lhs.Type, left, right);
            right = LirOperand.ImmediateValue(0, left.Type);
        }

        Emit(block, LirInstructionKind.Branch, null, ImmutableArray.Create(left, right), address: null,
            op: GimpleOperators.Spelling(conditional.Code), conversionKind: null, callSignature: null, parallelCopies: default,
            switchCases: default, target: null, trueTarget: trueTarget, falseTarget: falseTarget, sourceStatement: conditional,
            sourceValue: conditional.Lhs, sourceInstruction: instruction, valueNumber: null, treeCode: conditional.Code);
    }

    private static bool IsZeroConstant(GimpleValue value)
        => value is GimpleConstantValue constant && IsZeroObject(constant.Value);

    private static bool IsZeroObject(object? value)
    {
        switch (value)
        {
            case null: return true;
            case sbyte number: return number == 0;
            case byte number: return number == 0;
            case short number: return number == 0;
            case ushort number: return number == 0;
            case int number: return number == 0;
            case uint number: return number == 0;
            case long number: return number == 0;
            case ulong number: return number == 0;
            case bool flag: return !flag;
            case char character: return character == '\0';
            default: return false;
        }
    }

    private void TranslateSwitch(LirBlock block, GimpleStatementAnnotations instruction, GimpleSwitchStatement switchStatement)
    {
        var value = TryGetExpression(instruction, 0, out var expression)
            ? EmitValue(block, expression)
            : EmitValue(block, switchStatement.Expression);
        var cases = ImmutableArray.CreateBuilder<LirSwitchCase>();

        foreach (var switchCase in switchStatement.Cases)
        {
            var target = ResolveTarget(instruction.Block, switchCase.Target, switchStatement);
            cases.Add(new LirSwitchCase(LirOperand.ImmediateValue(switchCase.Value.Value, switchCase.Value.Type), target));
        }

        var defaultTarget = ResolveTarget(instruction.Block, switchStatement.DefaultLabel, switchStatement);
        if (TryEmitBitTests(block, instruction, switchStatement, value, cases, defaultTarget))
            return;
        Emit(block, LirInstructionKind.Switch, null, ImmutableArray.Create(value), address: null, op: string.Empty, conversionKind: null, callSignature: null, parallelCopies: default, switchCases: cases.ToImmutable(), target: defaultTarget, trueTarget: null, falseTarget: null, sourceStatement: switchStatement, sourceValue: switchStatement.Expression, sourceInstruction: instruction, valueNumber: null);
    }

    private bool TryEmitBitTests(LirBlock block, GimpleStatementAnnotations instruction, GimpleSwitchStatement switchStatement, LirOperand selector,
        ImmutableArray<LirSwitchCase>.Builder cases, LirBlock defaultTarget)
    {
        QualifiedType selectorType = switchStatement.Expression.Type;
        int selectorSize = _target.SizeOf(selectorType);
        var values = new long[cases.Count];
        var targets = new LirBlock[cases.Count];
        for (int i = 0; i < cases.Count; i++)
        {
            if (!ScalarEvolution.TryGetInteger(cases[i].Value.Immediate, out values[i]))
                return false;
            targets[i] = SkipForwarders(cases[i].Target);
        }
        if (!LirBitTests.TryPlan(_target, values, targets, selectorSize, GimpleTypes.IsSigned(selectorType, _target), out LirBitTestPlan<LirBlock> plan))
            return false;

        QualifiedType unsignedSelector = UnsignedOfSize(selectorSize);
        QualifiedType word = plan.Range < (ulong)selectorSize * 8 ? unsignedSelector : UnsignedOfSize(_target.PointerSize);
        LirOperand index = plan.Minimum == 0
            ? EmitComposedInstruction(block, LirInstructionKind.Convert, unsignedSelector, ImmutableArray.Create(selector), GimpleTreeCode.NopExpr)
            : EmitComposedInstruction(block, LirInstructionKind.Binary, unsignedSelector,
                ImmutableArray.Create(selector, LirOperand.ImmediateValue(plan.Minimum, unsignedSelector)), GimpleTreeCode.MinusExpr);
        bool covered = plan.Groups.Length == 1 && plan.Groups[0].Mask == ulong.MaxValue >> (63 - (int)plan.Range);
        LirBlock test = covered ? plan.Groups[0].Target : NewBlock(block.Name + "_bit_test", block.SourceBlock, isEdgeSplit: false);
        Emit(block, LirInstructionKind.Branch, null, ImmutableArray.Create(index, LirOperand.ImmediateValue(unchecked((long)plan.Range), unsignedSelector)),
            address: null, op: GimpleOperators.Spelling(GimpleTreeCode.GtExpr), conversionKind: null, callSignature: null, parallelCopies: default,
            switchCases: default, target: null, trueTarget: defaultTarget, falseTarget: test, sourceStatement: switchStatement,
            sourceValue: switchStatement.Expression, sourceInstruction: instruction, valueNumber: null, treeCode: GimpleTreeCode.GtExpr);
        if (covered)
            return true;

        // A shift reads only the low bits of its count, which the range check has bounded, so the index is not widened
        LirOperand bit = EmitComposedInstruction(test, LirInstructionKind.Binary, word,
            ImmutableArray.Create(LirOperand.ImmediateValue(1L, word), index), GimpleTreeCode.LshiftExpr);
        for (int i = 0; i < plan.Groups.Length; i++)
        {
            (LirBlock target, ulong mask) = plan.Groups[i];
            LirBlock next = i + 1 < plan.Groups.Length ? NewBlock(block.Name + "_bit_test", block.SourceBlock, isEdgeSplit: false) : defaultTarget;
            LirOperand hit = EmitComposedInstruction(test, LirInstructionKind.Binary, word,
                ImmutableArray.Create(bit, LirOperand.ImmediateValue(unchecked((long)mask), word)), GimpleTreeCode.BitAndExpr);
            Emit(test, LirInstructionKind.Branch, null, ImmutableArray.Create(hit), address: null, op: string.Empty, conversionKind: null,
                callSignature: null, parallelCopies: default, switchCases: default, target: null, trueTarget: target, falseTarget: next,
                sourceStatement: switchStatement, sourceValue: switchStatement.Expression, sourceInstruction: instruction, valueNumber: null,
                treeCode: GimpleTreeCode.NeExpr);
            test = next;
        }

        return true;
    }

    // A preheader gets the loop's hoisted values after translation, so it is never skipped
    private LirBlock SkipForwarders(LirBlock target)
    {
        if (target.IsEdgeSplit || target.SourceBlock is not ControlFlowBlock source)
            return target;

        ControlFlowBlock forwarded = source;
        for (int steps = 0; steps < MaxForwarderSteps; steps++)
        {
            if (!_gimpleBlocksByControlFlowBlock.TryGetValue(forwarded, out GimpleBlockAnnotations? block) || block.Statements.Length == 0 ||
                block.Statements[^1].Statement is not GimpleGotoStatement jump ||
                !_controlFlowFunction.TryGetBlock(jump.Target, out ControlFlowBlock? next) || next is null || ReferenceEquals(next, forwarded) ||
                IsLoopHeader(next) || _edgeCopies.ContainsKey((forwarded, next)) || ThreadedTarget(forwarded, next) is not null)
                break;
            for (int i = 0; i < block.Statements.Length - 1; i++)
            {
                if (block.Statements[i].Statement is not GimpleNopStatement)
                    return GetBaseBlock(forwarded);
            }
            forwarded = next;
        }

        return GetBaseBlock(forwarded);
    }

    private void TranslateReturn(LirBlock block, GimpleStatementAnnotations instruction, GimpleReturnStatement returnStatement)
    {
        if (returnStatement.Expression is not null && TryGetLocalAggregateKey(returnStatement.Expression, out var composedKey))
        {
            if (_composedAggregates.TryGetValue(composedKey, out var composed))
            {
                EmitComposedReturn(block, returnStatement, composed);
                return;
            }
            if (composedKey.Symbol is not null && _parameterParts.TryGetValue(composedKey.Symbol, out var parts))
            {
                Emit(block, LirInstructionKind.Return, null, ImmutableArray.Create(ParameterSegments(returnStatement.Expression.Type, parts)), address: null,
                    op: string.Empty, conversionKind: null, callSignature: null, parallelCopies: default, switchCases: default, target: null,
                    trueTarget: null, falseTarget: null, sourceStatement: returnStatement, sourceValue: returnStatement.Expression,
                    sourceInstruction: instruction, valueNumber: null);
                return;
            }
        }

        var operands = ImmutableArray<LirOperand>.Empty;
        if (returnStatement.Expression is not null)
        {
            var value = TryEmitAggregateInPlace(block, instruction, 0, returnStatement.Expression, out var inPlace)
                ? inPlace
                : TryGetExpression(instruction, 0, out var expression)
                    ? EmitValue(block, expression)
                    : EmitValue(block, returnStatement.Expression);
            operands = ImmutableArray.Create(value);
        }

        Emit(block, LirInstructionKind.Return, null, operands, address: null, op: string.Empty, conversionKind: null, callSignature: null, parallelCopies: default, switchCases: default, target: null, trueTarget: null, falseTarget: null, sourceStatement: returnStatement, sourceValue: returnStatement.Expression, sourceInstruction: instruction, valueNumber: null);
    }

    private sealed class ComposedAggregate
    {
        public readonly QualifiedType Type;
        public readonly ImmutableArray<(int Offset, QualifiedType Type)> Leaves;
        public readonly LirOperand?[] Values;
        public ControlFlowBlock? Block;
        public bool Returned;
        public AbiValue? Argument;

        public ComposedAggregate(QualifiedType type, ImmutableArray<(int Offset, QualifiedType Type)> leaves)
        {
            Type = type;
            Leaves = leaves;
            Values = new LirOperand?[leaves.Length];
        }

        public bool ArgumentInMemory => Argument?.PassingKind is AbiPassingKind.Indirect or AbiPassingKind.Stack;
    }

    /// <summary>Finds locals a return or a call takes whole right after their block stores every leaf, so the value skips the local</summary>
    private void FindComposedAggregates()
    {
        var locals = new HashSet<Symbol>();
        foreach (var block in _function.Blocks)
        {
            foreach (var instruction in block.Statements)
            {
                if (instruction.Statement is GimpleDeclarationStatement declaration && declaration.Symbol is VariableSymbol variable && variable.ExplicitRegisterName is null &&
                    declaration.StorageClass is StorageClass.None or StorageClass.Auto or StorageClass.Register &&
                    !GimpleTypes.IsVolatileOrAtomic(variable.Type) &&
                    variable.StorageClass is StorageClass.None or StorageClass.Auto or StorageClass.Register)
                {
                    locals.Add(variable);
                }
            }
        }

        var returnType = _function.Symbol?.FunctionType?.ReturnType;
        var candidates = new Dictionary<GimpleVariableKey, ComposedAggregate>();
        foreach (var block in _function.Blocks)
        {
            foreach (var instruction in block.Statements)
            {
                switch (instruction.Statement)
                {
                    case GimpleReturnStatement returnStatement when returnStatement.Expression is GimpleValue returned &&
                        returned.Type.Type is TagType returnedTag && returnType?.Type is TagType returnTag &&
                        ReferenceEquals(returnedTag.Symbol, returnTag.Symbol):
                        if (TryAddComposedCandidate(candidates, locals, returned, out var returnedCandidate))
                            returnedCandidate.Returned = true;
                        break;

                    case GimpleCallStatement call:
                        for (var i = 0; i < call.Arguments.Length; i++)
                        {
                            if (IsComposableArgument(call, i) && TryAddComposedCandidate(candidates, locals, call.Arguments[i], out var passed))
                                passed.Argument = CAbi.ClassifyValue(_target, passed.Type, isReturn: false, isVariadicUnnamedArgument: false);
                        }
                        break;

                    case GimpleAssignStatement copy when copy.IsCopy && !copy.IsConstructor && copy.Op1 is GimpleValue source &&
                        GimpleTypes.IsAggregate(copy.Lhs.Type) && !GimpleTypes.IsVolatileOrAtomic(copy.Lhs.Type):
                        TryAddComposedCandidate(candidates, locals, source, out _);
                        break;
                }
            }
        }
        if (candidates.Count == 0)
            return;

        var stores = new Dictionary<GimpleStatement, (GimpleVariableKey Key, int Leaf)>();
        var zeros = new Dictionary<GimpleStatement, GimpleVariableKey>();
        var copies = new Dictionary<GimpleStatement, GimpleVariableKey>();
        var rejected = new HashSet<GimpleVariableKey>();
        var stored = new Dictionary<GimpleVariableKey, HashSet<int>>();
        var passedKeys = new HashSet<GimpleVariableKey>();
        foreach (var block in _function.Blocks)
        {
            if (_reachableControlFlowBlocks.Count != 0 && !_reachableControlFlowBlocks.Contains(block.ControlFlowBlock))
                continue;

            stored.Clear();
            foreach (var instruction in block.Statements)
            {
                switch (instruction.Statement)
                {
                    case GimpleDeclarationStatement:
                        continue;

                    case GimpleAssignStatement zero when zero.IsConstructor && TryGetLocalAggregateKey(zero.Lhs, out var zeroKey) && candidates.ContainsKey(zeroKey):
                        zeros.Add(zero, zeroKey);
                        stored[zeroKey] = Enumerable.Range(0, candidates[zeroKey].Leaves.Length).ToHashSet();
                        continue;

                    case GimpleAssignStatement store when store.IsCopy &&
                        TryResolveComposedLeaf(store.Lhs, candidates, out var storeKey, out var leaf) &&
                        TryGetExpression(instruction, 1, out var value) && (value.Name is not null || value.Original is GimpleConstantValue):
                        stores.Add(store, (storeKey, leaf));
                        if (!stored.TryGetValue(storeKey, out var storedLeaves))
                            stored.Add(storeKey, storedLeaves = new HashSet<int>());
                        storedLeaves.Add(leaf);
                        continue;

                    case GimpleAssignStatement copy when copy.IsCopy && !copy.IsConstructor && copy.Op1 is GimpleValue source &&
                        TryGetLocalAggregateKey(source, out var copyKey) && candidates.TryGetValue(copyKey, out var copied) &&
                        GimpleTypes.IsAggregate(copy.Lhs.Type) && !GimpleTypes.IsVolatileOrAtomic(copy.Lhs.Type):
                        RequireComposedLeaves(stored, copyKey, copied, rejected);
                        RejectComposedReferences(copy.Lhs, candidates, rejected);
                        copies.Add(copy, copyKey);
                        continue;

                    case GimpleReturnStatement returnStatement when returnStatement.Expression is GimpleValue returned &&
                        TryGetLocalAggregateKey(returned, out var returnKey) && candidates.TryGetValue(returnKey, out var candidate) && candidate.Returned:
                        RequireComposedLeaves(stored, returnKey, candidate, rejected);
                        continue;

                    case GimpleCallStatement call:
                        passedKeys.Clear();
                        var keptSegments = KeptArgumentSegments(call);
                        for (var i = 0; i < call.Arguments.Length; i++)
                        {
                            if (IsComposableArgument(call, i) && TryGetLocalAggregateKey(call.Arguments[i], out var argumentKey) &&
                                candidates.TryGetValue(argumentKey, out var argument) && argument.Argument is not null)
                            {
                                if (!passedKeys.Add(argumentKey) || !argument.ArgumentInMemory && !keptSegments[i])
                                    rejected.Add(argumentKey);
                                RequireComposedLeaves(stored, argumentKey, argument, rejected);
                            }
                            else
                            {
                                RejectComposedReferences(call.Arguments[i], candidates, rejected);
                            }
                        }
                        if (call.Lhs is not null)
                            RejectComposedReferences(call.Lhs, candidates, rejected);
                        RejectComposedReferences(call.Function, candidates, rejected);

                        // A callee may change the object it gets in memory, so the local holds nothing afterwards
                        foreach (var key in passedKeys)
                        {
                            if (candidates[key].ArgumentInMemory)
                                stored.Remove(key);
                        }
                        continue;
                }

                foreach (var operand in StatementValues(instruction.Statement))
                    RejectComposedReferences(operand, candidates, rejected);
            }
        }

        var returnAbi = returnType is QualifiedType type
            ? CAbi.ClassifyValue(_target, type, isReturn: true, isVariadicUnnamedArgument: false)
            : default;
        foreach (var pair in candidates)
        {
            var candidate = pair.Value;
            if (rejected.Contains(pair.Key))
                continue;
            if (candidate.ArgumentInMemory)
                _inPlaceArguments.Add(pair.Key);
            else if ((!candidate.Returned || FitsSegments(candidate, returnAbi)) &&
                (candidate.Argument is not AbiValue argument || argument.PassingKind != AbiPassingKind.Indirect && FitsSegments(candidate, argument)))
            {
                _composedAggregates.Add(pair.Key, candidate);
            }
        }
        foreach (var pair in stores)
        {
            if (_composedAggregates.TryGetValue(pair.Value.Key, out var aggregate))
                _composedStores.Add(pair.Key, (aggregate, pair.Value.Leaf));
        }
        foreach (var pair in zeros)
        {
            if (_composedAggregates.TryGetValue(pair.Value, out var aggregate))
                _composedZeros.Add(pair.Key, aggregate);
        }
        foreach (var pair in copies)
        {
            if (_composedAggregates.TryGetValue(pair.Value, out var aggregate))
                _composedCopies.Add(pair.Key, aggregate);
        }
    }

    private static void RequireComposedLeaves(
        Dictionary<GimpleVariableKey, HashSet<int>> stored,
        GimpleVariableKey key,
        ComposedAggregate candidate,
        HashSet<GimpleVariableKey> rejected)
    {
        if (!stored.TryGetValue(key, out var covered) || covered.Count != candidate.Leaves.Length)
            rejected.Add(key);
    }

    /// <summary>Reads register parameters from their segments and reaches by-reference ones through the caller's copy</summary>
    private void FindDecomposedParameters()
    {
        if (_function.Symbol?.FunctionType is not FunctionType functionType || functionType.IsVariadic)
            return;

        var candidates = new Dictionary<GimpleVariableKey, ComposedAggregate>();
        var cursor = new AbiCursor();
        if (CAbi.RequiresHiddenReturnBuffer(_target, functionType.ReturnType))
            _ = CAbi.AssignHiddenReturnBufferLocation(_target, ref cursor, _target.PointerSize);
        foreach (var parameter in functionType.Parameters)
        {
            var abi = CAbi.ClassifyValue(_target, parameter.Type, isReturn: false, isVariadicUnnamedArgument: false);
            var placement = CAbi.PlaceArgument(abi, ref cursor, _target.PointerSize);
            if (_promotedSymbols.ContainsKey(parameter) || !GimpleTypes.IsAggregate(parameter.Type) || !placement.KeepsClassification(abi))
                continue;
            // A stack-passed aggregate belongs to the callee, so on x86 the body reads it where the caller put it
            if (abi.PassingKind == AbiPassingKind.Indirect || abi.PassingKind == AbiPassingKind.Stack && TargetRegisterInfo.IsX86(_target))
            {
                _indirectParameters.Add(parameter, NewVirtualRegister(new QualifiedType(TypeCatalog.Instance.PointerTo(parameter.Type)), sourceName: null, valueNumber: null));
                continue;
            }

            var leaves = ImmutableArray.CreateBuilder<(int Offset, QualifiedType Type)>();
            if (abi.PassingKind is not (AbiPassingKind.Scalar or AbiPassingKind.MultiRegister) ||
                parameter.Type.Type is not TagType tag || tag.Symbol.TagKind != TagKind.Struct || GimpleTypes.IsVolatileOrAtomic(parameter.Type) ||
                !AddComposableLeaves(parameter.Type, 0, leaves) || leaves.Count == 0 || leaves.Count > MaxComposedLeaves)
            {
                continue;
            }
            var candidate = new ComposedAggregate(parameter.Type, leaves.ToImmutable()) { Argument = abi };
            if (FitsSegments(candidate, abi))
                candidates.Add(GimpleVariableKey.FromSymbol(parameter), candidate);
        }
        if (candidates.Count == 0)
            return;

        var returnAbi = CAbi.ClassifyValue(_target, functionType.ReturnType, isReturn: true, isVariadicUnnamedArgument: false);
        var reads = new Dictionary<GimpleStatement, (GimpleVariableKey Key, int Leaf)>();
        var rejected = new HashSet<GimpleVariableKey>();
        foreach (var block in _function.Blocks)
        {
            foreach (var instruction in block.Statements)
            {
                switch (instruction.Statement)
                {
                    case GimpleAssignStatement read when read.IsCopy && read.Op1 is GimpleValue source && TryResolveComposedLeaf(source, candidates, out var key, out var leaf):
                        reads.Add(read, (key, leaf));
                        RejectComposedReferences(read.Lhs, candidates, rejected);
                        continue;

                    case GimpleCallStatement call:
                        var keptSegments = KeptArgumentSegments(call);
                        for (var i = 0; i < call.Arguments.Length; i++)
                        {
                            if (!IsComposableArgument(call, i) || !TryGetLocalAggregateKey(call.Arguments[i], out var argumentKey) || !candidates.ContainsKey(argumentKey))
                                RejectComposedReferences(call.Arguments[i], candidates, rejected);
                            else if (!keptSegments[i])
                                rejected.Add(argumentKey);
                        }
                        if (call.Lhs is not null)
                            RejectComposedReferences(call.Lhs, candidates, rejected);
                        RejectComposedReferences(call.Function, candidates, rejected);
                        continue;

                    case GimpleReturnStatement returnStatement when returnStatement.Expression is GimpleValue returned &&
                        TryGetLocalAggregateKey(returned, out var returnKey) && candidates.TryGetValue(returnKey, out var returnedParameter):
                        if (!SameSegments(returnedParameter.Argument!.Value, returnAbi))
                            rejected.Add(returnKey);
                        continue;
                }

                foreach (var operand in StatementValues(instruction.Statement))
                    RejectComposedReferences(operand, candidates, rejected);
            }
        }

        foreach (var pair in candidates)
        {
            if (rejected.Contains(pair.Key))
                continue;
            var segments = pair.Value.Argument!.Value.Segments;
            var parts = ImmutableArray.CreateBuilder<LirVirtualRegister>(segments.Length);
            foreach (var segment in segments)
            {
                var partType = segment.RegisterClass == AbiRegisterClass.General
                    ? UnsignedOfSize(Math.Min(_target.RegisterSize, 8))
                    : TypeCatalog.Instance.Builtin(segment.Size == 4 ? BuiltinTypeKind.Float : BuiltinTypeKind.Double);
                parts.Add(NewVirtualRegister(partType, sourceName: null, valueNumber: null));
            }
            _parameterParts.Add(pair.Key.Symbol!, parts.MoveToImmutable());
        }
        foreach (var pair in reads)
        {
            if (_parameterParts.TryGetValue(pair.Value.Key.Symbol!, out var parts))
                _parameterLeafReads.Add(pair.Key, (candidates[pair.Value.Key], parts, pair.Value.Leaf));
        }
    }

    private static bool SameSegments(AbiValue left, AbiValue right)
    {
        if (right.PassingKind is not (AbiPassingKind.Scalar or AbiPassingKind.MultiRegister) || left.Segments.Length != right.Segments.Length)
            return false;
        for (var i = 0; i < left.Segments.Length; i++)
        {
            if (left.Segments[i].Offset != right.Segments[i].Offset || left.Segments[i].Size != right.Segments[i].Size ||
                left.Segments[i].RegisterClass != right.Segments[i].RegisterClass)
            {
                return false;
            }
        }
        return true;
    }

    private static LirOperand ParameterSegments(QualifiedType type, ImmutableArray<LirVirtualRegister> parts)
        => LirOperand.ForSegments(type, parts.Select(LirOperand.ForRegister).ToImmutableArray());

    private LirOperand EmitParameterLeaf(LirBlock block, ComposedAggregate parameter, ImmutableArray<LirVirtualRegister> parts, int leaf)
    {
        var (offset, type) = parameter.Leaves[leaf];
        var size = _target.SizeOf(type);
        var segments = parameter.Argument!.Value.Segments;
        var index = 0;
        while (offset >= segments[index].Offset + segments[index].Size)
            index++;

        var part = LirOperand.ForRegister(parts[index]);
        var partSize = _target.SizeOf(part.Type);
        if (GimpleTypes.IsFloating(part.Type) && offset == segments[index].Offset && size == partSize)
            return part;

        var bits = GimpleTypes.IsFloating(part.Type)
            ? EmitComposedInstruction(block, LirInstructionKind.Cast, UnsignedOfSize(partSize), ImmutableArray.Create(part), GimpleTreeCode.ViewConvertExpr)
            : part;
        var shift = (offset - segments[index].Offset) * 8;
        if (shift != 0)
        {
            bits = EmitComposedInstruction(block, LirInstructionKind.Binary, UnsignedOfSize(partSize),
                ImmutableArray.Create(bits, LirOperand.ImmediateValue(shift, new QualifiedType(TypeCatalog.Instance.Int))), GimpleTreeCode.RshiftExpr);
        }
        if (size < partSize)
            bits = EmitComposedInstruction(block, LirInstructionKind.Convert, UnsignedOfSize(size), ImmutableArray.Create(bits), GimpleTreeCode.NopExpr);
        return GimpleTypes.IsFloating(type)
            ? EmitComposedInstruction(block, LirInstructionKind.Cast, type, ImmutableArray.Create(bits), GimpleTreeCode.ViewConvertExpr)
            : EmitComposedInstruction(block, LirInstructionKind.Convert, type, ImmutableArray.Create(bits), GimpleOperators.ConversionCode(bits.Type, type));
    }

    // Walks the arguments the way the code generators place them; a composed one must travel as it was classified
    private bool[] KeptArgumentSegments(GimpleCallStatement call)
    {
        var kept = new bool[call.Arguments.Length];
        if (call.FunctionType is null || call.FunctionType.IsVariadic || TryGetRuntimeIntrinsic(call.Function, out _) ||
            TargetRegisterInfo.IsInlineVectorIntrinsic(_target, (call.Function as GimpleSymbolValue)?.Symbol))
            return kept;

        var cursor = new AbiCursor();
        if (CAbi.RequiresHiddenReturnBuffer(_target, call.Type))
            _ = CAbi.AssignHiddenReturnBufferLocation(_target, ref cursor, _target.PointerSize);
        for (var i = 0; i < kept.Length; i++)
        {
            var classified = CAbi.ClassifyValue(_target, call.Arguments[i].Type, isReturn: false, isVariadicUnnamedArgument: false);
            kept[i] = CAbi.PlaceArgument(classified, ref cursor, _target.PointerSize).KeepsClassification(classified);
        }
        return kept;
    }

    private bool IsComposableArgument(GimpleCallStatement call, int index)
        => call.FunctionType is FunctionType signature && !signature.IsVariadic && index < signature.Parameters.Length && !TryGetRuntimeIntrinsic(call.Function, out _);

    private bool TryAddComposedCandidate(
        Dictionary<GimpleVariableKey, ComposedAggregate> candidates,
        HashSet<Symbol> locals,
        GimpleValue value,
        out ComposedAggregate candidate)
    {
        candidate = null!;
        if (!TryGetLocalAggregateKey(value, out var key) || key.Symbol is not null && !locals.Contains(key.Symbol) ||
            value.Type.Type is not TagType tag || tag.Symbol.TagKind != TagKind.Struct)
        {
            return false;
        }
        if (candidates.TryGetValue(key, out candidate!))
            return true;

        var leaves = ImmutableArray.CreateBuilder<(int Offset, QualifiedType Type)>();
        if (!AddComposableLeaves(value.Type, 0, leaves) || leaves.Count == 0 || leaves.Count > MaxComposedLeaves)
            return false;
        candidates.Add(key, candidate = new ComposedAggregate(value.Type, leaves.ToImmutable()));
        return true;
    }

    // An indirect return stores the leaves through the buffer; registers take them only where a segment holds them whole
    private bool FitsSegments(ComposedAggregate aggregate, AbiValue abi)
    {
        var leaves = aggregate.Leaves;
        if (abi.PassingKind == AbiPassingKind.Indirect)
            return true;
        if (abi.PassingKind is not (AbiPassingKind.Scalar or AbiPassingKind.MultiRegister) || _target.Architecture == TargetArchitectureKind.Arm32)
            return false;

        var placed = 0;
        foreach (var segment in abi.Segments)
        {
            var width = ComposedSegmentWidth(segment);
            var parts = leaves.Where(leaf => leaf.Offset >= segment.Offset && leaf.Offset < segment.Offset + segment.Size).ToArray();
            placed += parts.Length;
            if (width == 0 || parts.Any(leaf => leaf.Offset + _target.SizeOf(leaf.Type) > segment.Offset + segment.Size))
                return false;
            if (segment.RegisterClass == AbiRegisterClass.General
                ? parts.Any(leaf => _target.SizeOf(leaf.Type) > width)
                : !parts.All(leaf => GimpleTypes.IsFloating(leaf.Type)) ||
                  !(parts.Length == 1 && parts[0].Offset == segment.Offset && _target.SizeOf(parts[0].Type) == segment.Size) &&
                  !(segment.Size == width && parts.All(leaf => _target.SizeOf(leaf.Type) == 4)))
            {
                return false;
            }
        }

        return placed == leaves.Length;
    }

    private int ComposedSegmentWidth(AbiSegment segment)
        => segment.Size <= 4 ? 4 : segment.Size <= 8 && _target.RegisterSize >= 8 ? 8 : 0;

    private bool AddComposableLeaves(QualifiedType type, int offset, ImmutableArray<(int Offset, QualifiedType Type)>.Builder leaves)
    {
        switch (type.Type)
        {
            case TagType tag when tag.Symbol.TagKind == TagKind.Struct && tag.Symbol.IsComplete:
                foreach (var field in tag.Symbol.Fields)
                {
                    if (field.IsBitField || !AddComposableLeaves(field.Type, checked(offset + _target.GetFieldPlacement(field).ByteOffset), leaves))
                        return false;
                }
                return true;

            case ArrayType array when array.Length is long length && length <= MaxComposedLeaves:
                var elementSize = _target.SizeOf(array.ElementType);
                for (var i = 0; i < length; i++)
                {
                    if (!AddComposableLeaves(array.ElementType, checked(offset + i * elementSize), leaves))
                        return false;
                }
                return true;

            case BuiltinType builtin when builtin.BuiltinKind is BuiltinTypeKind.Float or BuiltinTypeKind.Double or BuiltinTypeKind.LongDouble:
            case PointerType:
            case EnumType:
                leaves.Add((offset, type));
                return leaves.Count <= MaxComposedLeaves;

            default:
                if (!GimpleTypes.IsIntegerLike(type))
                    return false;
                leaves.Add((offset, type));
                return leaves.Count <= MaxComposedLeaves;
        }
    }

    private bool TryResolveComposedLeaf(
        GimpleValue place,
        Dictionary<GimpleVariableKey, ComposedAggregate> candidates,
        out GimpleVariableKey key,
        out int leaf)
    {
        key = default;
        leaf = -1;
        var offset = 0;
        var current = place;
        while (true)
        {
            if (current is GimpleMemberAccessExpression member && !member.ThroughPointer && member.Field is FieldSymbol field && !field.IsBitField)
            {
                offset = checked(offset + _target.GetFieldPlacement(field).ByteOffset);
                current = member.Expression;
            }
            else if (current is GimpleElementAccessExpression element && element.Index is GimpleConstantValue index &&
                element.Expression.Type.Type is ArrayType array && array.Length is long length &&
                index.Value is not null && !GimpleTypes.IsFloating(index.Type) &&
                Convert.ToInt64(index.Value, CultureInfo.InvariantCulture) is var position && position >= 0 && position < length)
            {
                offset = checked(offset + (int)position * _target.SizeOf(array.ElementType));
                current = element.Expression;
            }
            else
            {
                break;
            }
        }

        if (ReferenceEquals(current, place) || GimpleTypes.IsAggregate(place.Type) || !TryGetLocalAggregateKey(current, out key) || !candidates.TryGetValue(key, out var aggregate))
            return false;
        for (var i = 0; i < aggregate.Leaves.Length; i++)
        {
            var (leafOffset, leafType) = aggregate.Leaves[i];
            if (leafOffset == offset && _target.SizeOf(leafType) == _target.SizeOf(place.Type) &&
                GimpleTypes.IsFloating(leafType) == GimpleTypes.IsFloating(place.Type))
            {
                leaf = i;
                return true;
            }
        }
        return false;
    }

    private bool TryGetLocalAggregateKey(GimpleValue value, out GimpleVariableKey key)
    {
        switch (value)
        {
            case GimpleTemporaryValue temporary when !_promotedTemporaries.ContainsKey(temporary):
                key = GimpleVariableKey.FromTemporary(temporary);
                return true;
            case GimpleSymbolValue symbol when symbol.Symbol is VariableSymbol or ParameterSymbol && !_promotedSymbols.ContainsKey(symbol.Symbol):
                key = GimpleVariableKey.FromSymbol(symbol.Symbol);
                return true;
            default:
                key = default;
                return false;
        }
    }

    private static IEnumerable<GimpleValue> StatementValues(GimpleStatement statement)
    {
        switch (statement)
        {
            case GimpleAssignStatement assign:
                yield return assign.Lhs;
                foreach (var operand in assign.Operands)
                    yield return operand;
                break;
            case GimpleCallStatement call:
                if (call.Lhs is not null)
                    yield return call.Lhs;
                yield return call.Function;
                foreach (var argument in call.Arguments)
                    yield return argument;
                break;
            case GimpleLandingPadStatement landingPad:
                yield return landingPad.Exception;
                yield return landingPad.Selector;
                break;
            case GimpleResumeStatement resume:
                yield return resume.Exception;
                break;
            case GimpleCondStatement condition:
                yield return condition.Lhs;
                yield return condition.Rhs;
                break;
            case GimpleSwitchStatement switchStatement:
                yield return switchStatement.Expression;
                break;
            case GimpleReturnStatement returnStatement when returnStatement.Expression is GimpleValue returned:
                yield return returned;
                break;
            case GimpleAsmStatement asm:
                foreach (var operand in asm.Outputs.Concat(asm.Inputs))
                {
                    if (operand.Target is not null)
                        yield return operand.Target;
                    if (operand.Value is not null)
                        yield return operand.Value;
                }
                break;
        }
    }

    private static void RejectComposedReferences(
        GimpleValue? value,
        Dictionary<GimpleVariableKey, ComposedAggregate> candidates,
        HashSet<GimpleVariableKey> rejected)
    {
        switch (value)
        {
            case GimpleSymbolValue symbol when candidates.ContainsKey(GimpleVariableKey.FromSymbol(symbol.Symbol)):
                rejected.Add(GimpleVariableKey.FromSymbol(symbol.Symbol));
                break;
            case GimpleTemporaryValue temporary when candidates.ContainsKey(GimpleVariableKey.FromTemporary(temporary)):
                rejected.Add(GimpleVariableKey.FromTemporary(temporary));
                break;
            case GimpleMemberAccessExpression member:
                RejectComposedReferences(member.Expression, candidates, rejected);
                break;
            case GimpleElementAccessExpression element:
                RejectComposedReferences(element.Expression, candidates, rejected);
                RejectComposedReferences(element.Index, candidates, rejected);
                break;
            case GimpleIndirectExpression indirect:
                RejectComposedReferences(indirect.Address, candidates, rejected);
                break;
            case GimpleAddressOfExpression address:
                RejectComposedReferences(address.Target, candidates, rejected);
                break;
            case GimpleConversionExpression conversion:
                RejectComposedReferences(conversion.Operand, candidates, rejected);
                break;
            case GimpleCastExpression cast:
                RejectComposedReferences(cast.Operand, candidates, rejected);
                break;
            case GimpleUnaryExpression unary:
                RejectComposedReferences(unary.Operand, candidates, rejected);
                break;
            case GimpleBinaryExpression binary:
                RejectComposedReferences(binary.Left, candidates, rejected);
                RejectComposedReferences(binary.Right, candidates, rejected);
                break;
        }
    }

    private void RecordComposedLeaf(LirBlock block, GimpleStatementAnnotations instruction, ComposedAggregate aggregate, int leaf)
    {
        var value = TryGetExpression(instruction, 1, out var expression)
            ? EmitValue(block, expression)
            : EmitValue(block, ((GimpleAssignStatement)instruction.Statement).Operands[0], expression: null);
        BeginComposedBlock(aggregate);
        aggregate.Values[leaf] = value;
    }

    // The copy stores the leaves where the local would have been read from, padding included in a zeroing when every leaf is zero
    private void EmitComposedCopy(LirBlock block, GimpleStatementAnnotations instruction, GimpleAssignStatement copy, ComposedAggregate aggregate)
    {
        var target = TryGetExpression(instruction, 0, out var lhs) ? EmitAddress(block, lhs) : EmitAddress(block, copy.Lhs);
        if (aggregate.Values.All(static value => value is LirOperand immediate && immediate.Kind == LirOperandKind.Immediate && IsZeroBits(immediate.Immediate)))
        {
            Emit(block, LirInstructionKind.ZeroMemory, null, ImmutableArray.Create(LirOperand.ImmediateValue(_target.SizeOf(aggregate.Type), TypeCatalog.Instance.Builtin(BuiltinTypeKind.Int))),
                target, op: string.Empty, conversionKind: null, callSignature: null, parallelCopies: default, switchCases: default, target: null, trueTarget: null,
                falseTarget: null, sourceStatement: copy, sourceValue: null, sourceInstruction: instruction, valueNumber: null);
            return;
        }

        for (var i = 0; i < aggregate.Leaves.Length; i++)
        {
            var (offset, type) = aggregate.Leaves[i];
            Emit(block, LirInstructionKind.Store, null, ImmutableArray.Create(aggregate.Values[i]!), LirAddress.ForField(target, null, type, offset),
                op: string.Empty, conversionKind: null, callSignature: null, parallelCopies: default, switchCases: default, target: null,
                trueTarget: null, falseTarget: null, sourceStatement: copy, sourceValue: null, sourceInstruction: instruction, valueNumber: null);
        }
    }

    private static bool IsZeroBits(object? value)
        => value switch
        {
            double number => BitConverter.DoubleToInt64Bits(number) == 0,
            float number => BitConverter.SingleToInt32Bits(number) == 0,
            _ => IsZeroObject(value),
        };

    private void BeginComposedBlock(ComposedAggregate aggregate)
    {
        if (ReferenceEquals(aggregate.Block, _currentGimpleBlock))
            return;
        Array.Clear(aggregate.Values);
        aggregate.Block = _currentGimpleBlock;
    }

    private void EmitComposedReturn(LirBlock block, GimpleReturnStatement returnStatement, ComposedAggregate aggregate)
    {
        var returnType = _function.Symbol!.FunctionType!.ReturnType;
        var abi = CAbi.ClassifyValue(_target, returnType, isReturn: true, isVariadicUnnamedArgument: false);
        if (abi.PassingKind == AbiPassingKind.Indirect)
        {
            var buffer = NewVirtualRegister(new QualifiedType(TypeCatalog.Instance.PointerTo(returnType)), sourceName: null, valueNumber: null);
            Emit(block, LirInstructionKind.ReturnBuffer, buffer, ImmutableArray<LirOperand>.Empty, address: null, op: string.Empty, conversionKind: null,
                callSignature: null, parallelCopies: default, switchCases: default, target: null, trueTarget: null, falseTarget: null,
                sourceStatement: returnStatement, sourceValue: null, sourceInstruction: null, valueNumber: null);
            var target = LirAddress.Indirect(LirOperand.ForRegister(buffer), returnType);
            for (var i = 0; i < aggregate.Leaves.Length; i++)
            {
                var (offset, type) = aggregate.Leaves[i];
                Emit(block, LirInstructionKind.Store, null, ImmutableArray.Create(aggregate.Values[i]!), LirAddress.ForField(target, null, type, offset),
                    op: string.Empty, conversionKind: null, callSignature: null, parallelCopies: default, switchCases: default, target: null,
                    trueTarget: null, falseTarget: null, sourceStatement: returnStatement, sourceValue: null, sourceInstruction: null, valueNumber: null);
            }
            Emit(block, LirInstructionKind.Return, null, ImmutableArray<LirOperand>.Empty, address: null, op: LirInstruction.BufferReturn,
                conversionKind: null, callSignature: null, parallelCopies: default, switchCases: default, target: null, trueTarget: null,
                falseTarget: null, sourceStatement: returnStatement, sourceValue: returnStatement.Expression, sourceInstruction: null, valueNumber: null);
            return;
        }

        Emit(block, LirInstructionKind.Return, null, ImmutableArray.Create(ComposeSegments(block, abi, aggregate)), address: null, op: string.Empty,
            conversionKind: null, callSignature: null, parallelCopies: default, switchCases: default, target: null, trueTarget: null,
            falseTarget: null, sourceStatement: returnStatement, sourceValue: returnStatement.Expression, sourceInstruction: null, valueNumber: null);
    }

    private LirOperand ComposeSegments(LirBlock block, AbiValue abi, ComposedAggregate aggregate)
    {
        var parts = ImmutableArray.CreateBuilder<LirOperand>(abi.Segments.Length);
        foreach (var segment in abi.Segments)
            parts.Add(ComposeSegment(block, segment, aggregate));
        return LirOperand.ForSegments(aggregate.Type, parts.MoveToImmutable());
    }

    private LirOperand? TryEmitComposedArgument(LirBlock block, GimpleCallStatement call, int index)
    {
        var argument = call.Arguments[index];
        if (!GimpleTypes.IsAggregate(argument.Type) || !IsComposableArgument(call, index) || !TryGetLocalAggregateKey(argument, out var key))
            return null;
        if (_composedAggregates.TryGetValue(key, out var aggregate))
            return aggregate.Argument is AbiValue abi ? ComposeSegments(block, abi, aggregate) : null;
        if (key.Symbol is not null && _parameterParts.TryGetValue(key.Symbol, out var parts))
            return ParameterSegments(argument.Type, parts);

        // A callee may own a local stored again before any read; registers and the stack copy straight from it
        if (!_inPlaceArguments.Contains(key) &&
            CAbi.ClassifyValue(_target, argument.Type, isReturn: false, isVariadicUnnamedArgument: false).PassingKind is not
                (AbiPassingKind.Scalar or AbiPassingKind.MultiRegister or AbiPassingKind.Stack))
        {
            return null;
        }
        var slot = key.Symbol is not null
            ? _stackSlotsBySymbol.GetValueOrDefault(key.Symbol)
            : _stackSlotsByTemporary.GetValueOrDefault(key.Temporary!);
        if (slot is null)
            return null;
        var register = NewVirtualRegister(argument.Type, sourceName: null, valueNumber: null);
        register.HomeSlot = slot;
        return LirOperand.ForRegister(register);
    }

    private LirOperand ComposeSegment(LirBlock block, AbiSegment segment, ComposedAggregate aggregate)
    {
        var parts = new List<int>();
        for (var i = 0; i < aggregate.Leaves.Length; i++)
        {
            if (aggregate.Leaves[i].Offset >= segment.Offset && aggregate.Leaves[i].Offset < segment.Offset + segment.Size)
                parts.Add(i);
        }

        if (segment.RegisterClass != AbiRegisterClass.General && parts.Count == 1 && _target.SizeOf(aggregate.Leaves[parts[0]].Type) == segment.Size)
            return InRegister(block, aggregate.Values[parts[0]]!, aggregate.Leaves[parts[0]].Type);

        var width = ComposedSegmentWidth(segment);
        var bitsType = UnsignedOfSize(width);
        ulong constant = 0;
        LirOperand? bits = null;
        foreach (var part in parts)
        {
            var (offset, type) = aggregate.Leaves[part];
            var value = aggregate.Values[part]!;
            var size = _target.SizeOf(type);
            var shift = (offset - segment.Offset) * 8;
            if (value.Kind == LirOperandKind.Immediate && TryGetImmediateBits(value.Immediate, type, out var immediate))
            {
                constant |= (size >= 8 ? immediate : immediate & ((1UL << (size * 8)) - 1)) << shift;
                continue;
            }

            var piece = InRegister(block, value, type);
            var raw = UnsignedOfSize(size);
            piece = GimpleTypes.IsFloating(type)
                ? EmitComposedInstruction(block, LirInstructionKind.Cast, raw, ImmutableArray.Create(piece), GimpleTreeCode.ViewConvertExpr)
                : EmitComposedInstruction(block, LirInstructionKind.Convert, raw, ImmutableArray.Create(piece), GimpleTreeCode.NopExpr);
            if (size < width)
                piece = EmitComposedInstruction(block, LirInstructionKind.Convert, bitsType, ImmutableArray.Create(piece), GimpleTreeCode.ConvertExpr);
            if (shift != 0)
            {
                piece = EmitComposedInstruction(block, LirInstructionKind.Binary, bitsType,
                    ImmutableArray.Create(piece, LirOperand.ImmediateValue(shift, new QualifiedType(TypeCatalog.Instance.Int))), GimpleTreeCode.LshiftExpr);
            }
            bits = bits is null
                ? piece
                : EmitComposedInstruction(block, LirInstructionKind.Binary, bitsType, ImmutableArray.Create(bits, piece), GimpleTreeCode.BitIorExpr);
        }

        var constantOperand = LirOperand.ImmediateValue(width == 8 ? constant : (object)(uint)constant, bitsType);
        if (bits is null)
            bits = InRegister(block, constantOperand, bitsType);
        else if (constant != 0)
            bits = EmitComposedInstruction(block, LirInstructionKind.Binary, bitsType, ImmutableArray.Create(bits, constantOperand), GimpleTreeCode.BitIorExpr);

        if (segment.RegisterClass == AbiRegisterClass.General)
            return bits;
        var floating = TypeCatalog.Instance.Builtin(width == 8 ? BuiltinTypeKind.Double : BuiltinTypeKind.Float);
        return EmitComposedInstruction(block, LirInstructionKind.Cast, floating, ImmutableArray.Create(bits), GimpleTreeCode.ViewConvertExpr);
    }

    private LirOperand InRegister(LirBlock block, LirOperand value, QualifiedType type)
    {
        if (value.Kind == LirOperandKind.Register)
            return value;
        var register = NewVirtualRegister(type, sourceName: null, valueNumber: null);
        Emit(block, LirInstructionKind.Constant, register, ImmutableArray.Create(value), address: null, op: string.Empty, conversionKind: null,
            callSignature: null, parallelCopies: default, switchCases: default, target: null, trueTarget: null, falseTarget: null,
            sourceStatement: null, sourceValue: null, sourceInstruction: null, valueNumber: null);
        return LirOperand.ForRegister(register);
    }

    private LirOperand EmitComposedInstruction(LirBlock block, LirInstructionKind kind, QualifiedType type, ImmutableArray<LirOperand> operands, GimpleTreeCode code)
    {
        var result = NewVirtualRegister(type, sourceName: null, valueNumber: null);
        Emit(block, kind, result, operands, address: null,
            op: kind == LirInstructionKind.Binary ? GimpleOperators.Spelling(code) : GimpleOperators.Name(code),
            conversionKind: kind == LirInstructionKind.Binary ? null : ConversionKindOf(code), callSignature: null, parallelCopies: default,
            switchCases: default, target: null, trueTarget: null, falseTarget: null, sourceStatement: null, sourceValue: null,
            sourceInstruction: null, valueNumber: null, treeCode: code);
        return LirOperand.ForRegister(result);
    }

    private static QualifiedType UnsignedOfSize(int size)
        => TypeCatalog.Instance.Builtin(size switch
        {
            1 => BuiltinTypeKind.UnsignedChar,
            2 => BuiltinTypeKind.UnsignedShort,
            4 => BuiltinTypeKind.UnsignedInt,
            16 => BuiltinTypeKind.UnsignedInt128,
            _ => BuiltinTypeKind.UnsignedLongLong,
        });

    private static bool TryGetImmediateBits(object? value, QualifiedType type, out ulong bits)
    {
        bits = 0;
        if (GimpleTypes.IsFloating(type))
        {
            if (value is null or string)
                return false;
            var number = Convert.ToDouble(value, CultureInfo.InvariantCulture);
            bits = type.Type is BuiltinType builtin && builtin.BuiltinKind == BuiltinTypeKind.Float
                ? (uint)BitConverter.SingleToInt32Bits((float)number)
                : (ulong)BitConverter.DoubleToInt64Bits(number);
            return true;
        }

        switch (value)
        {
            case null:
                return true;
            case bool flag:
                bits = flag ? 1UL : 0UL;
                return true;
            case char character:
                bits = character;
                return true;
            case ulong unsignedValue:
                bits = unsignedValue;
                return true;
            case sbyte or byte or short or ushort or int or uint or long:
                bits = unchecked((ulong)Convert.ToInt64(value, CultureInfo.InvariantCulture));
                return true;
            default:
                return false;
        }
    }

    private void TranslateAsm(LirBlock block, GimpleStatementAnnotations instruction, GimpleAsmStatement asmStatement)
    {
        var operands = ImmutableArray.CreateBuilder<LirOperand>();
        var copies = ImmutableArray.CreateBuilder<LirParallelCopy>();
        var postStores = new List<(GimplePlace Target, LirVirtualRegister Register, GimpleOperandInfo? AddressExpression)>();
        var definitions = instruction.Definitions
            .Where(static definition => definition.Name.Variable.Kind != GimpleVariableKind.Memory)
            .ToArray();
        var definitionIndex = 0;
        var expressionIndex = 0;

        foreach (var output in asmStatement.Outputs)
        {
            GimpleOperandInfo? initialExpression = null;
            if (output.IsReadWrite && output.Value is not null)
            {
                if (TryGetExpression(instruction, expressionIndex, out var expression))
                    initialExpression = expression;
                expressionIndex++;
            }

            GimpleOperandInfo? addressExpression = null;
            var storage = output.Target is null
                ? InlineAsmOperandStorage.Register
                : InlineAsmConstraints.PreferredStorage(output.Constraint, output.Target.Type);
            var hasAddressExpression = output.Target is not null &&
                (storage == InlineAsmOperandStorage.Memory || !TryGetVariableDefinitionTarget(output.Target, definitions, definitionIndex));
            if (hasAddressExpression)
            {
                if (TryGetExpression(instruction, expressionIndex, out var expression))
                    addressExpression = expression;
                expressionIndex++;
            }

            if (output.Target is null)
                continue;

            if (storage == InlineAsmOperandStorage.Memory)
            {
                operands.Add(LirOperand.ForAddress(addressExpression is null ? EmitAddress(block, output.Target) : EmitAddress(block, addressExpression)));
                continue;
            }

            LirVirtualRegister destination;
            if (definitionIndex < definitions.Length && definitions[definitionIndex].Target is not null && ReferenceSamePlace(definitions[definitionIndex].Target!, output.Target))
            {
                destination = GetRegister(definitions[definitionIndex].Name);
                definitionIndex++;
            }
            else
            {
                destination = NewVirtualRegister(output.Target.Type, sourceName: null, valueNumber: null);
                if (!asmStatement.IsGoto)
                    postStores.Add((output.Target, destination, addressExpression));
            }

            if (output.IsReadWrite && output.Value is not null)
            {
                var source = initialExpression is null ? EmitValue(block, output.Value) : EmitValue(block, initialExpression);
                if (!source.ReferencesSameRegister(destination))
                    Emit(block, LirInstructionKind.Copy, destination, ImmutableArray.Create(source), address: null, op: string.Empty, conversionKind: null, callSignature: null, parallelCopies: default, switchCases: default, target: null, trueTarget: null, falseTarget: null, sourceStatement: asmStatement, sourceValue: output.Value, sourceInstruction: instruction, valueNumber: null);
                copies.Add(new LirParallelCopy(destination, LirOperand.ForRegister(destination)));
            }
            else
            {
                copies.Add(new LirParallelCopy(destination, LirOperand.Void));
            }
        }

        foreach (var input in asmStatement.Inputs)
        {
            GimpleOperandInfo? expression = null;
            if (TryGetExpression(instruction, expressionIndex, out var rewritten))
                expression = rewritten;
            expressionIndex++;

            if (input.Value is null)
            {
                operands.Add(LirOperand.Void);
                continue;
            }

            var storage = InlineAsmConstraints.PreferredStorage(input.Constraint, input.Value.Type);
            if (storage == InlineAsmOperandStorage.Memory && input.Value is GimplePlace place)
            {
                operands.Add(LirOperand.ForAddress(expression is null ? EmitAddress(block, place) : EmitAddress(block, expression)));
                continue;
            }

            var value = expression is null ? EmitValue(block, input.Value) : EmitValue(block, expression);
            if (storage == InlineAsmOperandStorage.Register)
                value = MaterializeAsmRegisterInput(block, asmStatement, input.Value, value, instruction);
            operands.Add(value);
        }

        foreach (var label in asmStatement.GotoLabels)
            operands.Add(LirOperand.ForLabel(ResolveTarget(instruction.Block, label, asmStatement)));

        Emit(block, LirInstructionKind.InlineAssembly, null, operands.ToImmutable(), address: null, op: asmStatement.Text, conversionKind: null, callSignature: null, parallelCopies: copies.ToImmutable(), switchCases: default, target: asmStatement.IsGoto ? FindAsmGotoFallthrough(instruction.Block, asmStatement) : null, trueTarget: null, falseTarget: null, sourceStatement: asmStatement, sourceValue: null, sourceInstruction: instruction, valueNumber: null);

        foreach (var store in postStores)
        {
            var address = store.AddressExpression is null ? EmitAddress(block, store.Target) : EmitAddress(block, store.AddressExpression);
            Emit(block, LirInstructionKind.Store, null, ImmutableArray.Create(LirOperand.ForRegister(store.Register)), address, op: string.Empty, conversionKind: null, callSignature: null, parallelCopies: default, switchCases: default, target: null, trueTarget: null, falseTarget: null, sourceStatement: asmStatement, sourceValue: store.Target, sourceInstruction: instruction, valueNumber: null);
        }
    }

    private LirBlock? FindAsmGotoFallthrough(ControlFlowBlock source, GimpleAsmStatement statement)
    {
        foreach (var edge in source.Successors)
        {
            if (edge.Kind == ControlFlowEdgeKind.FallThrough && !edge.Target.IsExit)
                return GetBaseBlock(edge.Target);
        }

        foreach (var edge in source.Successors)
        {
            if (!edge.Target.IsExit)
                return GetBaseBlock(edge.Target);
        }

        return null;
    }

    private LirOperand MaterializeAsmRegisterInput(LirBlock block, GimpleAsmStatement statement, GimpleValue sourceValue, LirOperand value, GimpleStatementAnnotations instruction)
    {
        if (value.Kind == LirOperandKind.Register)
            return value;

        var register = NewVirtualRegister(value.Type, sourceName: null, valueNumber: null);
        Emit(block, LirInstructionKind.Copy, register, ImmutableArray.Create(value), address: null, op: string.Empty, conversionKind: null, callSignature: null, parallelCopies: default, switchCases: default, target: null, trueTarget: null, falseTarget: null, sourceStatement: statement, sourceValue: sourceValue, sourceInstruction: instruction, valueNumber: null);
        return LirOperand.ForRegister(register);
    }

    private static bool TryGetVariableDefinitionTarget(GimplePlace target, GimpleDefinition[] definitions, int startIndex)
    {
        for (var i = startIndex; i < definitions.Length; i++)
        {
            if (definitions[i].Target is not null && ReferenceSamePlace(definitions[i].Target!, target))
                return true;
        }
        return false;
    }

    private static bool ReferenceSamePlace(GimplePlace left, GimplePlace right)
    {
        if (ReferenceEquals(left, right))
            return true;
        if (left is GimpleSymbolValue leftSymbol && right is GimpleSymbolValue rightSymbol)
            return ReferenceEquals(leftSymbol.Symbol, rightSymbol.Symbol);
        if (left is GimpleTemporaryValue leftTemporary && right is GimpleTemporaryValue rightTemporary)
            return ReferenceEquals(leftTemporary, rightTemporary);
        return false;
    }

    private LirOperand EmitValue(LirBlock block, GimpleOperandInfo expression, LirVirtualRegister? destination = null)
    {
        if (expression.Name is not null && !expression.IsAddress)
            return GetOperand(expression.Name);

        if (expression.IsAddress)
        {
            var address = EmitAddress(block, expression);
            return EmitAddressValue(block, address, expression.Original, expression, destination);
        }

        return EmitValue(block, expression.Original, expression, destination);
    }

    private LirOperand EmitValue(LirBlock block, GimpleValue value)
        => EmitValue(block, value, expression: null, destination: null);

    /// <summary>Names an aggregate that already sits in memory by its address instead of copying it into a home</summary>
    private bool TryEmitAggregateInPlace(
        LirBlock block,
        GimpleStatementAnnotations instruction,
        int index,
        GimpleValue fallback,
        [NotNullWhen(true)] out LirOperand? operand)
    {
        operand = default;
        var expression = TryGetExpression(instruction, index, out var rewritten) ? rewritten : null;
        var value = expression?.Original ?? fallback;

        if (!GimpleTypes.IsAggregate(value.Type))
            return false;
        // A name already stands for storage the back end can address, and an address is a value of its own
        if (expression is not null && (expression.Name is not null || expression.IsAddress))
            return false;
        if (value is not (GimpleIndirectExpression or GimpleElementAccessExpression or
            GimpleMemberAccessExpression or GimpleSymbolValue or GimpleTemporaryValue))
        {
            return false;
        }

        operand = LirOperand.ForObjectAt(EmitAddress(block, value, expression));
        return true;
    }

    private LirOperand EmitValue(LirBlock block, GimpleValue value, GimpleOperandInfo? expression, LirVirtualRegister? destination = null)
    {
        switch (value)
        {
            case GimpleName name:
                return GetOperand(name);

            case GimpleSymbolValue symbolValue:
                if (expression?.Name is not null)
                    return GetOperand(expression.Name);
                if (symbolValue.Symbol is FunctionSymbol)
                    return LirOperand.ForSymbol(symbolValue.Symbol, new QualifiedType(TypeCatalog.Instance.PointerTo(symbolValue.Type)));
                return EmitLoad(block, EmitAddress(block, symbolValue), symbolValue.Type, value, expression, destination);

            case GimpleTemporaryValue temporary:
                if (expression?.Name is not null)
                    return GetOperand(expression.Name);
                return EmitLoad(block, EmitAddress(block, temporary), temporary.Type, value, expression, destination);

            case GimpleConstantValue constant:
                return ConstantOperand(constant);

            case GimpleAddressOfExpression addressOf:
                return EmitAddressOf(block, addressOf, expression, destination);

            case GimpleIndirectExpression indirect:
                return EmitLoad(block, EmitAddress(block, indirect, expression), indirect.Type, indirect, expression, destination);

            case GimpleElementAccessExpression elementAccess:
                return EmitLoad(block, EmitAddress(block, elementAccess, expression), elementAccess.Type, elementAccess, expression, destination);

            case GimpleMemberAccessExpression memberAccess:
                return EmitLoad(block, EmitAddress(block, memberAccess, expression), memberAccess.Type, memberAccess, expression, destination);

            case GimpleErrorValue:
                return LirOperand.Undefined(null, value.Type);

            default:
                _problems.Add(new LirProblem(LirProblemKind.UnsupportedNode, _currentInstruction?.Block, value, "Unsupported GIMPLE value in LIR lowering: " + value.Kind));
                return LirOperand.Undefined(null, value.Type);
        }
    }

    // A declaration address stays a symbol operand so direct references keep their relocation
    private LirOperand EmitAddressOf(LirBlock block, GimpleAddressOfExpression addressOf, GimpleOperandInfo? expression, LirVirtualRegister? destination)
    {
        if (addressOf.Target is GimpleSymbolValue functionValue && functionValue.Symbol is FunctionSymbol function)
        {
            if (function.IntrinsicKind is RuntimeIntrinsicKind.BuiltinVaStart or RuntimeIntrinsicKind.BuiltinVaArg)
            {
                _problems.Add(new LirProblem(
                    LirProblemKind.UnsupportedNode,
                    _currentInstruction?.Block,
                    addressOf,
                    "Cannot take address of compiler intrinsic. "));
                return LirOperand.Undefined(null, addressOf.Type);
            }

            return LirOperand.ForSymbol(functionValue.Symbol, addressOf.Type);
        }

        return EmitAddressValue(block, EmitAddress(block, addressOf.Target, GetChild(expression, 0)), addressOf.Type, addressOf, expression, destination);
    }

    /// <summary>Maps a conversion tree code onto the semantic conversion the pipeline records</summary>
    private static GimpleConversionKind ConversionKindOf(GimpleTreeCode code)
    {
        switch (code)
        {
            case GimpleTreeCode.FloatExpr:
            case GimpleTreeCode.FixTruncExpr:
            case GimpleTreeCode.ConvertExpr:
                return GimpleConversionKind.Explicit;
            case GimpleTreeCode.ViewConvertExpr:
                return GimpleConversionKind.Explicit;
            case GimpleTreeCode.NopExpr:
                return GimpleConversionKind.Implicit;
            default:
                return GimpleConversionKind.Identity;
        }
    }

    private ValueNumber? GetDefinitionValueNumber(GimpleStatementAnnotations instruction)
    {
        var definition = GetPrimaryDefinition(instruction);
        if (definition is null)
            return null;

        _function.ValueNumbering.TryGetValueNumber(definition, out var valueNumber);
        return valueNumber;
    }

    private LirOperand EmitCall(
        LirBlock block,
        GimpleStatementAnnotations instruction,
        GimpleCallStatement call,
        int functionIndex,
        LirVirtualRegister? destination)
    {
        if (TryGetRuntimeIntrinsic(call.Function, out var intrinsic))
        {
            switch (intrinsic)
            {
                case >= RuntimeIntrinsicKind.AtomicLoad:
                    return EmitAtomic(AtomicIntrinsics.GetOperation(intrinsic), block, instruction, call, functionIndex, destination);
                case RuntimeIntrinsicKind.BuiltinVaStart:
                    return EmitVaStart(block, instruction, call, functionIndex, destination);
                case RuntimeIntrinsicKind.BuiltinVaArg:
                    return EmitVaArg(block, instruction, call, functionIndex, destination);
                case RuntimeIntrinsicKind.StackAllocate:
                    return EmitStackIntrinsic(LirInstructionKind.StackAllocate, block, instruction, call, functionIndex, destination);
                case RuntimeIntrinsicKind.StackSave:
                    return EmitStackIntrinsic(LirInstructionKind.StackSave, block, instruction, call, functionIndex, destination);
                case RuntimeIntrinsicKind.StackRestore:
                    return EmitStackIntrinsic(LirInstructionKind.StackRestore, block, instruction, call, functionIndex, destination);
            }
        }

        if (call.Function is GimpleSymbolValue callee && TargetRegisterInfo.IsInlineMultiplyAdd(_target, callee.Symbol))
            return EmitMultiplyAddCall(block, instruction, call, functionIndex, destination);

        var operands = ImmutableArray.CreateBuilder<LirOperand>(call.Arguments.Length + 1);
        operands.Add(EmitCallOperand(block, instruction, functionIndex, call.Function));
        for (var i = 0; i < call.Arguments.Length; i++)
        {
            operands.Add(TryEmitComposedArgument(block, call, i) ??
                TryEmitArgumentInPlace(block, instruction, call, functionIndex + 1 + i, i) ??
                TryEmitFoldedPointerArgument(block, instruction, functionIndex + 1 + i) ??
                EmitCallOperand(block, instruction, functionIndex + 1 + i, call.Arguments[i]));
        }

        // A destination the renamer left in memory still needs the result materialized before it is stored
        var storesToMemory = call.Lhs is not null && GetPrimaryDefinition(instruction) is null;
        var needsResult = destination is not null || storesToMemory || RequiresMaterializedCallResult(call.Type);
        LirVirtualRegister? result = call.IsTailCall || IsVoid(call.Type) || !needsResult
            ? null
            : destination ?? NewVirtualRegister(call.Type, sourceName: null, valueNumber: null);
        if (call.Unwind.LandingPad is not null)
            block.UnwindTarget = ResolveTarget(instruction.Block, call.Unwind.LandingPad, call);

        Emit(block, LirInstructionKind.Call, result, operands.ToImmutable(), address: null, op: call.IsTailCall ? LirInstruction.TailCall : string.Empty, conversionKind: null,
            callSignature: call.FunctionType, parallelCopies: default, switchCases: default, target: block.UnwindTarget, trueTarget: null, falseTarget: null,
            sourceStatement: call, sourceValue: null, sourceInstruction: instruction, valueNumber: GetDefinitionValueNumber(instruction),
            treeCode: GimpleTreeCode.CallExpr);
        // Reaching past the call would make the allocator carry the address in a callee-saved register,
        // and the prologue, every epilogue and the wider frame cost more than recomputing it does
        _symbolBases.Clear();
        _displacedBases.Clear();
        _indexedBases.Clear();
        return result is null ? LirOperand.Void : LirOperand.ForRegister(result);
    }

    private LirOperand EmitMultiplyAddCall(LirBlock block, GimpleStatementAnnotations instruction, GimpleCallStatement call, int functionIndex, LirVirtualRegister? destination)
    {
        if (destination is null && (call.Lhs is null || GetPrimaryDefinition(instruction) is not null))
            return LirOperand.Void;

        LirVirtualRegister result = destination ?? NewVirtualRegister(call.Type, sourceName: null, valueNumber: null);
        ImmutableArray<LirOperand> operands = [.. call.Arguments.Select((argument, i) => EmitCallOperand(block, instruction, functionIndex + 1 + i, argument))];
        Emit(block, LirInstructionKind.MultiplyAdd, result, operands, address: null, op: GimpleOperators.Name(GimpleTreeCode.FmaExpr), conversionKind: null, callSignature: null,
            parallelCopies: default, switchCases: default, target: null, trueTarget: null, falseTarget: null, sourceStatement: call, sourceValue: null,
            sourceInstruction: instruction, valueNumber: null, treeCode: GimpleTreeCode.FmaExpr);
        return LirOperand.ForRegister(result);
    }

    private LirOperand EmitAtomic(AtomicOperation operation, LirBlock block, GimpleStatementAnnotations instruction, GimpleCallStatement call, int functionIndex,
        LirVirtualRegister? destination)
    {
        // The optimizer has already kept the order that a signal fence asks for
        if (operation == AtomicOperation.SignalFence)
            return LirOperand.Void;

        MemoryOrder order = AtomicIntrinsics.GetOrder(call);
        LirInstructionKind kind = order != MemoryOrder.Relaxed ? LirInstructionKind.Atomic : operation switch
        {
            AtomicOperation.Load => LirInstructionKind.Load,
            AtomicOperation.Store => LirInstructionKind.Store,
            _ => LirInstructionKind.Atomic,
        };
        LirAddress? address = null;
        var operands = ImmutableArray.CreateBuilder<LirOperand>();
        if (operation != AtomicOperation.ThreadFence)
        {
            GimpleOperandInfo? pointer = TryGetExpression(instruction, functionIndex + 1, out GimpleOperandInfo expression) ? expression : null;
            address = PointerTarget(block, call.Arguments[0], pointer, ((PointerType)call.Arguments[0].Type.Type).PointeeType);
            for (int i = 1; i < call.Arguments.Length - 1; i++)
                operands.Add(EmitCallOperand(block, instruction, functionIndex + 1 + i, call.Arguments[i]));
        }

        LirVirtualRegister? result = destination;
        if (result is null && !IsVoid(call.Type) && (operation == AtomicOperation.Load || call.Lhs is not null && GetPrimaryDefinition(instruction) is null))
            result = NewVirtualRegister(call.Type, sourceName: null, valueNumber: null);
        Emit(block, kind, result, operands.ToImmutable(), address, op: string.Empty, conversionKind: null, callSignature: null, parallelCopies: default, switchCases: default,
            target: null, trueTarget: null, falseTarget: null, sourceStatement: call, sourceValue: null, sourceInstruction: instruction, valueNumber: null,
            atomic: new LirAtomic(operation, order));
        return result is null ? LirOperand.Void : LirOperand.ForRegister(result);
    }

    // Registers and the outgoing area copy an aggregate straight from where it lies, a callee-owned copy still needs one of its own
    private LirOperand? TryEmitArgumentInPlace(LirBlock block, GimpleStatementAnnotations instruction, GimpleCallStatement call, int operandIndex, int argumentIndex)
    {
        var argument = call.Arguments[argumentIndex];
        if (!GimpleTypes.IsAggregate(argument.Type) || GimpleTypes.IsVolatileOrAtomic(argument.Type) || !IsComposableArgument(call, argumentIndex) ||
            CAbi.ClassifyValue(_target, argument.Type, isReturn: false, isVariadicUnnamedArgument: false).PassingKind is not
                (AbiPassingKind.Scalar or AbiPassingKind.MultiRegister or AbiPassingKind.Stack))
        {
            return null;
        }

        return TryEmitAggregateInPlace(block, instruction, operandIndex, argument, out var operand) ? operand : null;
    }

    private LirOperand? TryEmitFoldedPointerArgument(LirBlock block, GimpleStatementAnnotations instruction, int index)
    {
        if (!TryGetExpression(instruction, index, out GimpleOperandInfo expression) || expression.IsAddress || expression.Name is not GimpleName name ||
            !_foldedPointers.TryGetValue(name, out FoldedOffset offset))
            return null;

        return LirOperand.ForAddress(ShareDisplacedBase(block, FoldedAddress(block, offset, ((PointerType)name.Type.Type).PointeeType)));
    }

    private LirOperand EmitCallOperand(LirBlock block, GimpleStatementAnnotations instruction, int index, GimpleValue original)
        => TryGetExpression(instruction, index, out var expression)
            ? EmitValue(block, expression)
            : EmitValue(block, original);

    private bool RequiresMaterializedCallResult(QualifiedType type)
    {
        if (IsVoid(type))
            return false;

        return type.Type is RVVectorType || CAbi.RequiresHiddenReturnBuffer(_target, type);
    }

    private LirOperand EmitStackIntrinsic(
        LirInstructionKind kind,
        LirBlock block,
        GimpleStatementAnnotations instruction,
        GimpleCallStatement call,
        int functionIndex,
        LirVirtualRegister? destination)
    {
        var operands = ImmutableArray.CreateBuilder<LirOperand>(call.Arguments.Length);
        for (var i = 0; i < call.Arguments.Length; i++)
            operands.Add(EmitCallOperand(block, instruction, functionIndex + 1 + i, call.Arguments[i]));

        LirVirtualRegister? result = IsVoid(call.Type)
            ? null
            : destination ?? NewVirtualRegister(call.Type, sourceName: null, valueNumber: null);

        Emit(block, kind, result, operands.ToImmutable(), address: null, op: string.Empty, conversionKind: null,
            callSignature: null, parallelCopies: default, switchCases: default, target: null, trueTarget: null, falseTarget: null,
            sourceStatement: call, sourceValue: null, sourceInstruction: instruction, valueNumber: null);
        return result is null ? LirOperand.Void : LirOperand.ForRegister(result);
    }

    private LirOperand EmitVaStart(
        LirBlock block,
        GimpleStatementAnnotations instruction,
        GimpleCallStatement call,
        int functionIndex,
        LirVirtualRegister? destination)
    {
        if (call.Arguments.Length > 1)
        {
            _problems.Add(new LirProblem(
                LirProblemKind.UnsupportedNode,
                instruction.Block,
                call,
                "__builtin_va_start expects zero or one explicit argument after macro expansion."));
        }

        var operands = ImmutableArray.CreateBuilder<LirOperand>(call.Arguments.Length);
        for (var i = 0; i < call.Arguments.Length; i++)
            operands.Add(EmitCallOperand(block, instruction, functionIndex + 1 + i, call.Arguments[i]));

        LirVirtualRegister? result = IsVoid(call.Type)
            ? null
            : destination ?? NewVirtualRegister(call.Type, sourceName: null, valueNumber: null);

        Emit(block, LirInstructionKind.VaStart, result, operands.ToImmutable(), address: null, op: string.Empty, conversionKind: null,
            callSignature: null, parallelCopies: default, switchCases: default, target: null, trueTarget: null, falseTarget: null,
            sourceStatement: call, sourceValue: null, sourceInstruction: instruction, valueNumber: GetDefinitionValueNumber(instruction));
        return result is null ? LirOperand.Void : LirOperand.ForRegister(result);
    }

    private LirOperand EmitVaArg(
        LirBlock block,
        GimpleStatementAnnotations instruction,
        GimpleCallStatement call,
        int functionIndex,
        LirVirtualRegister? destination)
    {
        if (call.Arguments.Length is not (4 or 5))
        {
            _problems.Add(new LirProblem(
                LirProblemKind.UnsupportedNode,
                instruction.Block,
                call,
                "__builtin_va_arg expects a va_list pointer, kind, size, and alignment."));
        }

        var operands = ImmutableArray.CreateBuilder<LirOperand>(call.Arguments.Length);
        for (var i = 0; i < call.Arguments.Length; i++)
            operands.Add(EmitCallOperand(block, instruction, functionIndex + 1 + i, call.Arguments[i]));

        LirVirtualRegister? result = IsVoid(call.Type)
            ? null
            : destination ?? NewVirtualRegister(call.Type, sourceName: null, valueNumber: null);

        Emit(block, LirInstructionKind.VaArg, result, operands.ToImmutable(), address: null, op: string.Empty, conversionKind: null,
            callSignature: null, parallelCopies: default, switchCases: default, target: null, trueTarget: null, falseTarget: null,
            sourceStatement: call, sourceValue: null, sourceInstruction: instruction, valueNumber: GetDefinitionValueNumber(instruction));
        return result is null ? LirOperand.Void : LirOperand.ForRegister(result);
    }

    private static bool TryGetRuntimeIntrinsic(GimpleValue value, out RuntimeIntrinsicKind intrinsic)
    {
        while (true)
        {
            switch (value)
            {
                case GimpleAddressOfExpression address:
                    value = address.Target;
                    continue;
                case GimpleSymbolValue symbol when symbol.Symbol is FunctionSymbol function && function.IntrinsicKind != RuntimeIntrinsicKind.None:
                    intrinsic = function.IntrinsicKind;
                    return true;
                default:
                    intrinsic = RuntimeIntrinsicKind.None;
                    return false;
            }
        }
    }

    private LirOperand EmitLoad(LirBlock block, LirAddress address, QualifiedType type, GimpleValue sourceValue, GimpleOperandInfo? expression, LirVirtualRegister? destination = null)
    {
        var result = GetResultRegister(type, GetValueNumber(expression), destination);
        Emit(block, LirInstructionKind.Load, result, ImmutableArray<LirOperand>.Empty, address, op: string.Empty, conversionKind: null,
            callSignature: null, parallelCopies: default, switchCases: default, target: null, trueTarget: null, falseTarget: null,
            sourceStatement: _currentInstruction?.Statement, sourceValue: sourceValue, sourceInstruction: _currentInstruction, valueNumber: GetValueNumber(expression));
        return LirOperand.ForRegister(result);
    }

    private LirOperand EmitAddressValue(LirBlock block, LirAddress address, GimpleValue sourceValue, GimpleOperandInfo? expression, LirVirtualRegister? destination = null)
        => EmitAddressValue(block, address, new QualifiedType(TypeCatalog.Instance.PointerTo(address.ElementType)), sourceValue, expression, destination);
    private LirOperand EmitAddressValue(LirBlock block, LirAddress address, QualifiedType resultType, GimpleValue sourceValue, GimpleOperandInfo? expression, LirVirtualRegister? destination = null)
    {
        var result = GetResultRegister(resultType, expression, destination);
        Emit(block, LirInstructionKind.AddressOf, result, ImmutableArray<LirOperand>.Empty, address, op: string.Empty, conversionKind: null,
            callSignature: null, parallelCopies: default, switchCases: default, target: null, trueTarget: null, falseTarget: null,
            sourceStatement: _currentInstruction?.Statement, sourceValue: sourceValue, sourceInstruction: _currentInstruction, valueNumber: GetValueNumber(expression));
        if (address.Kind == LirAddressKind.StackSlot && !result.HasFixedRegister)
            _frameAddresses[result] = address;
        return LirOperand.ForRegister(result);
    }

    private LirAddress EmitAddress(LirBlock block, GimpleOperandInfo expression)
    {
        if (expression.Name is not null && expression.IsAddress)
            return EmitPromotedAddress(block, expression);

        return EmitAddress(block, expression.Original, expression);
    }

    private LirAddress EmitAddress(LirBlock block, GimplePlace place)
        => EmitAddress(block, place, expression: null);

    private LirAddress EmitAddress(LirBlock block, GimplePlace place, GimpleOperandInfo? expression)
        => EmitAddress(block, (GimpleValue)place, expression);

    private LirAddress EmitAddress(LirBlock block, GimpleValue value, GimpleOperandInfo? expression)
    {
        if (expression?.Name is not null && expression.IsAddress)
            return EmitPromotedAddress(block, expression);

        switch (value)
        {
            case GimpleSymbolValue symbolValue:
                if (_stackSlotsBySymbol.TryGetValue(symbolValue.Symbol, out var slot))
                    return LirAddress.ForStackSlot(slot);
                if (_indirectParameters.TryGetValue(symbolValue.Symbol, out var incoming))
                    return LirAddress.Indirect(LirOperand.ForRegister(incoming), symbolValue.Type);

                if (_localDeclarationsBySymbol.TryGetValue(symbolValue.Symbol, out var declaration) && IsStackAllocatedLocal(declaration))
                    return LirAddress.ForStackSlot(GetOrCreateStackSlot(declaration));

                return ShareSymbolBase(block, symbolValue);

            case GimpleTemporaryValue temporary:
                return LirAddress.ForStackSlot(GetOrCreateStackSlot(temporary));

            case GimpleIndirectExpression indirect:
                return PointerTarget(block, indirect.Address, GetChild(expression, 0), indirect.Type);

            case GimpleElementAccessExpression elementAccess:
                return EmitElementAddress(block, elementAccess, expression);

            case GimpleMemberAccessExpression memberAccess:
                return EmitMemberAddress(block, memberAccess, expression);

            default:
                _problems.Add(new LirProblem(LirProblemKind.InvalidAddress, _currentInstruction?.Block, value, $"Cannot form an LIR address for GIMPLE value: {value.Kind}"));
                return LirAddress.Indirect(LirOperand.Undefined(null, value.Type), value.Type);
        }
    }

    private LirAddress EmitElementAddress(LirBlock block, GimpleElementAccessExpression elementAccess, GimpleOperandInfo? expression)
    {
        var baseExpression = GetChild(expression, 0);
        LirAddress baseAddress;
        if (baseExpression is null ? elementAccess.Expression is GimpleAddressOfExpression : baseExpression.Original is GimpleAddressOfExpression && baseExpression.Children.Length == 1)
        {
            // Indexing the address of a place addresses past that place, with nothing to compute into a register
            baseAddress = baseExpression is null
                ? EmitAddress(block, ((GimpleAddressOfExpression)elementAccess.Expression).Target)
                : EmitAddress(block, baseExpression.Children[0]);
        }
        else if (elementAccess.Expression.Type.Type is PointerType)
        {
            bool indexed = elementAccess.Index is not null && elementAccess.Index is not GimpleConstantValue;
            baseAddress = PointerTarget(block, elementAccess.Expression, baseExpression, elementAccess.Type, indexed);
        }
        else if (baseExpression is not null && baseExpression.IsAddress)
        {
            baseAddress = EmitAddress(block, baseExpression);
        }
        else if (elementAccess.Expression is GimplePlace basePlace)
        {
            baseAddress = EmitAddress(block, basePlace, baseExpression);
        }
        else
        {
            baseAddress = LirAddress.Indirect(baseExpression is null ? EmitValue(block, elementAccess.Expression) : EmitValue(block, baseExpression), elementAccess.Type);
        }

        LirOperand? index = null;
        GimpleOperandInfo? indexExpression = null;
        GimpleName? indexName = null;
        long steps = 0;
        if (elementAccess.Index is not null)
        {
            indexExpression = GetChild(expression, 1);
            indexName = indexExpression is null ? elementAccess.Index as GimpleName : indexExpression.IsAddress ? null : indexExpression.Name;
            if (indexName is not null && _foldedIndices.TryGetValue(indexName, out FoldedOffset folded))
            {
                indexName = folded.Base;
                steps = folded.Displacement;
                index = GetOperand(folded.Base);
            }
            else
                index = indexExpression is null ? EmitValue(block, elementAccess.Index) : EmitValue(block, indexExpression);
        }

        var scale = _target.SizeOf(elementAccess.Type);
        bool sharedIndex = AddressIndexKey(indexName) is object indexKey && _sharedAddressKeys.Contains(indexKey);
        if (sharedIndex)
            index = WidenAddressIndex(block, index);
        LirAddress element = LirAddress.Element(baseAddress, index, elementAccess.Type, scale);
        if (sharedIndex)
            element = ShareIndexedBase(block, element);
        if (steps != 0)
            element = LirAddress.ForField(element, null, elementAccess.Type, checked((int)(steps * scale)));
        return ShareDisplacedBase(block, element);
    }

    private LirAddress ShareIndexedBase(LirBlock block, LirAddress element)
    {
        if (_currentGimpleBlock is null || !_target.IsRiscV ||
            element.Index?.Kind != LirOperandKind.Register || element.Index.Register is not LirVirtualRegister indexRegister ||
            element.BaseAddress?.Kind != LirAddressKind.Indirect || element.BaseAddress.BaseOperand?.Kind != LirOperandKind.Register ||
            element.BaseAddress.BaseOperand.Register is not LirVirtualRegister baseRegister)
        {
            return element;
        }

        (LirVirtualRegister, LirVirtualRegister, int) key = (baseRegister, indexRegister, element.Scale);
        if (!_indexedBases.TryGetValue(key, out (LirVirtualRegister Register, ControlFlowBlock Block) cached) || !cached.Block.Dominates(_currentGimpleBlock))
        {
            LirVirtualRegister result = NewVirtualRegister(new QualifiedType(TypeCatalog.Instance.PointerTo(element.ElementType)), sourceName: null, valueNumber: null);
            Emit(block, LirInstructionKind.AddressOf, result, ImmutableArray<LirOperand>.Empty, element,
                op: string.Empty, conversionKind: null, callSignature: null, parallelCopies: default, switchCases: default, target: null, trueTarget: null,
                falseTarget: null, sourceStatement: null, sourceValue: null, sourceInstruction: null, valueNumber: null);
            cached = (result, _currentGimpleBlock);
            _indexedBases[key] = cached;
        }

        return LirAddress.Indirect(LirOperand.ForRegister(cached.Register), element.ElementType);
    }

    // A displacement past what a memory operand carries is added to the base ahead of the access, once for the accesses near it
    private LirAddress ShareDisplacedBase(LirBlock block, LirAddress address)
    {
        if (_currentGimpleBlock is null || !TryGetRegisterDisplacement(address, out LirAddress root, out LirVirtualRegister? baseRegister, out long displacement) ||
            baseRegister.ValueNumber is not ValueNumber baseNumber || !TargetRegisterInfo.TrySplitDisplacement(_target, displacement, out long high, out int low))
        {
            return address;
        }

        if (!_displacedBases.TryGetValue((baseRegister, high), out (LirVirtualRegister Register, ControlFlowBlock Block) cached) || !cached.Block.Dominates(_currentGimpleBlock))
        {
            if (!_sharedAddressKeys.Contains((baseNumber.Id, high)))
                return address;
            var byteType = new QualifiedType(TypeCatalog.Instance.Char);
            LirVirtualRegister result = NewVirtualRegister(new QualifiedType(TypeCatalog.Instance.PointerTo(byteType)), sourceName: null, valueNumber: null);
            Emit(block, LirInstructionKind.AddressOf, result, ImmutableArray<LirOperand>.Empty, LirAddress.ForField(root, null, byteType, checked((int)high)),
                op: string.Empty, conversionKind: null, callSignature: null, parallelCopies: default, switchCases: default, target: null, trueTarget: null,
                falseTarget: null, sourceStatement: null, sourceValue: null, sourceInstruction: null, valueNumber: null);
            cached = (result, _currentGimpleBlock);
            _displacedBases[(baseRegister, high)] = cached;
        }

        return LirAddress.ForField(LirAddress.Indirect(LirOperand.ForRegister(cached.Register), root.ElementType), address.Field, address.ElementType, low);
    }

    private static bool TryGetRegisterDisplacement(LirAddress address, out LirAddress root, [NotNullWhen(true)] out LirVirtualRegister? register, out long displacement)
    {
        displacement = 0;
        root = address;
        register = null;
        while (root.BaseAddress is LirAddress inner)
        {
            if (root.Kind == LirAddressKind.Field)
                displacement += root.Displacement;
            else if (root.Kind == LirAddressKind.Element && root.Index is LirOperand index && index.Kind == LirOperandKind.Immediate &&
                     index.Immediate is not null and not string && ScalarEvolution.TryGetInteger(index.Immediate, out long element))
                displacement += element * root.Scale;
            else if (root.Kind != LirAddressKind.Element || root.Index is not null)
                return false;
            root = inner;
        }

        if (root.Kind != LirAddressKind.Indirect || root.BaseOperand is not LirOperand operand || operand.Kind != LirOperandKind.Register)
            return false;
        register = operand.Register;
        return register is not null;
    }
    // Widening here instead of in the emitter gives the value a register and shares it across a block
    private LirOperand? WidenAddressIndex(LirBlock block, LirOperand? index)
    {
        if (index is null || index.Kind != LirOperandKind.Register || index.Register is null)
            return index;

        // Only a scaled-index addressing mode reads the index as a register of its own
        if (!TargetRegisterInfo.IsX86(_target))
            return index;

        var register = index.Register;
        if (register.RegisterClass is not (LirRegisterClass.General or LirRegisterClass.Address))
            return index;
        if (register.Type.Type.Kind is not (TypeKind.Builtin or TypeKind.Enum))
            return index;

        var pointerSize = Math.Max(1, _target.PointerSize);
        if (Math.Max(1, _target.SizeOf(register.Type)) >= pointerSize)
            return index;
        if (!TryGetPointerSizedIntegerType(register.Type, pointerSize, out var widenedType))
            return index;

        if (_widenedIndices.TryGetValue(register, out var cached))
            return LirOperand.ForRegister(cached);

        var result = NewVirtualRegister(widenedType, sourceName: null, valueNumber: null);
        Emit(block, LirInstructionKind.Convert, result, ImmutableArray.Create(index), address: null,
            op: GimpleOperators.Name(GimpleTreeCode.NopExpr), conversionKind: GimpleConversionKind.Implicit,
            callSignature: null, parallelCopies: default, switchCases: default, target: null, trueTarget: null,
            falseTarget: null, sourceStatement: null, sourceValue: null, sourceInstruction: null, valueNumber: null);
        _widenedIndices.Add(register, result);
        return LirOperand.ForRegister(result);
    }

    /// <summary>
    /// Computes a symbol's address into a register once and reuses it wherever that computation
    /// dominates, which is what a target without a symbolic memory operand otherwise repeats at
    /// every access. The address is invariant, so the only question is reach, not validity.
    /// </summary>
    private LirAddress ShareSymbolBase(LirBlock block, GimpleSymbolValue symbolValue)
    {
        var symbol = symbolValue.Symbol;
        if (_currentGimpleBlock is null || !TargetRegisterInfo.MaterializesSymbolAddresses(_target))
            return LirAddress.ForSymbol(symbol, symbolValue.Type);

        if (_symbolBases.TryGetValue(symbol, out var cached) && cached.Block.Dominates(_currentGimpleBlock))
            return LirAddress.Indirect(LirOperand.ForRegister(cached.Register), symbolValue.Type);

        var pointerType = new QualifiedType(TypeCatalog.Instance.PointerTo(symbolValue.Type));
        // Inside a loop the address would be recomputed every iteration, so one copy ahead of the loop serves them all
        if (!IsFrameResident(symbol) && TryGetHoistingLoop(out var loop, out var preheader) && TryReserveLoopValue(loop, preheader))
        {
            var hoisted = NewVirtualRegister(pointerType, sourceName: null, valueNumber: null);
            Emit(preheader, LirInstructionKind.AddressOf, hoisted, ImmutableArray<LirOperand>.Empty,
                LirAddress.ForSymbol(symbol, symbolValue.Type), op: string.Empty, conversionKind: null,
                callSignature: null, parallelCopies: default, switchCases: default, target: null, trueTarget: null,
                falseTarget: null, sourceStatement: null, sourceValue: null, sourceInstruction: null, valueNumber: null);
            _symbolBases[symbol] = (hoisted, loop.Preheader!);
            return LirAddress.Indirect(LirOperand.ForRegister(hoisted), symbolValue.Type);
        }

        // One address has to serve several accesses, or the emitter scratch is the cheaper way to get it
        if (!_sharedSymbols.Contains(symbol))
            return LirAddress.ForSymbol(symbol, symbolValue.Type);

        var result = NewVirtualRegister(pointerType, sourceName: null, valueNumber: null);
        Emit(block, LirInstructionKind.AddressOf, result, ImmutableArray<LirOperand>.Empty,
            LirAddress.ForSymbol(symbol, symbolValue.Type), op: string.Empty, conversionKind: null,
            callSignature: null, parallelCopies: default, switchCases: default, target: null, trueTarget: null,
            falseTarget: null, sourceStatement: null, sourceValue: null, sourceInstruction: null, valueNumber: null);
        _symbolBases[symbol] = (result, _currentGimpleBlock);
        return LirAddress.Indirect(LirOperand.ForRegister(result), symbolValue.Type);
    }

    /// <summary>
    /// Picks the symbols whose address earns a register. A single access already costs what the
    /// emitter scratch costs, and reuse only carries as far as a call, so the promise of a saving
    /// is a block that reads the symbol twice; reaching further is what the dominance test adds on
    /// top. Holding more than a handful of addresses gives back in spills what the sharing saved.
    /// </summary>
    private void CountSharedSymbols()
    {
        _sharedSymbols.Clear();
        if (!TargetRegisterInfo.MaterializesSymbolAddresses(_target))
            return;

        var repeats = new Dictionary<Symbol, int>();
        var counts = new Dictionary<object, int>();
        foreach (var gimpleBlock in _function.Blocks)
        {
            counts.Clear();
            foreach (var instruction in gimpleBlock.Statements)
                CountStatementAddressKeys(instruction.Statement, counts);

            foreach (var pair in counts)
            {
                if (pair.Value <= 1 || pair.Key is not Symbol symbol)
                    continue;
                repeats.TryGetValue(symbol, out var best);
                repeats[symbol] = Math.Max(best, pair.Value);
            }
        }

        foreach (var pair in repeats.OrderByDescending(static pair => pair.Value))
        {
            if (_sharedSymbols.Count == MaxSharedSymbolBases)
                break;
            if (!IsFrameResident(pair.Key))
                _sharedSymbols.Add(pair.Key);
        }
    }

    // A symbol the frame holds is reached through the stack pointer, not through an address of its own
    private bool IsFrameResident(Symbol symbol)
        => _stackSlotsBySymbol.ContainsKey(symbol) || _indirectParameters.ContainsKey(symbol) || _parameterParts.ContainsKey(symbol) ||
            (_localDeclarationsBySymbol.TryGetValue(symbol, out var declaration) && IsStackAllocatedLocal(declaration));

    // One widened value has to replace several, or the emitter temporary is the cheaper way to get it
    private void CountSharedAddressKeys(GimpleBlockAnnotations gimpleBlock)
    {
        _sharedAddressKeys.Clear();
        var counts = new Dictionary<object, int>();
        foreach (var instruction in gimpleBlock.Statements)
        {
            CountStatementAddressKeys(instruction.Statement, counts);
            foreach (GimpleOperandInfo operand in instruction.Operands)
                CountDisplacedKeys(operand, counts);
        }

        foreach (var pair in counts)
        {
            if (pair.Value > 1)
                _sharedAddressKeys.Add(pair.Key);
        }
    }

    // The operands, not the statement, hold the names the address is emitted from
    private void CountDisplacedKeys(GimpleOperandInfo operand, Dictionary<object, int> counts)
    {
        if (operand.Original is GimpleMemberAccessExpression or GimpleElementAccessExpression && TryGetDisplacedKey(operand, out object? key))
        {
            counts.TryGetValue(key, out int count);
            counts[key] = count + 1;
            return;
        }
        foreach (GimpleOperandInfo child in operand.Children)
            CountDisplacedKeys(child, counts);
    }

    private void CountStatementAddressKeys(GimpleStatement statement, Dictionary<object, int> counts)
    {
        switch (statement)
        {
            case GimpleAssignStatement assign:
                CountValueAddressKeys(assign.Lhs, counts);
                foreach (var operand in assign.Operands)
                    CountValueAddressKeys(operand, counts);
                break;
            case GimpleCallStatement call:
                CountValueAddressKeys(call.Lhs, counts);
                foreach (var argument in call.Arguments)
                    CountValueAddressKeys(argument, counts);
                break;
            case GimpleCondStatement branch:
                CountValueAddressKeys(branch.Lhs, counts);
                CountValueAddressKeys(branch.Rhs, counts);
                break;
            case GimpleReturnStatement @return:
                CountValueAddressKeys(@return.Expression, counts);
                break;
            case GimpleSwitchStatement dispatch:
                CountValueAddressKeys(dispatch.Expression, counts);
                break;
        }
    }

    // An unrecognized node only hides accesses, which leaves the sharing out and changes nothing else
    private void CountValueAddressKeys(GimpleValue? value, Dictionary<object, int> counts)
    {
        switch (value)
        {
            case null:
                return;
            case GimpleName name when _foldedPointers.TryGetValue(name, out FoldedOffset folded):
                CountValueAddressKeys(folded.Base, counts);
                if (folded.Index is GimpleName foldedIndex)
                    CountIndexKey(foldedIndex, counts);
                return;
            case GimpleSymbolValue symbolValue:
                counts.TryGetValue(symbolValue.Symbol, out var symbolCount);
                counts[symbolValue.Symbol] = symbolCount + 1;
                return;
            case GimpleElementAccessExpression element:
                CountValueAddressKeys(element.Expression, counts);
                CountValueAddressKeys(element.Index, counts);
                if (element.Index is GimpleName indexName)
                    CountIndexKey(_foldedIndices.TryGetValue(indexName, out FoldedOffset steps) ? steps.Base : indexName, counts);
                return;
            case GimpleMemberAccessExpression member:
                CountValueAddressKeys(member.Expression, counts);
                return;
            case GimpleIndirectExpression indirect:
                CountValueAddressKeys(indirect.Address, counts);
                return;
            case GimpleAddressOfExpression address:
                CountValueAddressKeys(address.Target, counts);
                return;
            case GimpleUnaryExpression unary:
                CountValueAddressKeys(unary.Operand, counts);
                return;
            case GimpleBinaryExpression binary:
                CountValueAddressKeys(binary.Left, counts);
                CountValueAddressKeys(binary.Right, counts);
                return;
            case GimpleConversionExpression conversion:
                CountValueAddressKeys(conversion.Operand, counts);
                return;
            case GimpleCastExpression cast:
                CountValueAddressKeys(cast.Operand, counts);
                return;
        }
    }

    private static void CountIndexKey(GimpleName index, Dictionary<object, int> counts)
    {
        object key = AddressIndexKey(index)!;
        counts.TryGetValue(key, out int count);
        counts[key] = count + 1;
    }

    private static object? AddressIndexKey(GimpleName? index)
        => index is null ? null : (index.Variable, index.Version);

    // The same walk as the address emission, keyed by the value number the emitted base register carries
    private bool TryGetDisplacedKey(GimpleOperandInfo place, [NotNullWhen(true)] out object? key)
    {
        key = null;
        long displacement = 0;
        GimpleOperandInfo current = place;
        GimpleName? pointer = null;
        while (pointer is null)
        {
            if (current.Children.Length == 0)
                return false;
            GimpleOperandInfo inner = current.Children[0];
            switch (current.Original)
            {
                case GimpleMemberAccessExpression member:
                    displacement += GetFieldOffset(member.Field);
                    if (!member.ThroughPointer)
                        current = inner;
                    else if (inner.Name is GimpleName memberBase)
                        pointer = memberBase;
                    else
                        return false;
                    break;
                case GimpleElementAccessExpression element when element.Index is GimpleConstantValue constant &&
                                                                 ScalarEvolution.TryGetInteger(constant.Value, out long index):
                    displacement += index * _target.SizeOf(element.Type);
                    if (element.Expression.Type.Type is not PointerType)
                        current = inner;
                    else if (inner.Name is GimpleName elementBase)
                        pointer = elementBase;
                    else
                        return false;
                    break;
                case GimpleIndirectExpression when inner.Name is GimpleName address:
                    pointer = address;
                    break;
                default:
                    return false;
            }
        }

        if (!_function.ValueNumbering.TryGetValueNumber(pointer, out ValueNumber? number) || number is null ||
            !TargetRegisterInfo.TrySplitDisplacement(_target, displacement, out long high, out _))
        {
            return false;
        }
        key = (number.Id, high);
        return true;
    }

    private bool TryGetPointerSizedIntegerType(QualifiedType source, int pointerSize, out QualifiedType type)
    {
        var unsigned = !GimpleTypes.IsSigned(source, _target);
        foreach (var candidate in new[]
        {
            unsigned ? TypeCatalog.Instance.UnsignedLong : TypeCatalog.Instance.Long,
            unsigned ? TypeCatalog.Instance.UnsignedLongLong : TypeCatalog.Instance.LongLong,
        })
        {
            type = new QualifiedType(candidate);
            if (_target.SizeOf(type) == pointerSize)
                return true;
        }

        type = default;
        return false;
    }

    private LirOperand EmitPointerElementBaseValue(LirBlock block, GimpleValue originalBase, GimpleOperandInfo? rewrittenBase)
        => rewrittenBase is null ? EmitValue(block, originalBase) : EmitValue(block, rewrittenBase);
    private LirAddress EmitMemberAddress(LirBlock block, GimpleMemberAccessExpression memberAccess, GimpleOperandInfo? expression)
    {
        var baseExpression = GetChild(expression, 0);
        LirAddress baseAddress;
        if (memberAccess.ThroughPointer)
        {
            baseAddress = PointerTarget(block, memberAccess.Expression, baseExpression, memberAccess.Expression.Type);
        }
        else if (baseExpression is not null && baseExpression.IsAddress)
        {
            baseAddress = EmitAddress(block, baseExpression);
        }
        else if (memberAccess.Expression is GimplePlace basePlace)
        {
            baseAddress = EmitAddress(block, basePlace, baseExpression);
        }
        else
        {
            baseAddress = LirAddress.Indirect(baseExpression is null ? EmitValue(block, memberAccess.Expression) : EmitValue(block, baseExpression), memberAccess.Expression.Type);
        }

        return ShareDisplacedBase(block, LirAddress.ForField(baseAddress, memberAccess.Field, memberAccess.Type, GetFieldOffset(memberAccess.Field)));
    }

    private LirAddress EmitPromotedAddress(LirBlock block, GimpleOperandInfo expression)
    {
        var name = expression.Name!;
        if (name.Variable.Kind != GimpleVariableKind.Temporary)
        {
            _problems.Add(new LirProblem(
            LirProblemKind.PromotedAddressTakenValue,
            _currentInstruction?.Block,
            expression.Original,
            $"Address was requested for promoted GIMPLE value '{name}'."));
        }

        LirStackSlot slot;
        if (name.Variable.Symbol is not null)
            slot = GetOrCreateStackSlot(name.Variable.Symbol, name.Type, isParameter: false, StorageClass.Auto);
        else if (name.Variable.Temporary is not null)
            slot = GetOrCreateStackSlot(name.Variable.Temporary);
        else
            slot = GetOrCreateAnonymousStackSlot(name.Type, name.Variable.Name);

        Emit(block, LirInstructionKind.Store, null, ImmutableArray.Create(GetOperand(name)), LirAddress.ForStackSlot(slot), op: string.Empty, conversionKind: null,
            callSignature: null, parallelCopies: default, switchCases: default, target: null, trueTarget: null, falseTarget: null, sourceStatement: _currentInstruction?.Statement,
            sourceValue: expression.Original, sourceInstruction: _currentInstruction, valueNumber: null);
        return LirAddress.ForStackSlot(slot);
    }

    private void EnsureTerminator(LirBlock block, ControlFlowBlock source)
    {
        if (HasTerminator(block))
            return;

        if (source.Terminator is GimpleCallStatement call && call.IsNoReturn)
        {
            Emit(block, LirInstructionKind.Unreachable, null, ImmutableArray<LirOperand>.Empty, address: null, op: string.Empty, conversionKind: null, callSignature: null,
                parallelCopies: default, switchCases: default, target: null, trueTarget: null, falseTarget: null, sourceStatement: call, sourceValue: null,
                sourceInstruction: null, valueNumber: null);
            return;
        }

        if (source.Terminator is GimpleCallStatement returning && returning.Unwind.Normal is GimpleLabel normal)
        {
            EmitJump(block, source, normal, returning);
            return;
        }

        if (source.Successors.Length == 0)
        {
            Emit(block, LirInstructionKind.Return, null, ImmutableArray<LirOperand>.Empty, address: null, op: string.Empty, conversionKind: null, callSignature: null,
                parallelCopies: default, switchCases: default, target: null, trueTarget: null, falseTarget: null, sourceStatement: null, sourceValue: null,
                sourceInstruction: null, valueNumber: null);
            return;
        }

        var nonExitSuccessors = source.Successors.Where(static edge => !edge.Target.IsExit).ToArray();
        if (nonExitSuccessors.Length == 0)
        {
            Emit(block, LirInstructionKind.Return, null, ImmutableArray<LirOperand>.Empty, address: null, op: string.Empty, conversionKind: null, callSignature: null,
                parallelCopies: default, switchCases: default, target: null, trueTarget: null, falseTarget: null, sourceStatement: null, sourceValue: null,
                sourceInstruction: null, valueNumber: null);
            return;
        }

        EmitJumpToControlFlowTarget(block, source, nonExitSuccessors[0].Target, statement: null, sourceInstruction: null);
    }

    private void EmitJump(LirBlock block, ControlFlowBlock source, GimpleLabel targetLabel, GimpleStatement statement)
    {
        if (_controlFlowFunction.TryGetBlock(targetLabel, out var target) && target is not null)
        {
            EmitJumpToControlFlowTarget(block, source, target, statement, _currentInstruction);
            return;
        }

        _problems.Add(new LirProblem(LirProblemKind.MissingTarget, source, statement, $"Missing LIR target for label '{targetLabel.Name}'."));
        EmitJumpToBlock(block, _blocksByControlFlowBlock.TryGetValue(source, out var self) ? self : _blocks[0], statement, _currentInstruction);
    }

    private void EmitJumpToControlFlowTarget(
        LirBlock block,
        ControlFlowBlock source,
        ControlFlowBlock target,
        GimpleStatement? statement,
        GimpleStatementAnnotations? sourceInstruction)
    {
        if (_edgeSplitBlocks.TryGetValue((source, target), out var split))
        {
            EmitJumpToBlock(block, split, statement, sourceInstruction);
            return;
        }

        EmitEdgeCopies(block, source, target);
        EmitJumpToBlock(block, GetBaseBlock(target), statement, sourceInstruction);
    }

    // The skipped block's phis go first, the target's phis may read them
    private void EmitThreadedJump(LirBlock block, ControlFlowBlock source, ControlFlowBlock join, ControlFlowBlock target,
        GimpleStatement statement, GimpleStatementAnnotations sourceInstruction)
    {
        EmitPhiCopies(block, _threadedPhis[(source, join)], source);
        if (_gimpleBlocksByControlFlowBlock.TryGetValue(target, out GimpleBlockAnnotations? targetBlock))
        {
            var targetPhis = new List<GimplePhi>(targetBlock.Phis.Length);
            foreach (GimplePhi phi in targetBlock.Phis)
            {
                if (phi.Result.Variable.Kind != GimpleVariableKind.Memory && IsGimpleNameUsed(phi.Result) && !_selectedPhis.Contains(phi))
                    targetPhis.Add(phi);
            }
            EmitPhiCopies(block, targetPhis, join);
        }

        EmitJumpToBlock(block, GetBaseBlock(target), statement, sourceInstruction);
    }

    private void EmitPhiCopies(LirBlock block, IReadOnlyList<GimplePhi> phis, ControlFlowBlock predecessor)
    {
        var copies = new List<LirParallelCopy>(phis.Count);
        foreach (GimplePhi phi in phis)
        {
            LirVirtualRegister destination = GetRegister(phi.Result);
            LirOperand source = GetPhiInputOperand(RequirePhiInput(phi, predecessor));
            if (!source.ReferencesSameRegister(destination))
                copies.Add(new LirParallelCopy(destination, source));
        }

        EmitParallelCopies(block, copies);
    }

    // An immediate reads nothing the other copies write, so it is set after them and never takes a cycle's detour through the frame
    private void EmitParallelCopies(LirBlock block, List<LirParallelCopy> copies)
    {
        var moves = ImmutableArray.CreateBuilder<LirParallelCopy>(copies.Count);
        var immediates = ImmutableArray.CreateBuilder<LirParallelCopy>();
        foreach (var copy in copies)
            (copy.Source.Kind == LirOperandKind.Immediate ? immediates : moves).Add(copy);

        foreach (var group in new[] { moves, immediates })
        {
            if (group.Count != 0)
                Emit(block, LirInstructionKind.ParallelCopy, null, ImmutableArray<LirOperand>.Empty, address: null, op: string.Empty, conversionKind: null,
                    callSignature: null, parallelCopies: group.ToImmutable(), switchCases: default, target: null, trueTarget: null, falseTarget: null,
                    sourceStatement: null, sourceValue: null, sourceInstruction: null, valueNumber: null);
        }
    }

    private void EmitJumpToBlock(
        LirBlock block,
        LirBlock target,
        GimpleStatement? statement,
        GimpleStatementAnnotations? sourceInstruction)
    {
        Emit(block, LirInstructionKind.Jump, null, ImmutableArray<LirOperand>.Empty, address: null, op: string.Empty, conversionKind: null, callSignature: null,
            parallelCopies: default, switchCases: default, target: target, trueTarget: null, falseTarget: null, sourceStatement: statement, sourceValue: null,
            sourceInstruction: sourceInstruction, valueNumber: null);
    }

    private void EmitEdgeCopies(LirBlock block, ControlFlowBlock source, ControlFlowBlock target)
    {
        if (_edgeCopies.TryGetValue((source, target), out var copies))
            EmitParallelCopies(block, copies);
    }

    private LirBlock ResolveTarget(ControlFlowBlock source, GimpleLabel label, GimpleStatement statement)
    {
        if (_controlFlowFunction.TryGetBlock(label, out var target) && target is not null)
            return Redirect(source, target);

        _problems.Add(new LirProblem(LirProblemKind.MissingTarget, source, statement, $"Missing LIR target for label '{label.Name}'."));
        return _blocksByControlFlowBlock.TryGetValue(source, out var self) ? self : _blocks[0];
    }

    private LirBlock Redirect(ControlFlowBlock source, ControlFlowBlock target)
    {
        if (_edgeSplitBlocks.TryGetValue((source, target), out var split))
            return split;

        return GetBaseBlock(target);
    }

    private LirBlock GetBaseBlock(ControlFlowBlock target)
    {
        if (_blocksByControlFlowBlock.TryGetValue(target, out var block))
            return block;

        _problems.Add(new LirProblem(LirProblemKind.MissingTarget, target, target.GimpleBlock, $"Missing LIR block for CFG block '{target}'."));
        return _blocks[0];
    }

    private void SealBlocks()
    {
        foreach (var block in _blocks)
        {
            if (_instructions.TryGetValue(block, out var instructions))
                block.SetInstructions(instructions.ToImmutableArray());
            else
                block.SetInstructions(ImmutableArray<LirInstruction>.Empty);
        }
    }

    /// <summary>
    /// Folds <c>%dst = copy %src</c> into the instruction that defines <c>%src</c> whenever that
    /// definition is the only one, the copy is its only use, and both registers hold the same
    /// representation. Without this the register allocator has to coalesce the pair, and a
    /// missed coalesce becomes a machine move.
    /// </summary>
    private void CoalesceCopies()
    {
        var definitions = new Dictionary<LirVirtualRegister, int>();
        var uses = new Dictionary<LirVirtualRegister, int>();
        foreach (var block in _blocks)
        {
            foreach (var instruction in block.Instructions)
            {
                CountDefinitions(instruction, definitions);
                CountUses(instruction, uses);
            }
        }

        foreach (var block in _blocks)
        {
            List<LirInstruction>? rewritten = null;
            var definitionIndices = new Dictionary<LirVirtualRegister, int>();
            var instructions = block.Instructions;

            for (var i = 0; i < instructions.Length; i++)
            {
                var instruction = instructions[i];
                if (instruction.Kind == LirInstructionKind.Copy &&
                    instruction.Result is LirVirtualRegister destination &&
                    instruction.Operands.Length == 1 &&
                    instruction.Operands[0].Kind == LirOperandKind.Register &&
                    instruction.Operands[0].Register is LirVirtualRegister source &&
                    !ReferenceEquals(source, destination) &&
                    !source.HasFixedRegister &&
                    !destination.HasFixedRegister &&
                    source.RegisterClass == destination.RegisterClass &&
                    SameType(source.Type, destination.Type) &&
                    Count(definitions, source) == 1 &&
                    Count(uses, source) == 1 &&
                    Count(definitions, destination) == 1 &&
                    definitionIndices.TryGetValue(source, out var definitionIndex))
                {
                    rewritten ??= new List<LirInstruction>(instructions);
                    rewritten[definitionIndex] = rewritten[definitionIndex].WithResult(destination);
                    definitionIndices[destination] = definitionIndex;
                    rewritten[i] = null!;
                    continue;
                }

                if (instruction.Result is not null && IsRetargetableDefinition(instruction))
                    definitionIndices[instruction.Result] = i;
            }

            if (rewritten is not null)
                block.SetInstructions(rewritten.Where(static instruction => instruction is not null).ToImmutableArray());
        }
    }

    private static bool IsRetargetableDefinition(LirInstruction instruction)
        => instruction.Kind is not (LirInstructionKind.Parameter or LirInstructionKind.InlineAssembly);

    private static int Count(Dictionary<LirVirtualRegister, int> counts, LirVirtualRegister register)
        => counts.TryGetValue(register, out var count) ? count : 0;

    private static void Add(Dictionary<LirVirtualRegister, int> counts, LirVirtualRegister register)
        => counts[register] = Count(counts, register) + 1;

    private static void CountDefinitions(LirInstruction instruction, Dictionary<LirVirtualRegister, int> definitions)
    {
        if (instruction.Result is not null)
            Add(definitions, instruction.Result);

        foreach (var copy in instruction.ParallelCopies)
            Add(definitions, copy.Destination);
    }

    internal static void CountUses(LirInstruction instruction, Dictionary<LirVirtualRegister, int> uses)
    {
        foreach (var operand in instruction.Operands)
            CountOperandUses(operand, uses);

        if (instruction.Address is not null)
            CountAddressUses(instruction.Address, uses);

        foreach (var copy in instruction.ParallelCopies)
            CountOperandUses(copy.Source, uses);

        foreach (var @case in instruction.SwitchCases)
            CountOperandUses(@case.Value, uses);
    }

    private static void CountOperandUses(LirOperand operand, Dictionary<LirVirtualRegister, int> uses)
    {
        switch (operand.Kind)
        {
            case LirOperandKind.Register:
                if (operand.Register is not null)
                    Add(uses, operand.Register);
                break;

            case LirOperandKind.Address:
                if (operand.Address is not null)
                    CountAddressUses(operand.Address, uses);
                break;

            case LirOperandKind.Segments:
                foreach (var part in operand.Parts)
                    CountOperandUses(part, uses);
                break;
        }
    }

    private static void CountAddressUses(LirAddress address, Dictionary<LirVirtualRegister, int> uses)
    {
        if (address.BaseOperand is not null)
            CountOperandUses(address.BaseOperand, uses);
        if (address.BaseAddress is not null)
            CountAddressUses(address.BaseAddress, uses);
        if (address.Index is not null)
            CountOperandUses(address.Index, uses);
    }

    private void LayoutBlocks()
    {
        _coldBlockStart = _blocks.Count;
        if (_blocks.Count <= 1)
            return;

        var original = _blocks.ToArray();
        var predecessorCounts = new Dictionary<LirBlock, int>(original.Length);
        foreach (var block in original)
            predecessorCounts.Add(block, 0);

        foreach (var block in original)
        {
            foreach (var successor in EnumerateLirSuccessors(block))
            {
                if (predecessorCounts.TryGetValue(successor, out var count))
                    predecessorCounts[successor] = count + 1;
            }
        }

        _loopDepths.Clear();
        foreach (NaturalLoop loop in new NaturalLoopAnalysis(_controlFlowFunction, MaxHoistingLoopAnalysisWork).Loops)
        {
            foreach (ControlFlowBlock member in loop.Blocks)
                _loopDepths[member] = _loopDepths.TryGetValue(member, out int depth) ? depth + 1 : 1;
        }

        var placed = new HashSet<LirBlock>();
        var layout = new List<LirBlock>(original.Length);
        var entry = _blocksByControlFlowBlock.TryGetValue(_controlFlowFunction.Entry, out var entryBlock)
            ? entryBlock
            : original[0];
        var current = entry;

        while (layout.Count != original.Length)
        {
            while (placed.Add(current))
            {
                layout.Add(current);
                var next = SelectLayoutSuccessor(current, placed, predecessorCounts);
                if (next is null)
                    break;
                current = next;
            }

            LirBlock? fallback = RotatedHeaderExit(current, placed);
            if (fallback is not null && IsColdBlock(fallback) && !IsColdBlock(current))
                fallback = null;
            LirBlock? coldFallback = null;
            foreach (var block in original)
            {
                if (fallback is not null)
                    break;
                if (placed.Contains(block))
                    continue;
                if (IsColdBlock(block))
                    coldFallback ??= block;
                else
                    fallback = block;
            }

            fallback ??= coldFallback;
            if (fallback is null)
                break;
            current = fallback;
        }

        RotateLoopHeaders(layout);
        _blocks.Clear();
        _blocks.AddRange(layout);
        _coldBlockStart = _blocks.Count;
        while (_coldBlockStart > 1 && IsColdBlock(_blocks[_coldBlockStart - 1]))
            _coldBlockStart--;
    }

    // A loop laid out test first pays two taken branches an iteration, the conditional one at the top
    // and the unconditional back edge. Moving the test behind the body leaves only the conditional one
    private static void RotateLoopHeaders(List<LirBlock> layout)
    {
        var index = new Dictionary<LirBlock, int>(layout.Count);
        for (var i = 0; i < layout.Count; i++)
            index[layout[i]] = i;

        var predecessors = new Dictionary<LirBlock, List<LirBlock>>(layout.Count);
        foreach (var block in layout)
        {
            foreach (var successor in EnumerateLirSuccessors(block))
            {
                if (!index.ContainsKey(successor))
                    continue;
                if (!predecessors.TryGetValue(successor, out var list))
                {
                    list = new List<LirBlock>();
                    predecessors.Add(successor, list);
                }
                list.Add(block);
            }
        }

        // A rotation reorders only the blocks of its own loop, so one pass settles nested loops too
        for (var latch = 1; latch < layout.Count; latch++)
        {
            var terminator = LayoutTerminator(layout[latch]);
            if (terminator is null || terminator.Kind != LirInstructionKind.Jump || terminator.Target is null)
                continue;
            if (!index.TryGetValue(terminator.Target, out var header) || header == 0 || header >= latch)
                continue;
            if (!CanRotateLoopHeader(layout, index, predecessors, header, latch))
                continue;

            var block = layout[header];
            layout.RemoveAt(header);
            layout.Insert(latch, block);
            for (var i = header; i <= latch; i++)
                index[layout[i]] = i;
        }
    }

    private static bool CanRotateLoopHeader(
        List<LirBlock> layout,
        Dictionary<LirBlock, int> index,
        Dictionary<LirBlock, List<LirBlock>> predecessors,
        int header,
        int latch)
    {
        var terminator = LayoutTerminator(layout[header]);
        if (terminator is null || terminator.Kind != LirInstructionKind.Branch)
            return false;
        if (terminator.TrueTarget is null || terminator.FalseTarget is null)
            return false;

        // The test now runs into the body instead of being jumped to, so it has to be cheap
        if (layout[header].Instructions.Length > MaxRotatedLoopHeaderInstructions)
            return false;

        var body = CollectLoopBlocks(layout, index, predecessors, header, latch);
        if (body is null)
            return false;

        // One edge has to continue into the body and the other has to leave, or nothing is gained
        if (body.Contains(terminator.TrueTarget) == body.Contains(terminator.FalseTarget))
            return false;

        // The test is moving forward to the latch, so nothing it guards may already sit behind it
        foreach (var block in body)
        {
            if (index[block] < header)
                return false;
        }

        return true;
    }

    /// <summary>
    /// Collects the loop the back edge closes: the blocks that reach the latch without passing
    /// through the header. Returns null when the walk escapes to the function entry, which means
    /// the header does not dominate the latch and the edge closes no loop of its own.
    /// </summary>
    private static HashSet<LirBlock>? CollectLoopBlocks(
        List<LirBlock> layout,
        Dictionary<LirBlock, int> index,
        Dictionary<LirBlock, List<LirBlock>> predecessors,
        int header,
        int latch)
    {
        var entry = layout[0];
        var body = new HashSet<LirBlock> { layout[header] };
        var pending = new Stack<LirBlock>();
        if (body.Add(layout[latch]))
            pending.Push(layout[latch]);

        while (pending.Count != 0)
        {
            var block = pending.Pop();
            if (ReferenceEquals(block, entry) || !predecessors.TryGetValue(block, out var list) || list.Count == 0)
                return null;

            foreach (var predecessor in list)
            {
                if (!index.ContainsKey(predecessor))
                    return null;
                if (body.Add(predecessor))
                    pending.Push(predecessor);
            }
        }

        return body;
    }

    private static LirInstruction? LayoutTerminator(LirBlock block)
        => block.Instructions.Length == 0 ? null : block.Instructions[^1];

    // A latch jumping back to its test gets the test moved behind it, where the test falls into the way out of the loop
    private static LirBlock? RotatedHeaderExit(LirBlock latch, HashSet<LirBlock> placed)
    {
        if (LayoutTerminator(latch) is not LirInstruction jump || jump.Kind != LirInstructionKind.Jump || jump.Target is not LirBlock header ||
            !placed.Contains(header) || header.Instructions.Length > MaxRotatedLoopHeaderInstructions ||
            LayoutTerminator(header) is not LirInstruction branch || branch.Kind != LirInstructionKind.Branch ||
            branch.TrueTarget is null || branch.FalseTarget is null || placed.Contains(branch.TrueTarget) == placed.Contains(branch.FalseTarget))
        {
            return null;
        }
        return placed.Contains(branch.TrueTarget) ? branch.FalseTarget : branch.TrueTarget;
    }

    private LirBlock? SelectLayoutSuccessor(
        LirBlock block,
        HashSet<LirBlock> placed,
        Dictionary<LirBlock, int> predecessorCounts)
    {
        if (block.Instructions.Length == 0)
            return null;

        var terminator = block.Instructions[^1];
        switch (terminator.Kind)
        {
            case LirInstructionKind.Jump:
                return CanFollowLayoutEdge(block, terminator.Target, placed, predecessorCounts)
                    ? terminator.Target
                    : null;

            case LirInstructionKind.Branch:
                return BetterLayoutSuccessor(block, terminator.TrueTarget, terminator.FalseTarget, placed, predecessorCounts);

            case LirInstructionKind.Switch:
                if (CanFollowLayoutEdge(block, terminator.Target, placed, predecessorCounts))
                    return terminator.Target;
                foreach (var @case in terminator.SwitchCases)
                {
                    if (CanFollowLayoutEdge(block, @case.Target, placed, predecessorCounts))
                        return @case.Target;
                }
                return null;

            case LirInstructionKind.InlineAssembly when terminator.SourceStatement is GimpleAsmStatement assembly && assembly.IsGoto:
                return CanFollowLayoutEdge(block, terminator.Target, placed, predecessorCounts)
                    ? terminator.Target
                    : null;

            default:
                return null;
        }
    }

    private LirBlock? BetterLayoutSuccessor(
        LirBlock source,
        LirBlock? first,
        LirBlock? second,
        HashSet<LirBlock> placed,
        Dictionary<LirBlock, int> predecessorCounts)
    {
        var firstScore = LayoutScore(source, first, placed, predecessorCounts);
        var secondScore = LayoutScore(source, second, placed, predecessorCounts);
        if (firstScore == int.MinValue && secondScore == int.MinValue)
            return null;
        return firstScore >= secondScore ? first : second;
    }

    private int LayoutScore(
        LirBlock source,
        LirBlock? target,
        HashSet<LirBlock> placed,
        Dictionary<LirBlock, int> predecessorCounts)
    {
        if (target is null || placed.Contains(target) || IsColdBlock(target) && !IsColdBlock(source))
            return int.MinValue;

        var score = target.IsEdgeSplit ? 300 : 0;
        if (predecessorCounts.TryGetValue(target, out var predecessors) && predecessors <= 1)
            score += 80;

        var sourceBlock = source.SourceBlock;
        var targetBlock = target.SourceBlock;
        if (sourceBlock is not null && targetBlock is not null)
        {
            var delta = targetBlock.Ordinal - sourceBlock.Ordinal;
            // A block of the same source that is no edge split continues lowering one statement, as a switch does
            if (delta == 1 || delta == 0 && !target.IsEdgeSplit)
                score += 500;
            else if (delta > 1)
                score += Math.Max(0, 120 - delta);
            else if (delta < 0)
                score -= 40;
        }

        // Leaving a loop is the unlikely way out of a branch, so the edge that stays in it falls through
        if (LoopDepth(target) < LoopDepth(source))
            score -= 1000;
        return score;
    }

    private bool IsColdBlock(LirBlock block)
    {
        if (_coldBlocks.TryGetValue(block, out bool cold))
            return cold;

        var chain = new List<LirBlock>();
        for (LirBlock current = block; ;)
        {
            if (_coldBlocks.TryGetValue(current, out cold))
                break;
            _coldBlocks[current] = false;
            chain.Add(current);
            if (_hasLandingPads && (current.IsLandingPad || current.SourceBlock is ControlFlowBlock source && FollowsLandingPad(source)))
            {
                cold = true;
                break;
            }
            LirInstruction? terminator = current.Instructions.Length == 0 ? null : current.Instructions[^1];
            if (terminator is not null && terminator.Kind == LirInstructionKind.Jump && terminator.Target is LirBlock target)
            {
                current = target;
                continue;
            }
            cold = terminator is not null && terminator.Kind == LirInstructionKind.Unreachable;
            break;
        }

        foreach (LirBlock member in chain)
            _coldBlocks[member] = cold;
        return cold;
    }

    private bool FollowsLandingPad(ControlFlowBlock block)
    {
        bool follows = false;
        var chain = new List<ControlFlowBlock>();
        for (ControlFlowBlock? current = block; current is not null && !_followsLandingPad.TryGetValue(current, out follows); current = current.ImmediateDominator)
        {
            chain.Add(current);
            follows = IsLandingPad(current);
            if (follows)
                break;
        }

        foreach (ControlFlowBlock member in chain)
            _followsLandingPad[member] = follows;
        return follows;
    }

    private int LoopDepth(LirBlock block)
    {
        if (block.SourceBlock is ControlFlowBlock source)
            return _loopDepths.TryGetValue(source, out int depth) ? depth : 0;
        if (block.IsEdgeSplit && block.Instructions.Length != 0 && block.Instructions[^1].Target is LirBlock destination &&
            destination.SourceBlock is ControlFlowBlock target)
        {
            return _loopDepths.TryGetValue(target, out int depth) ? depth : 0;
        }
        return 0;
    }

    private bool CanFollowLayoutEdge(
        LirBlock source,
        LirBlock? target,
        HashSet<LirBlock> placed,
        Dictionary<LirBlock, int> predecessorCounts)
    {
        if (target is null || placed.Contains(target) || IsColdBlock(target) && !IsColdBlock(source))
            return false;
        if (!predecessorCounts.TryGetValue(target, out var predecessors) || predecessors <= 1)
            return true;

        var sourceBlock = source.SourceBlock;
        var targetBlock = target.SourceBlock;
        if (sourceBlock is null || targetBlock is null || targetBlock.Ordinal <= sourceBlock.Ordinal + 1)
            return true;

        var nextOrdinal = sourceBlock.Ordinal + 1;
        if (nextOrdinal < _controlFlowFunction.RealBlocks.Length &&
            _blocksByControlFlowBlock.TryGetValue(_controlFlowFunction.RealBlocks[nextOrdinal], out var lexicalNext) &&
            !placed.Contains(lexicalNext))
            return false;

        return true;
    }

    private static IEnumerable<LirBlock> EnumerateLirSuccessors(LirBlock block)
    {
        if (block.Instructions.Length == 0)
            yield break;
        if (block.UnwindTarget is not null)
            yield return block.UnwindTarget;

        var terminator = block.Instructions[^1];
        switch (terminator.Kind)
        {
            case LirInstructionKind.Jump:
                if (terminator.Target is not null)
                    yield return terminator.Target;
                break;

            case LirInstructionKind.Branch:
                if (terminator.TrueTarget is not null)
                    yield return terminator.TrueTarget;
                if (terminator.FalseTarget is not null && !ReferenceEquals(terminator.FalseTarget, terminator.TrueTarget))
                    yield return terminator.FalseTarget;
                break;

            case LirInstructionKind.Switch:
                foreach (var @case in terminator.SwitchCases)
                    yield return @case.Target;
                if (terminator.Target is not null)
                    yield return terminator.Target;
                break;

            case LirInstructionKind.IndirectJump:
                foreach (LirOperand operand in terminator.Operands)
                {
                    if (operand.Kind == LirOperandKind.Label && operand.Label is not null)
                        yield return operand.Label;
                }
                break;

            case LirInstructionKind.InlineAssembly when terminator.SourceStatement is GimpleAsmStatement assembly && assembly.IsGoto:
                foreach (var operand in terminator.Operands)
                {
                    if (operand.Kind == LirOperandKind.Label && operand.Label is not null)
                        yield return operand.Label;
                }
                if (terminator.Target is not null)
                    yield return terminator.Target;
                break;
        }
    }

    private void Emit(
        LirBlock block,
        LirInstructionKind kind,
        LirVirtualRegister? result,
        ImmutableArray<LirOperand> operands,
        LirAddress? address,
        string? op,
        GimpleConversionKind? conversionKind,
        FunctionType? callSignature,
        ImmutableArray<LirParallelCopy> parallelCopies,
        ImmutableArray<LirSwitchCase> switchCases,
        LirBlock? target,
        LirBlock? trueTarget,
        LirBlock? falseTarget,
        GimpleStatement? sourceStatement,
        GimpleValue? sourceValue,
        GimpleStatementAnnotations? sourceInstruction,
        ValueNumber? valueNumber,
        GimpleTreeCode treeCode = GimpleTreeCode.None,
        VectorOperation vectorOperation = default,
        VectorType? vectorType = null,
        LirAtomic atomic = default)
    {
        if ((kind is LirInstructionKind.Binary or LirInstructionKind.MultiplyAdd or LirInstructionKind.Branch or LirInstructionKind.Store or LirInstructionKind.Select ||
             kind == LirInstructionKind.Call && operands.Length != 0 && TargetRegisterInfo.IsInlineVectorIntrinsic(_target, operands[0].Symbol)) && _hoistingLoops.Count != 0)
            operands = HoistLoopConstants(kind, op, operands);

        var pending = new PendingInstruction(kind, result, operands, address, op, conversionKind, callSignature, parallelCopies, switchCases,
            target, trueTarget, falseTarget, sourceStatement, sourceValue, sourceInstruction, valueNumber, treeCode, vectorOperation, vectorType, atomic);
        if (TryEmitWordPairs(block, pending))
            return;
        EmitInstruction(block, pending);
    }

    private void EmitInstruction(LirBlock block, PendingInstruction pending)
    {
        var instruction = new LirInstruction(
            _nextInstructionOrdinal++,
            pending.Kind,
            pending.Result,
            pending.Operands,
            pending.Address,
            pending.Op,
            pending.ConversionKind,
            pending.CallSignature,
            pending.ParallelCopies,
            pending.SwitchCases,
            pending.Target,
            pending.TrueTarget,
            pending.FalseTarget,
            pending.SourceStatement,
            pending.SourceValue,
            pending.SourceInstruction,
            pending.ValueNumber,
            pending.TreeCode,
            pending.VectorOperation,
            pending.VectorType,
            pending.Atomic);

        if (!_instructions.TryGetValue(block, out var list))
        {
            list = new List<LirInstruction>();
            _instructions.Add(block, list);
        }

        list.Add(instruction);
    }

    private readonly record struct PendingInstruction(
        LirInstructionKind Kind,
        LirVirtualRegister? Result,
        ImmutableArray<LirOperand> Operands,
        LirAddress? Address,
        string? Op,
        GimpleConversionKind? ConversionKind,
        FunctionType? CallSignature,
        ImmutableArray<LirParallelCopy> ParallelCopies,
        ImmutableArray<LirSwitchCase> SwitchCases,
        LirBlock? Target,
        LirBlock? TrueTarget,
        LirBlock? FalseTarget,
        GimpleStatement? SourceStatement,
        GimpleValue? SourceValue,
        GimpleStatementAnnotations? SourceInstruction,
        ValueNumber? ValueNumber,
        GimpleTreeCode TreeCode,
        VectorOperation VectorOperation,
        VectorType? VectorType,
        LirAtomic Atomic);

    private QualifiedType LowWord => UnsignedOfSize(_wordBytes);

    private QualifiedType SignedWord => TypeCatalog.Instance.Builtin(_wordBytes == 8 ? BuiltinTypeKind.LongLong : BuiltinTypeKind.Int);

    private QualifiedType HighWord(QualifiedType type)
        => TypeCatalog.Instance.Builtin((_target.SizeOf(type) == 16, GimpleTypes.IsSigned(type, _target)) switch
        {
            (true, true) => BuiltinTypeKind.LongLong,
            (true, false) => BuiltinTypeKind.UnsignedLongLong,
            (false, true) => BuiltinTypeKind.Int,
            _ => BuiltinTypeKind.UnsignedInt,
        });

    private bool IsWordPair(QualifiedType type)
        => GimpleTypes.IsIntegerLike(type) && (_target.SizeOf(type) == 16 || _splitsWideIntegers && _target.SizeOf(type) == 8);

    private bool IsWordPairRegister(LirOperand operand)
        => operand.Kind == LirOperandKind.Register && operand.Register is not null && IsWordPair(operand.Register.Type);

    private bool IsWordPairValue(LirOperand operand)
        => operand.Kind is LirOperandKind.Register or LirOperandKind.Immediate or LirOperandKind.Undefined &&
           operand.Immediate is not string && IsWordPair(operand.Type) && (operand.Kind != LirOperandKind.Register || operand.Register is not null);

    private bool TouchesWordPair(LirOperand operand)
        => operand.Kind switch
        {
            LirOperandKind.Register or LirOperandKind.Immediate or LirOperandKind.Undefined => IsWordPairValue(operand),
            LirOperandKind.Segments => operand.Parts.Any(TouchesWordPair),
            LirOperandKind.Address => operand.Address is not null && AddressTouchesWordPair(operand.Address),
            _ => false,
        };

    private bool AddressTouchesWordPair(LirAddress address)
        => address.BaseOperand is not null && IsWordPairRegister(address.BaseOperand) ||
           address.Index is not null && IsWordPairRegister(address.Index) ||
           address.BaseAddress is not null && AddressTouchesWordPair(address.BaseAddress);

    private bool InvolvesWordPair(PendingInstruction pending)
    {
        if (pending.Result is not null && IsWordPair(pending.Result.Type))
            return true;
        if (pending.Address is not null && AddressTouchesWordPair(pending.Address))
            return true;
        if (!pending.Operands.IsDefault && pending.Operands.Any(TouchesWordPair))
            return true;
        return !pending.ParallelCopies.IsDefault &&
               pending.ParallelCopies.Any(copy => IsWordPair(copy.Destination.Type) || TouchesWordPair(copy.Source));
    }

    private (LirVirtualRegister Low, LirVirtualRegister High) WordPairOf(LirVirtualRegister register)
    {
        if (!_wordPairs.TryGetValue(register, out var pair))
        {
            pair = (NewVirtualRegister(UnsignedOfSize(_target.SizeOf(register.Type) / 2), sourceName: null, valueNumber: null), NewVirtualRegister(HighWord(register.Type), sourceName: null, valueNumber: null));
            _wordPairs.Add(register, pair);
        }

        return pair;
    }

    private (LirOperand Low, LirOperand High) SplitWords(LirOperand operand)
    {
        QualifiedType high = HighWord(operand.Type);
        switch (operand.Kind)
        {
            case LirOperandKind.Register:
                var (lowRegister, highRegister) = WordPairOf(operand.Register!);
                return (LirOperand.ForRegister(lowRegister), LirOperand.ForRegister(highRegister));
            case LirOperandKind.Immediate:
                UInt128 bits = IntegerConstantEvaluator.Bits128(operand.Immediate);
                int bytes = _target.SizeOf(operand.Type) / 2;
                ulong highBits = (ulong)(bits >> (bytes * 8));
                return (LirOperand.ImmediateValue(bytes == 8 ? (object)(ulong)bits : (uint)bits, UnsignedOfSize(bytes)),
                    LirOperand.ImmediateValue(bytes == 8 ? unchecked((long)highBits) : GimpleTypes.IsSigned(operand.Type, _target) ? (long)(int)(uint)highBits : (long)(uint)highBits, high));
            default:
                return (LirOperand.Undefined(operand.UndefinedName, LowWord), LirOperand.Undefined(operand.UndefinedName, high));
        }
    }

    private LirStackSlot WordPairSlot(LirVirtualRegister register)
    {
        if (!_wordPairSlots.TryGetValue(register, out var slot))
        {
            slot = GetOrCreateAnonymousStackSlot(register.Type, "wide" + register.Name);
            _wordPairSlots.Add(register, slot);
        }

        return slot;
    }

    private void EmitWordStep(LirBlock block, PendingInstruction pending, LirInstructionKind kind, LirVirtualRegister? result, ImmutableArray<LirOperand> operands,
        LirAddress? address, string op, GimpleConversionKind? conversionKind, GimpleTreeCode treeCode)
        => Emit(block, kind, result, operands, address, op, conversionKind, callSignature: null, parallelCopies: default, switchCases: default,
            target: null, trueTarget: null, falseTarget: null, pending.SourceStatement, pending.SourceValue, pending.SourceInstruction, valueNumber: null, treeCode);

    private LirOperand WordBinary(LirBlock block, PendingInstruction pending, GimpleTreeCode code, QualifiedType type, LirOperand left, LirOperand right,
        LirVirtualRegister? into = null)
    {
        if (left.Kind == LirOperandKind.Immediate && right.Kind != LirOperandKind.Immediate)
        {
            GimpleTreeCode mirrored = code switch
            {
                GimpleTreeCode.LtExpr => GimpleTreeCode.GtExpr,
                GimpleTreeCode.GtExpr => GimpleTreeCode.LtExpr,
                GimpleTreeCode.LeExpr => GimpleTreeCode.GeExpr,
                GimpleTreeCode.GeExpr => GimpleTreeCode.LeExpr,
                _ => GimpleOperators.IsCommutative(code) ? code : GimpleTreeCode.None,
            };
            if (mirrored == GimpleTreeCode.None)
                left = InRegister(block, left, left.Type);
            else
                (code, left, right) = (mirrored, right, left);
        }

        if (GimpleOperators.IsComparison(code) && IsWordPair(type))
        {
            LirOperand truth = WordBinary(block, pending, code, new QualifiedType(TypeCatalog.Instance.Int), left, right);
            return WordConvert(block, pending, type, truth, into);
        }
        LirVirtualRegister result = into ?? NewVirtualRegister(type, sourceName: null, valueNumber: null);
        EmitWordStep(block, pending, LirInstructionKind.Binary, result, ImmutableArray.Create(left, right), address: null, GimpleOperators.Spelling(code),
            conversionKind: null, code);
        return LirOperand.ForRegister(result);
    }

    private LirOperand WordShift(LirBlock block, PendingInstruction pending, GimpleTreeCode code, QualifiedType type, LirOperand value, int count,
        LirVirtualRegister? into = null)
        => WordBinary(block, pending, code, type, value, LirOperand.ImmediateValue(count, SignedWord), into);

    private LirOperand WordUnary(LirBlock block, PendingInstruction pending, GimpleTreeCode code, QualifiedType type, LirOperand operand,
        LirVirtualRegister? into = null)
    {
        LirVirtualRegister result = into ?? NewVirtualRegister(type, sourceName: null, valueNumber: null);
        EmitWordStep(block, pending, LirInstructionKind.Unary, result, ImmutableArray.Create(operand), address: null, GimpleOperators.Spelling(code),
            conversionKind: null, code);
        return LirOperand.ForRegister(result);
    }

    // A conversion between words of one size keeps the bits and becomes a copy
    private LirOperand WordConvert(LirBlock block, PendingInstruction pending, QualifiedType type, LirOperand operand, LirVirtualRegister? into = null)
    {
        if (operand.Kind == LirOperandKind.Immediate && _target.SizeOf(operand.Type) >= _target.SizeOf(type) && TryGetImmediateBits(operand.Immediate, operand.Type, out ulong bits))
            operand = LirOperand.ImmediateValue(LirStrengthReduction.NormalizeConstant(unchecked((long)bits), _target.SizeOf(type) * 8, GimpleTypes.IsSigned(type, _target)), type);
        else if (operand.Kind == LirOperandKind.Undefined)
            operand = LirOperand.Undefined(operand.UndefinedName, type);
        if (SameType(operand.Type, type) && into is null)
            return operand;

        LirVirtualRegister result = into ?? NewVirtualRegister(type, sourceName: null, valueNumber: null);
        if (SameType(operand.Type, type) || operand.Kind != LirOperandKind.Register && _target.SizeOf(operand.Type) == _target.SizeOf(type))
        {
            EmitWordStep(block, pending, LirInstructionKind.Copy, result, ImmutableArray.Create(operand), address: null, string.Empty, conversionKind: null,
                GimpleTreeCode.None);
            return LirOperand.ForRegister(result);
        }

        EmitWordStep(block, pending, LirInstructionKind.Convert, result, ImmutableArray.Create(operand), address: null,
            GimpleOperators.Name(GimpleTreeCode.NopExpr), ConversionKindOf(GimpleTreeCode.NopExpr), GimpleTreeCode.NopExpr);
        return LirOperand.ForRegister(result);
    }

    private void WordLoad(LirBlock block, PendingInstruction pending, LirVirtualRegister into, LirAddress address, int offset)
        => EmitWordStep(block, pending, LirInstructionKind.Load, into, ImmutableArray<LirOperand>.Empty,
            LirAddress.ForField(address, null, into.Type, offset), string.Empty, conversionKind: null, GimpleTreeCode.None);

    private void WordStore(LirBlock block, PendingInstruction pending, LirOperand value, LirAddress address, int offset)
        => EmitWordStep(block, pending, LirInstructionKind.Store, null, ImmutableArray.Create(value),
            LirAddress.ForField(address, null, value.Type, offset), string.Empty, conversionKind: null, GimpleTreeCode.None);

    private bool TryEmitWordPairs(LirBlock block, PendingInstruction pending)
    {
        if (!InvolvesWordPair(pending))
            return false;
        int saved = _wordBytes;
        _wordBytes = pending.Result is not null && _target.SizeOf(pending.Result.Type) == 16 ||
            !pending.Operands.IsDefault && pending.Operands.Any(operand => GimpleTypes.IsIntegerLike(operand.Type) && _target.SizeOf(operand.Type) == 16) ||
            !pending.ParallelCopies.IsDefault && pending.ParallelCopies.Any(copy => _target.SizeOf(copy.Destination.Type) == 16) ? 8 : 4;
        try
        {
            EmitWordPairs(block, pending);
        }
        finally
        {
            _wordBytes = saved;
        }
        return true;
    }

    private void EmitWordPairs(LirBlock block, PendingInstruction pending)
    {
        // An address takes only as many low words as the target's pointer holds
        if (pending.Address is not null && AddressTouchesWordPair(pending.Address))
            pending = pending with { Address = LowWordAddress(pending.Address) };
        if (!pending.Operands.IsDefault && pending.Operands.Any(static operand => operand.Kind == LirOperandKind.Address))
        {
            pending = pending with
            {
                Operands = pending.Operands.Select(operand => operand.Kind == LirOperandKind.Address && operand.Address is not null
                    ? LirOperand.ForAddress(LowWordAddress(operand.Address))
                    : operand).ToImmutableArray(),
            };
        }
        if (!InvolvesWordPair(pending))
        {
            EmitInstruction(block, pending);
            return;
        }
        if (!TryEmitWordInstructions(block, pending))
            EmitThroughWideHomes(block, pending);
        return;
    }

    private bool TryEmitWordInstructions(LirBlock block, PendingInstruction pending)
    {
        LirVirtualRegister? result = pending.Result;
        ImmutableArray<LirOperand> operands = pending.Operands.IsDefault ? ImmutableArray<LirOperand>.Empty : pending.Operands;
        if (pending.Address is not null && AddressTouchesWordPair(pending.Address))
            return false;

        switch (pending.Kind)
        {
            case LirInstructionKind.Copy or LirInstructionKind.Constant when result is not null && IsWordPair(result.Type) && operands.Length == 1 &&
                IsWordPairValue(operands[0]):
            {
                var (low, high) = WordPairOf(result);
                var (sourceLow, sourceHigh) = SplitWords(operands[0]);
                WordConvert(block, pending, low.Type, sourceLow, low);
                WordConvert(block, pending, high.Type, sourceHigh, high);
                return true;
            }

            case LirInstructionKind.Zero when result is not null && IsWordPair(result.Type):
            {
                var (low, high) = WordPairOf(result);
                EmitWordStep(block, pending, LirInstructionKind.Zero, low, ImmutableArray<LirOperand>.Empty, address: null, string.Empty, conversionKind: null, GimpleTreeCode.None);
                EmitWordStep(block, pending, LirInstructionKind.Zero, high, ImmutableArray<LirOperand>.Empty, address: null, string.Empty, conversionKind: null, GimpleTreeCode.None);
                return true;
            }

            case LirInstructionKind.Parameter when result is not null && IsWordPair(result.Type) && operands.Length == 0:
            {
                FunctionType? functionType = _function.Symbol?.FunctionType;
                AbiValue abi = CAbi.ClassifyValue(_target, result.Type, isReturn: false, isVariadicUnnamedArgument: false, functionType?.IsVariadic == true);
                if (abi.PassingKind != AbiPassingKind.MultiRegister || abi.Segments.Length != 2 || functionType is null)
                    return false;
                var cursor = new AbiCursor();
                if (CAbi.RequiresHiddenReturnBuffer(_target, functionType.ReturnType))
                    _ = CAbi.AssignHiddenReturnBufferLocation(_target, ref cursor, _target.PointerSize);
                foreach (ParameterSymbol parameter in functionType.Parameters)
                {
                    AbiValue classified = CAbi.ClassifyValue(_target, parameter.Type, isReturn: false, isVariadicUnnamedArgument: false, functionType.IsVariadic);
                    AbiPlacement placement = CAbi.PlaceArgument(classified, ref cursor, _target.PointerSize);
                    if (parameter.Name == pending.Op)
                    {
                        if (!placement.KeepsClassification(abi))
                            return false;
                        break;
                    }
                }
                var (low, high) = WordPairOf(result);
                EmitWordStep(block, pending, LirInstructionKind.Parameter, low, ImmutableArray.Create(LirOperand.ImmediateValue(0, SignedWord)), address: null,
                    pending.Op ?? string.Empty, conversionKind: null, GimpleTreeCode.None);
                EmitWordStep(block, pending, LirInstructionKind.Parameter, high, ImmutableArray.Create(LirOperand.ImmediateValue(1, SignedWord)), address: null,
                    pending.Op ?? string.Empty, conversionKind: null, GimpleTreeCode.None);
                return true;
            }

            case LirInstructionKind.Unary when result is not null && operands.Length == 1 && IsWordPairValue(operands[0]):
                return TryEmitWordUnary(block, pending, result, operands[0]);

            case LirInstructionKind.Binary when result is not null && operands.Length == 2:
                return TryEmitWordBinary(block, pending, result, operands[0], operands[1]);

            case LirInstructionKind.Convert or LirInstructionKind.Cast when result is not null && operands.Length == 1:
                return TryEmitWordConversion(block, pending, result, operands[0]);

            case LirInstructionKind.Load when result is not null && IsWordPair(result.Type) && operands.Length == 0 && pending.Address is not null:
            {
                var (low, high) = WordPairOf(result);
                WordLoad(block, pending, low, pending.Address, 0);
                WordLoad(block, pending, high, pending.Address, _wordBytes);
                return true;
            }

            case LirInstructionKind.Store when operands.Length == 1 && IsWordPairValue(operands[0]) && pending.Address is not null:
            {
                var (low, high) = SplitWords(operands[0]);
                WordStore(block, pending, low, pending.Address, 0);
                WordStore(block, pending, high, pending.Address, _wordBytes);
                return true;
            }

            case LirInstructionKind.Call when operands.Length != 0:
                return TryEmitWordCall(block, pending, operands);

            case LirInstructionKind.Return when operands.Length == 1 && string.IsNullOrEmpty(pending.Op) && IsWordPairValue(operands[0]):
            {
                FunctionType? functionType = _function.Symbol?.FunctionType;
                AbiValue abi = CAbi.ClassifyValue(_target, functionType?.ReturnType ?? operands[0].Type, isReturn: true, isVariadicUnnamedArgument: false,
                    functionType?.IsVariadic == true);
                if (abi.PassingKind != AbiPassingKind.MultiRegister || abi.Segments.Length != 2)
                    return false;
                Emit(block, LirInstructionKind.Return, null, ImmutableArray.Create(WordSegments(block, operands[0])), address: null, op: string.Empty,
                    conversionKind: null, callSignature: null, parallelCopies: default, switchCases: default, target: null, trueTarget: null, falseTarget: null,
                    pending.SourceStatement, pending.SourceValue, pending.SourceInstruction, valueNumber: null);
                return true;
            }

            case LirInstructionKind.ParallelCopy when !pending.ParallelCopies.IsDefault &&
                pending.ParallelCopies.All(copy => !IsWordPair(copy.Destination.Type) || IsWordPairValue(copy.Source)):
            {
                ImmutableArray<LirParallelCopy>.Builder copies = ImmutableArray.CreateBuilder<LirParallelCopy>(pending.ParallelCopies.Length * 2);
                foreach (LirParallelCopy copy in pending.ParallelCopies)
                {
                    if (!IsWordPair(copy.Destination.Type))
                    {
                        copies.Add(copy);
                        continue;
                    }

                    var (low, high) = WordPairOf(copy.Destination);
                    var (sourceLow, sourceHigh) = SplitWords(copy.Source);
                    copies.Add(new LirParallelCopy(low, sourceLow));
                    copies.Add(new LirParallelCopy(high, SameType(sourceHigh.Type, high.Type) ? sourceHigh : WordConvert(block, pending, high.Type, sourceHigh)));
                }
                PendingInstruction split = pending with { ParallelCopies = copies.ToImmutable() };
                if (!TryEmitWordPairs(block, split))
                    EmitInstruction(block, split);
                return true;
            }

            case LirInstructionKind.Select when operands.Length == 4:
                return TryEmitWordSelect(block, pending, result, operands);

            case LirInstructionKind.Branch when operands.Length is 1 or 2:
                return TryEmitWordBranch(block, pending, operands);

            case LirInstructionKind.Switch when operands.Length == 1 && IsWordPairValue(operands[0]) && !pending.SwitchCases.IsDefault &&
                pending.Target is not null && pending.SwitchCases.All(switchCase => switchCase.Value.Kind == LirOperandKind.Immediate):
                EmitWordSwitch(block, pending, operands[0]);
                return true;

            default:
                return false;
        }
    }

    private LirOperand WordSegments(LirBlock block, LirOperand value)
    {
        var (low, high) = SplitWords(value);
        return LirOperand.ForSegments(value.Type, ImmutableArray.Create(InRegister(block, low, low.Type), InRegister(block, high, high.Type)));
    }

    private bool TryEmitWordUnary(LirBlock block, PendingInstruction pending, LirVirtualRegister result, LirOperand operand)
    {
        var (low, high) = SplitWords(operand);
        if (pending.Op == "!" && !IsWordPair(result.Type))
        {
            LirOperand either = WordBinary(block, pending, GimpleTreeCode.BitIorExpr, LowWord, low, WordConvert(block, pending, LowWord, high));
            WordBinary(block, pending, GimpleTreeCode.EqExpr, result.Type, either, LirOperand.ImmediateValue(0L, LowWord), result);
            return true;
        }
        if (!IsWordPair(result.Type))
            return false;

        (LirVirtualRegister resultLow, LirVirtualRegister resultHigh) = WordPairOf(result);
        switch (pending.Op)
        {
            case "~":
                WordUnary(block, pending, GimpleTreeCode.BitNotExpr, LowWord, low, resultLow);
                WordConvert(block, pending, resultHigh.Type, WordUnary(block, pending, GimpleTreeCode.BitNotExpr, high.Type, high), resultHigh);
                return true;
            case "-":
            {
                // The high word borrows exactly when the low word is not zero
                LirOperand borrow = WordBinary(block, pending, GimpleTreeCode.NeExpr, resultHigh.Type, low, LirOperand.ImmediateValue(0L, LowWord));
                LirOperand negatedHigh = WordUnary(block, pending, GimpleTreeCode.NegateExpr, resultHigh.Type, WordConvert(block, pending, resultHigh.Type, high));
                WordBinary(block, pending, GimpleTreeCode.MinusExpr, resultHigh.Type, negatedHigh, borrow, resultHigh);
                WordUnary(block, pending, GimpleTreeCode.NegateExpr, LowWord, low, resultLow);
                return true;
            }
            case "+":
                WordConvert(block, pending, LowWord, low, resultLow);
                WordConvert(block, pending, resultHigh.Type, high, resultHigh);
                return true;
            default:
                return false;
        }
    }

    private bool TryEmitWordBinary(LirBlock block, PendingInstruction pending, LirVirtualRegister result, LirOperand left, LirOperand right)
    {
        string? op = pending.Op;
        if (op is "==" or "!=" or "<" or "<=" or ">" or ">=")
        {
            if (IsWordPair(result.Type) || !IsWordPairValue(left) || !IsWordPairValue(right))
                return false;
            EmitWordComparison(block, pending, ComparisonCode(op), left, right, result);
            return true;
        }
        if (!IsWordPair(result.Type) || !IsWordPairValue(left))
            return false;

        if (op is "<<" or ">>")
        {
            if (right.Kind != LirOperandKind.Immediate && WideInteger.HasNativeWords(_target))
            {
                EmitWordVariableShift(block, pending, op == "<<", left, right, result);
                return true;
            }
            if (right.Kind != LirOperandKind.Immediate || right.Immediate is string)
                return false;
            int count = (int)(IntegerConstantEvaluator.Bits128(right.Immediate) & (UInt128)(_wordBytes * 16 - 1));
            EmitWordShift(block, pending, op == "<<", left, count, result);
            return true;
        }
        if (op == "*" && _wordBytes == 8 && IsWordPairValue(right))
        {
            EmitWordMultiply(block, pending, left, right, result);
            return true;
        }
        if (op is "/" or "%" && WideInteger.HasNativeWords(_target) && LirStrengthReduction.TryGetWideDivisor(right, out LirStrengthReduction.WideDivisor divisor))
        {
            EmitWordDivide(block, pending, op == "%", left, divisor, result);
            return true;
        }
        if (op is not ("+" or "-" or "&" or "|" or "^") || !IsWordPairValue(right))
            return false;

        var (leftLow, leftHigh) = SplitWords(left);
        var (rightLow, rightHigh) = SplitWords(right);
        (LirVirtualRegister resultLow, LirVirtualRegister resultHigh) = WordPairOf(result);
        QualifiedType highType = resultHigh.Type;
        leftHigh = WordConvert(block, pending, highType, leftHigh);
        rightHigh = WordConvert(block, pending, highType, rightHigh);
        switch (op)
        {
            case "+":
            {
                // The low sum wraps below an addend exactly when it carries
                LirOperand sum = WordBinary(block, pending, GimpleTreeCode.PlusExpr, LowWord, leftLow, rightLow);
                LirOperand carry = WordBinary(block, pending, GimpleTreeCode.LtExpr, highType, sum, rightLow);
                LirOperand high = WordBinary(block, pending, GimpleTreeCode.PlusExpr, highType, leftHigh, rightHigh);
                WordBinary(block, pending, GimpleTreeCode.PlusExpr, highType, high, carry, resultHigh);
                WordConvert(block, pending, LowWord, sum, resultLow);
                return true;
            }
            case "-":
            {
                LirOperand borrow = WordBinary(block, pending, GimpleTreeCode.LtExpr, highType, leftLow, rightLow);
                LirOperand difference = WordBinary(block, pending, GimpleTreeCode.MinusExpr, LowWord, leftLow, rightLow);
                LirOperand high = WordBinary(block, pending, GimpleTreeCode.MinusExpr, highType, leftHigh, rightHigh);
                WordBinary(block, pending, GimpleTreeCode.MinusExpr, highType, high, borrow, resultHigh);
                WordConvert(block, pending, LowWord, difference, resultLow);
                return true;
            }
            default:
            {
                GimpleTreeCode code = op == "&" ? GimpleTreeCode.BitAndExpr : op == "|" ? GimpleTreeCode.BitIorExpr : GimpleTreeCode.BitXorExpr;
                LirOperand low = WordBitwise(block, pending, code, LowWord, leftLow, rightLow);
                WordConvert(block, pending, highType, WordBitwise(block, pending, code, highType, leftHigh, rightHigh), resultHigh);
                WordConvert(block, pending, LowWord, low, resultLow);
                return true;
            }
        }
    }

    // A mask narrower than the pair leaves one of its words all zeros or all ones
    private LirOperand WordBitwise(LirBlock block, PendingInstruction pending, GimpleTreeCode code, QualifiedType type, LirOperand left, LirOperand right)
    {
        if (left.Kind == LirOperandKind.Immediate)
            (left, right) = (right, left);
        if (right.Kind == LirOperandKind.Immediate && TryGetImmediateBits(right.Immediate, right.Type, out ulong bits))
        {
            ulong ones = ulong.MaxValue >> (64 - _wordBytes * 8);
            bits &= ones;
            if (bits == (code == GimpleTreeCode.BitAndExpr ? ones : 0))
                return left;
            if (bits == (code == GimpleTreeCode.BitAndExpr ? 0 : ones) && code != GimpleTreeCode.BitXorExpr)
                return right;
        }
        return WordBinary(block, pending, code, type, left, right);
    }

    private static GimpleTreeCode ComparisonCode(string op)
        => op switch
        {
            "==" => GimpleTreeCode.EqExpr,
            "!=" => GimpleTreeCode.NeExpr,
            "<" => GimpleTreeCode.LtExpr,
            "<=" => GimpleTreeCode.LeExpr,
            ">" => GimpleTreeCode.GtExpr,
            _ => GimpleTreeCode.GeExpr,
        };

    // The high words decide unless they are equal, then the low words decide unsigned
    private LirOperand EmitWordComparison(LirBlock block, PendingInstruction pending, GimpleTreeCode code, LirOperand left, LirOperand right,
        LirVirtualRegister? into = null)
    {
        var (leftLow, leftHigh) = SplitWords(left);
        var (rightLow, rightHigh) = SplitWords(right);
        QualifiedType highType = HighWord(left.Type);
        leftHigh = WordConvert(block, pending, highType, leftHigh);
        rightHigh = WordConvert(block, pending, highType, rightHigh);
        QualifiedType truthType = new QualifiedType(TypeCatalog.Instance.Int);
        QualifiedType resultType = into?.Type ?? truthType;
        if (code is GimpleTreeCode.EqExpr or GimpleTreeCode.NeExpr)
        {
            LirOperand lowDifference = WordBitwise(block, pending, GimpleTreeCode.BitXorExpr, LowWord, leftLow, rightLow);
            LirOperand highDifference = WordConvert(block, pending, LowWord, WordBitwise(block, pending, GimpleTreeCode.BitXorExpr, highType, leftHigh, rightHigh));
            LirOperand difference = WordBinary(block, pending, GimpleTreeCode.BitIorExpr, LowWord, lowDifference, highDifference);
            return WordBinary(block, pending, code, resultType, difference, LirOperand.ImmediateValue(0L, LowWord), into);
        }

        GimpleTreeCode strict = code is GimpleTreeCode.LtExpr or GimpleTreeCode.LeExpr ? GimpleTreeCode.LtExpr : GimpleTreeCode.GtExpr;
        LirOperand highDecides = WordBinary(block, pending, strict, truthType, leftHigh, rightHigh);
        LirOperand highEqual = WordBinary(block, pending, GimpleTreeCode.EqExpr, truthType, leftHigh, rightHigh);
        LirOperand lowDecides = WordBinary(block, pending, code, truthType, leftLow, rightLow);
        LirOperand tie = WordBinary(block, pending, GimpleTreeCode.BitAndExpr, truthType, highEqual, lowDecides);
        return WordBinary(block, pending, GimpleTreeCode.BitIorExpr, resultType, highDecides, tie, into);
    }

    private void EmitWordMultiply(LirBlock block, PendingInstruction pending, LirOperand left, LirOperand right, LirVirtualRegister result)
    {
        (LirOperand leftLow, LirOperand leftHigh) = SplitWords(left);
        (LirOperand rightLow, LirOperand rightHigh) = SplitWords(right);
        (LirVirtualRegister resultLow, LirVirtualRegister resultHigh) = WordPairOf(result);
        (bool leftZero, bool leftSign) = HighWordExtension(pending, left);
        (bool rightZero, bool rightSign) = HighWordExtension(pending, right);
        bool signed = leftSign && rightSign && !(leftZero && rightZero);
        QualifiedType factorType = signed ? SignedWord : LowWord;
        LirOperand leftFactor = InRegister(block, WordConvert(block, pending, factorType, leftLow), factorType);
        LirOperand rightFactor = InRegister(block, WordConvert(block, pending, factorType, rightLow), factorType);
        LirOperand high = WordBinary(block, pending, GimpleTreeCode.MultHighpartExpr, factorType, leftFactor, rightFactor);
        LirOperand low = WordBinary(block, pending, GimpleTreeCode.MultExpr, factorType, leftFactor, rightFactor);
        if (!signed && !rightZero)
            high = AddCrossProduct(leftLow, rightHigh);
        if (!signed && !leftZero)
            high = AddCrossProduct(rightLow, leftHigh);
        WordConvert(block, pending, resultHigh.Type, high, resultHigh);
        WordConvert(block, pending, LowWord, low, resultLow);

        LirOperand AddCrossProduct(LirOperand lowFactor, LirOperand highFactor)
        {
            LirOperand product = WordBinary(block, pending, GimpleTreeCode.MultExpr, LowWord, lowFactor, WordConvert(block, pending, LowWord, highFactor));
            return WordBinary(block, pending, GimpleTreeCode.PlusExpr, LowWord, high, product);
        }
    }

    // Reports whether the high word is all zeros, and whether it repeats the sign of the low one
    private (bool Zero, bool Sign) HighWordExtension(PendingInstruction pending, LirOperand value)
    {
        if (value.Kind == LirOperandKind.Immediate)
        {
            UInt128 bits = IntegerConstantEvaluator.Bits128(value.Immediate);
            ulong high = (ulong)(bits >> 64);
            return (high == 0, high == ((ulong)bits >> 63 == 0 ? 0 : ulong.MaxValue));
        }
        if (value.Kind != LirOperandKind.Register || pending.SourceInstruction is null)
            return (false, false);
        foreach (GimpleOperandInfo operand in pending.SourceInstruction.Operands)
        {
            if (operand.Name is not GimpleName name || operand.IsAddress || !ReferenceEquals(GetRegister(name), value.Register))
                continue;
            if (name.Definition?.Statement is not GimpleAssignStatement assign || !ReferenceEquals(assign.Lhs, name) ||
                assign.Subcode == GimpleTreeCode.ViewConvertExpr || !GimpleOperators.IsConversion(assign.Subcode))
            {
                return (false, false);
            }
            QualifiedType source = assign.Operands[0].Type;
            if (!GimpleTypes.IsIntegerLike(source) || _target.SizeOf(source) > 8)
                return (false, false);
            bool signed = GimpleTypes.IsSigned(source, _target);
            return (!signed, signed || _target.SizeOf(source) < 8);
        }
        return (false, false);
    }

    private void EmitWordShift(LirBlock block, PendingInstruction pending, bool left, LirOperand value, int count, LirVirtualRegister result)
    {
        var (low, high) = SplitWords(value);
        (LirVirtualRegister resultLow, LirVirtualRegister resultHigh) = WordPairOf(result);
        QualifiedType highType = resultHigh.Type;
        bool arithmetic = !left && GimpleTypes.IsSigned(value.Type, _target);
        if (count == 0)
        {
            WordConvert(block, pending, highType, high, resultHigh);
            WordConvert(block, pending, LowWord, low, resultLow);
            return;
        }

        if (left)
        {
            if (count >= _wordBytes * 8)
            {
                LirOperand moved = count == _wordBytes * 8 ? low : WordShift(block, pending, GimpleTreeCode.LshiftExpr, LowWord, low, count - _wordBytes * 8);
                WordConvert(block, pending, highType, moved, resultHigh);
                WordConvert(block, pending, LowWord, LirOperand.ImmediateValue(0L, LowWord), resultLow);
                return;
            }

            LirOperand carried = WordShift(block, pending, GimpleTreeCode.RshiftExpr, LowWord, low, _wordBytes * 8 - count);
            LirOperand shiftedHigh = WordShift(block, pending, GimpleTreeCode.LshiftExpr, LowWord, WordConvert(block, pending, LowWord, high), count);
            WordConvert(block, pending, highType, WordBinary(block, pending, GimpleTreeCode.BitIorExpr, LowWord, shiftedHigh, carried), resultHigh);
            WordShift(block, pending, GimpleTreeCode.LshiftExpr, LowWord, low, count, resultLow);
            return;
        }

        LirOperand signedHigh = WordConvert(block, pending, arithmetic ? SignedWord : LowWord, high);
        if (count >= _wordBytes * 8)
        {
            LirOperand moved = count == _wordBytes * 8 ? signedHigh : WordShift(block, pending, GimpleTreeCode.RshiftExpr, signedHigh.Type, signedHigh, count - _wordBytes * 8);
            LirOperand fill = arithmetic
                ? WordShift(block, pending, GimpleTreeCode.RshiftExpr, SignedWord, signedHigh, _wordBytes * 8 - 1)
                : LirOperand.ImmediateValue(0L, LowWord);
            WordConvert(block, pending, LowWord, moved, resultLow);
            WordConvert(block, pending, highType, fill, resultHigh);
            return;
        }

        LirOperand borrowed = WordShift(block, pending, GimpleTreeCode.LshiftExpr, LowWord, WordConvert(block, pending, LowWord, high), _wordBytes * 8 - count);
        LirOperand shiftedLow = WordShift(block, pending, GimpleTreeCode.RshiftExpr, LowWord, low, count);
        LirOperand newLow = WordBinary(block, pending, GimpleTreeCode.BitIorExpr, LowWord, shiftedLow, borrowed);
        WordConvert(block, pending, highType, WordShift(block, pending, GimpleTreeCode.RshiftExpr, signedHigh.Type, signedHigh, count), resultHigh);
        WordConvert(block, pending, LowWord, newLow, resultLow);
    }

    // A register shift takes its count modulo the word on every target with native words, so bit six alone tells whether a word crosses over
    private void EmitWordVariableShift(LirBlock block, PendingInstruction pending, bool left, LirOperand value, LirOperand count, LirVirtualRegister result)
    {
        (LirOperand low, LirOperand high) = SplitWords(value);
        (LirVirtualRegister resultLow, LirVirtualRegister resultHigh) = WordPairOf(result);
        bool arithmetic = !left && GimpleTypes.IsSigned(value.Type, _target);
        QualifiedType outerType = arithmetic ? SignedWord : LowWord;
        GimpleTreeCode code = left ? GimpleTreeCode.LshiftExpr : GimpleTreeCode.RshiftExpr;
        // The outer word is the one the shift moves zeros or signs into
        LirOperand outer = InRegister(block, WordConvert(block, pending, outerType, left ? low : high), outerType);
        LirOperand inner = InRegister(block, WordConvert(block, pending, LowWord, left ? high : low), LowWord);
        count = InRegister(block, WordConvert(block, pending, SignedWord, IsWordPairValue(count) ? SplitWords(count).Low : count), SignedWord);

        LirOperand inverted = WordUnary(block, pending, GimpleTreeCode.BitNotExpr, SignedWord, count);
        LirOperand staysInWord = WordShift(block, pending, GimpleTreeCode.RshiftExpr, SignedWord,
            WordShift(block, pending, GimpleTreeCode.LshiftExpr, SignedWord, inverted, 57), 63);
        LirOperand shiftedOuter = WordBinary(block, pending, code, outerType, outer, count);
        LirOperand carried = WordBinary(block, pending, left ? GimpleTreeCode.RshiftExpr : GimpleTreeCode.LshiftExpr, LowWord,
            WordShift(block, pending, left ? GimpleTreeCode.RshiftExpr : GimpleTreeCode.LshiftExpr, LowWord, WordConvert(block, pending, LowWord, outer), 1), inverted);
        LirOperand shiftedInner = WordBinary(block, pending, GimpleTreeCode.BitIorExpr, LowWord, WordBinary(block, pending, code, LowWord, inner, count), carried);
        LirOperand newInner = Choose(LowWord, shiftedInner, WordConvert(block, pending, LowWord, shiftedOuter));
        LirOperand newOuter = arithmetic
            ? Choose(outerType, shiftedOuter, WordShift(block, pending, GimpleTreeCode.RshiftExpr, outerType, outer, 63))
            : WordBinary(block, pending, GimpleTreeCode.BitAndExpr, outerType, shiftedOuter, WordConvert(block, pending, outerType, staysInWord));
        WordConvert(block, pending, resultHigh.Type, left ? newInner : newOuter, resultHigh);
        WordConvert(block, pending, LowWord, left ? newOuter : newInner, resultLow);

        LirOperand Choose(QualifiedType type, LirOperand within, LirOperand crossing)
        {
            LirOperand difference = WordBinary(block, pending, GimpleTreeCode.BitXorExpr, type, within, crossing);
            LirOperand kept = WordBinary(block, pending, GimpleTreeCode.BitAndExpr, type, difference, WordConvert(block, pending, type, staysInWord));
            return WordBinary(block, pending, GimpleTreeCode.BitXorExpr, type, kept, crossing);
        }
    }

    // The chunks add up to a word with the dividend's remainder, and what is left after it divides exactly by a multiplication
    private void EmitWordDivide(LirBlock block, PendingInstruction pending, bool remainder, LirOperand dividend, LirStrengthReduction.WideDivisor divisor,
        LirVirtualRegister result)
    {
        QualifiedType type = dividend.Type;
        QualifiedType wide = UnsignedOfSize(16);
        bool signed = GimpleTypes.IsSigned(type, _target);
        dividend = InRegister(block, dividend, type);
        LirOperand sign = signed ? WordShift(block, pending, GimpleTreeCode.RshiftExpr, type, dividend, 127) : LirOperand.ImmediateValue(0L, type);
        LirOperand magnitude = WordConvert(block, pending, wide, signed ? ApplySign(type, dividend, sign) : dividend);
        (LirOperand low, LirOperand high) = SplitWords(magnitude);

        LirOperand sum = Chunk(divisor.Shift);
        for (int position = divisor.Shift + divisor.ChunkBits; position < 128; position += divisor.ChunkBits)
        {
            LirOperand chunk = Chunk(position);
            sum = WordBinary(block, pending, GimpleTreeCode.PlusExpr, LowWord, sum, chunk);
            if (divisor.ChunkBits == 64)
                sum = WordBinary(block, pending, GimpleTreeCode.PlusExpr, LowWord, sum, WordBinary(block, pending, GimpleTreeCode.LtExpr, LowWord, sum, chunk));
        }
        LirOperand rest = WordBinary(block, pending, GimpleTreeCode.TruncModExpr, LowWord, sum, LirOperand.ImmediateValue((long)divisor.Odd, LowWord));

        if (remainder)
        {
            if (divisor.Shift != 0)
            {
                LirOperand lowest = WordBinary(block, pending, GimpleTreeCode.BitAndExpr, LowWord, low, LirOperand.ImmediateValue((1L << divisor.Shift) - 1, LowWord));
                rest = WordBinary(block, pending, GimpleTreeCode.BitIorExpr, LowWord, WordShift(block, pending, GimpleTreeCode.LshiftExpr, LowWord, rest, divisor.Shift), lowest);
            }
            if (signed)
                rest = ApplySign(SignedWord, WordConvert(block, pending, SignedWord, rest), WordConvert(block, pending, SignedWord, SplitWords(sign).Low));
            WordConvert(block, pending, type, rest, result);
            return;
        }

        LirOperand multiple = divisor.Shift == 0 ? magnitude : WordShift(block, pending, GimpleTreeCode.RshiftExpr, wide, magnitude, divisor.Shift);
        multiple = WordBinary(block, pending, GimpleTreeCode.MinusExpr, wide, multiple, WordConvert(block, pending, wide, rest));
        LirOperand quotient = WordBinary(block, pending, GimpleTreeCode.MultExpr, wide, multiple, LirOperand.ImmediateValue(divisor.Inverse, wide));
        quotient = WordConvert(block, pending, type, quotient);
        if (signed)
            quotient = ApplySign(type, quotient, divisor.IsNegative ? WordUnary(block, pending, GimpleTreeCode.BitNotExpr, type, sign) : sign);
        WordConvert(block, pending, type, quotient, result);

        LirOperand Chunk(int position)
        {
            LirOperand upper = WordConvert(block, pending, LowWord, high);
            LirOperand bits = position == 0 ? low
                : position == 64 ? upper
                : position > 64 ? WordShift(block, pending, GimpleTreeCode.RshiftExpr, LowWord, upper, position - 64)
                : WordShift(block, pending, GimpleTreeCode.RshiftExpr, LowWord, low, position);
            if (position is > 0 and < 64 && position + divisor.ChunkBits > 64)
                bits = WordBinary(block, pending, GimpleTreeCode.BitIorExpr, LowWord, bits, WordShift(block, pending, GimpleTreeCode.LshiftExpr, LowWord, upper, 64 - position));
            return divisor.ChunkBits == 64 || position + divisor.ChunkBits >= 128
                ? bits
                : WordBinary(block, pending, GimpleTreeCode.BitAndExpr, LowWord, bits, LirOperand.ImmediateValue((1L << divisor.ChunkBits) - 1, LowWord));
        }

        LirOperand ApplySign(QualifiedType signedType, LirOperand value, LirOperand mask)
            => WordBinary(block, pending, GimpleTreeCode.MinusExpr, signedType, WordBinary(block, pending, GimpleTreeCode.BitXorExpr, signedType, value, mask), mask);
    }

    private bool TryEmitWordConversion(LirBlock block, PendingInstruction pending, LirVirtualRegister result, LirOperand operand)
    {
        if (pending.Kind == LirInstructionKind.Cast && TryEmitWordReinterpretation(block, pending, result, operand))
            return true;
        if (GimpleTypes.IsFloating(result.Type) || GimpleTypes.IsFloating(operand.Type) ||
            !GimpleTypes.IsIntegerLike(result.Type) && !GimpleTypes.IsPointerLike(result.Type) ||
            !GimpleTypes.IsIntegerLike(operand.Type) && !GimpleTypes.IsPointerLike(operand.Type))
        {
            return false;
        }

        if (IsWordPair(result.Type))
        {
            (LirVirtualRegister resultLow, LirVirtualRegister resultHigh) = WordPairOf(result);
            if (IsWordPair(operand.Type) && _target.SizeOf(operand.Type) == _target.SizeOf(result.Type))
            {
                if (!IsWordPairValue(operand))
                    return false;
                var (low, high) = SplitWords(operand);
                WordConvert(block, pending, resultHigh.Type, high, resultHigh);
                WordConvert(block, pending, LowWord, low, resultLow);
                return true;
            }
            if (IsWordPairValue(operand) && _target.SizeOf(operand.Type) > _target.SizeOf(result.Type))
            {
                WordConvert(block, pending, result.Type, SplitWords(operand).Low, result);
                return true;
            }
            if (_target.SizeOf(operand.Type) > _wordBytes)
                return false;

            bool signed = GimpleTypes.IsSigned(operand.Type, _target) && !GimpleTypes.IsPointerLike(operand.Type);
            LirOperand word = WordConvert(block, pending, signed ? SignedWord : LowWord, operand);
            if (signed)
                WordConvert(block, pending, resultHigh.Type, WordShift(block, pending, GimpleTreeCode.RshiftExpr, SignedWord, word, _wordBytes * 8 - 1), resultHigh);
            else
                WordConvert(block, pending, resultHigh.Type, LirOperand.ImmediateValue(0L, resultHigh.Type), resultHigh);
            WordConvert(block, pending, LowWord, word, resultLow);
            return true;
        }

        if (!IsWordPairValue(operand))
            return false;
        var (operandLow, operandHigh) = SplitWords(operand);
        if (ValueRangeTable.IsBool(result.Type))
        {
            LirOperand either = WordBinary(block, pending, GimpleTreeCode.BitIorExpr, LowWord, operandLow, WordConvert(block, pending, LowWord, operandHigh));
            WordBinary(block, pending, GimpleTreeCode.NeExpr, result.Type, either, LirOperand.ImmediateValue(0L, LowWord), result);
            return true;
        }

        WordConvert(block, pending, result.Type, operandLow, result);
        return true;
    }

    // A double and a word pair trade their bits through the pair's stack slot
    private bool TryEmitWordReinterpretation(LirBlock block, PendingInstruction pending, LirVirtualRegister result, LirOperand operand)
    {
        if (GimpleTypes.IsFloating(result.Type) && _target.SizeOf(result.Type) == 8 && IsWordPairValue(operand))
        {
            LirAddress slot = LirAddress.ForStackSlot(operand.Kind == LirOperandKind.Register
                ? WordPairSlot(operand.Register!)
                : GetOrCreateAnonymousStackSlot(operand.Type, "wide"));
            var (low, high) = SplitWords(operand);
            WordStore(block, pending, low, slot, 0);
            WordStore(block, pending, high, slot, _wordBytes);
            EmitWordStep(block, pending, LirInstructionKind.Load, result, ImmutableArray<LirOperand>.Empty, LirAddress.ForField(slot, null, result.Type, 0),
                string.Empty, conversionKind: null, GimpleTreeCode.None);
            return true;
        }

        if (GimpleTypes.IsFloating(operand.Type) && _target.SizeOf(operand.Type) == 8 && IsWordPair(result.Type) && !TouchesWordPair(operand))
        {
            LirAddress slot = LirAddress.ForStackSlot(WordPairSlot(result));
            var (low, high) = WordPairOf(result);
            EmitWordStep(block, pending, LirInstructionKind.Store, null, ImmutableArray.Create(operand), LirAddress.ForField(slot, null, operand.Type, 0),
                string.Empty, conversionKind: null, GimpleTreeCode.None);
            WordLoad(block, pending, low, slot, 0);
            WordLoad(block, pending, high, slot, _wordBytes);
            return true;
        }

        return false;
    }

    private bool TryEmitWordCall(LirBlock block, PendingInstruction pending, ImmutableArray<LirOperand> operands)
    {
        if (TouchesWordPair(operands[0]))
            return false;
        for (var i = 1; i < operands.Length; i++)
        {
            if (operands[i].Kind != LirOperandKind.Register && operands[i].Kind != LirOperandKind.Immediate &&
                operands[i].Kind != LirOperandKind.Undefined && TouchesWordPair(operands[i]))
            {
                return false;
            }
        }

        FunctionType? signature = pending.CallSignature;
        var cursor = new AbiCursor();
        if (pending.Result is not null && CAbi.RequiresHiddenReturnBuffer(_target, pending.Result.Type))
            _ = CAbi.AssignHiddenReturnBufferLocation(_target, ref cursor, _target.PointerSize);
        ImmutableArray<LirOperand>.Builder arguments = ImmutableArray.CreateBuilder<LirOperand>(operands.Length);
        arguments.Add(operands[0]);
        for (var i = 1; i < operands.Length; i++)
        {
            LirOperand operand = operands[i];
            bool isVariadicUnnamed = signature is not null && signature.IsVariadic && i - 1 >= signature.Parameters.Length;
            AbiValue abi = CAbi.ClassifyValue(_target, operand.Type, isReturn: false, isVariadicUnnamed, signature?.IsVariadic == true);
            AbiPlacement placement = CAbi.PlaceArgument(abi, ref cursor, _target.PointerSize);
            if (!IsWordPairValue(operand))
                arguments.Add(operand);
            else if (abi.PassingKind == AbiPassingKind.MultiRegister && abi.Segments.Length == 2 && placement.KeepsClassification(abi))
                arguments.Add(WordSegments(block, operand));
            else
                arguments.Add(MaterializeWide(block, pending, operand));
        }

        EmitWithWideResult(block, pending with { Operands = arguments.ToImmutable() });
        return true;
    }

    private bool TryEmitWordSelect(LirBlock block, PendingInstruction pending, LirVirtualRegister? result, ImmutableArray<LirOperand> operands)
    {
        if (result is null)
            return false;
        bool wideCondition = IsWordPairValue(operands[0]) && IsWordPairValue(operands[1]);
        if (!wideCondition && (TouchesWordPair(operands[0]) || TouchesWordPair(operands[1])))
            return false;
        if (IsWordPair(result.Type) ? !IsWordPairValue(operands[2]) || !IsWordPairValue(operands[3]) : TouchesWordPair(operands[2]) || TouchesWordPair(operands[3]))
            return false;

        LirOperand conditionLeft = operands[0];
        LirOperand conditionRight = operands[1];
        string? op = pending.Op;
        GimpleTreeCode treeCode = pending.TreeCode;
        if (wideCondition)
        {
            conditionLeft = EmitWordComparison(block, pending, ComparisonCode(pending.Op ?? string.Empty), operands[0], operands[1]);
            conditionRight = LirOperand.ImmediateValue(0L, conditionLeft.Type);
            op = "!=";
            treeCode = GimpleTreeCode.NeExpr;
        }

        if (!IsWordPair(result.Type))
        {
            EmitInstruction(block, pending with { Operands = ImmutableArray.Create(conditionLeft, conditionRight, operands[2], operands[3]), Op = op, TreeCode = treeCode });
            return true;
        }

        var (trueLow, trueHigh) = SplitWords(operands[2]);
        var (falseLow, falseHigh) = SplitWords(operands[3]);
        (LirVirtualRegister resultLow, LirVirtualRegister resultHigh) = WordPairOf(result);
        Emit(block, LirInstructionKind.Select, resultLow, ImmutableArray.Create(conditionLeft, conditionRight, trueLow, falseLow), address: null, op,
            conversionKind: null, callSignature: null, parallelCopies: default, switchCases: default, target: null, trueTarget: null, falseTarget: null,
            pending.SourceStatement, pending.SourceValue, pending.SourceInstruction, valueNumber: null, treeCode);
        Emit(block, LirInstructionKind.Select, resultHigh, ImmutableArray.Create(conditionLeft, conditionRight,
                WordConvert(block, pending, resultHigh.Type, trueHigh), WordConvert(block, pending, resultHigh.Type, falseHigh)), address: null, op,
            conversionKind: null, callSignature: null, parallelCopies: default, switchCases: default, target: null, trueTarget: null, falseTarget: null,
            pending.SourceStatement, pending.SourceValue, pending.SourceInstruction, valueNumber: null, treeCode);
        return true;
    }

    // The high word picks among the cases that share it, then a word switch picks among their low words
    private void EmitWordSwitch(LirBlock block, PendingInstruction pending, LirOperand value)
    {
        var (low, high) = SplitWords(value);
        LirOperand highWord = WordConvert(block, pending, LowWord, high);
        List<IGrouping<ulong, LirSwitchCase>> groups = pending.SwitchCases
            .GroupBy(switchCase => (ulong)(IntegerConstantEvaluator.Bits128(switchCase.Value.Immediate) >> (_wordBytes * 8)))
            .ToList();
        LirBlock test = block;
        for (var i = 0; i < groups.Count; i++)
        {
            LirBlock cases = NewBlock(block.Name + "_wide_cases", block.SourceBlock, isEdgeSplit: false);
            LirBlock next = i + 1 < groups.Count ? NewBlock(block.Name + "_wide_test", block.SourceBlock, isEdgeSplit: false) : pending.Target!;
            LirOperand match = WordBinary(test, pending, GimpleTreeCode.EqExpr, SignedWord, highWord, LirOperand.ImmediateValue((long)groups[i].Key, LowWord));
            Emit(test, LirInstructionKind.Branch, null, ImmutableArray.Create(match), address: null, op: string.Empty, conversionKind: null, callSignature: null,
                parallelCopies: default, switchCases: default, target: null, trueTarget: cases, falseTarget: next, pending.SourceStatement, pending.SourceValue,
                pending.SourceInstruction, valueNumber: null, GimpleTreeCode.NeExpr);
            ImmutableArray<LirSwitchCase> lowCases = groups[i]
                .Select(switchCase =>
                {
                    UInt128 bits = IntegerConstantEvaluator.Bits128(switchCase.Value.Immediate);
                    return new LirSwitchCase(LirOperand.ImmediateValue(_wordBytes == 8 ? unchecked((long)(ulong)bits) : (long)(uint)bits, LowWord), switchCase.Target);
                })
                .ToImmutableArray();
            Emit(cases, LirInstructionKind.Switch, null, ImmutableArray.Create(low), address: null, op: string.Empty, conversionKind: null, callSignature: null,
                parallelCopies: default, lowCases, pending.Target, trueTarget: null, falseTarget: null, pending.SourceStatement, pending.SourceValue,
                pending.SourceInstruction, valueNumber: null);
            test = next;
        }
        if (groups.Count == 0)
        {
            Emit(block, LirInstructionKind.Jump, null, ImmutableArray<LirOperand>.Empty, address: null, op: string.Empty, conversionKind: null, callSignature: null,
                parallelCopies: default, switchCases: default, pending.Target, trueTarget: null, falseTarget: null, pending.SourceStatement, pending.SourceValue,
                pending.SourceInstruction, valueNumber: null);
        }
    }

    private LirAddress LowWordAddress(LirAddress address)
    {
        if (!AddressTouchesWordPair(address))
            return address;
        return address.Kind switch
        {
            LirAddressKind.Indirect => LirAddress.Indirect(LowWordOf(address.BaseOperand!), address.ElementType),
            LirAddressKind.Element => LirAddress.Element(LowWordAddress(address.BaseAddress!), address.Index is null ? null : LowWordOf(address.Index),
                address.ElementType, address.Scale),
            LirAddressKind.Field => LirAddress.ForField(LowWordAddress(address.BaseAddress!), address.Field, address.ElementType, address.Displacement),
            _ => address,
        };
    }

    private LirOperand LowWordOf(LirOperand operand)
    {
        while (IsWordPairRegister(operand) && _target.SizeOf(operand.Type) > _target.PointerSize)
            operand = LirOperand.ForRegister(WordPairOf(operand.Register!).Low);
        return operand;
    }

    private bool TryEmitWordBranch(LirBlock block, PendingInstruction pending, ImmutableArray<LirOperand> operands)
    {
        LirOperand truth;
        if (operands.Length == 1)
        {
            if (!IsWordPairValue(operands[0]))
                return false;
            var (low, high) = SplitWords(operands[0]);
            truth = WordBinary(block, pending, GimpleTreeCode.BitIorExpr, LowWord, low, WordConvert(block, pending, LowWord, high));
        }
        else
        {
            if (!IsWordPairValue(operands[0]) || !IsWordPairValue(operands[1]))
                return false;
            truth = EmitWordComparison(block, pending, ComparisonCode(pending.Op ?? string.Empty), operands[0], operands[1]);
        }

        PendingInstruction branch = pending with { Operands = ImmutableArray.Create(truth), Op = string.Empty, TreeCode = GimpleTreeCode.NeExpr };
        if (!TryEmitWordPairs(block, branch))
            EmitInstruction(block, branch);
        return true;
    }

    // What has no word form yet reads a 64-bit value back from memory and leaves its result there for the words to load
    private void EmitThroughWideHomes(LirBlock block, PendingInstruction pending)
    {
        ImmutableArray<LirOperand> operands = pending.Operands.IsDefault ? pending.Operands : pending.Operands.Select(operand => MaterializeWide(block, pending, operand)).ToImmutableArray();
        LirAddress? address = pending.Address is null ? null : MaterializeWideAddress(block, pending, pending.Address);
        ImmutableArray<LirParallelCopy> copies = pending.ParallelCopies;
        List<(LirVirtualRegister Wide, LirVirtualRegister Home)> splitCopies = new();
        if (!copies.IsDefault)
        {
            ImmutableArray<LirParallelCopy>.Builder rewritten = ImmutableArray.CreateBuilder<LirParallelCopy>(copies.Length);
            foreach (LirParallelCopy copy in copies)
            {
                LirVirtualRegister destination = copy.Destination;
                if (IsWordPair(destination.Type))
                {
                    LirVirtualRegister home = WideHome(destination);
                    splitCopies.Add((destination, home));
                    destination = home;
                }
                rewritten.Add(new LirParallelCopy(destination, MaterializeWide(block, pending, copy.Source)));
            }
            copies = rewritten.ToImmutable();
        }

        EmitWithWideResult(block, pending with { Operands = operands, Address = address, ParallelCopies = copies });
        foreach (var (wide, home) in splitCopies)
            LoadWordPair(block, pending, wide, home);
    }

    private void EmitWithWideResult(LirBlock block, PendingInstruction pending)
    {
        LirVirtualRegister? result = pending.Result;
        if (result is null || !IsWordPair(result.Type))
        {
            EmitInstruction(block, pending);
            return;
        }

        LirVirtualRegister home = WideHome(result);
        EmitInstruction(block, pending with { Result = home });
        LoadWordPair(block, pending, result, home);
    }

    private LirVirtualRegister WideHome(LirVirtualRegister register)
    {
        LirVirtualRegister home = NewVirtualRegister(register.Type, sourceName: null, valueNumber: null);
        home.HomeSlot = WordPairSlot(register);
        return home;
    }

    private void LoadWordPair(LirBlock block, PendingInstruction pending, LirVirtualRegister wide, LirVirtualRegister home)
    {
        var (low, high) = WordPairOf(wide);
        LirAddress slot = LirAddress.ForStackSlot(home.HomeSlot!);
        WordLoad(block, pending, low, slot, 0);
        WordLoad(block, pending, high, slot, _target.SizeOf(wide.Type) / 2);
    }

    private LirOperand MaterializeWide(LirBlock block, PendingInstruction pending, LirOperand operand)
    {
        if (operand.Kind == LirOperandKind.Segments && operand.Parts.Any(IsWordPairRegister))
            return LirOperand.ForSegments(operand.Type, operand.Parts.Select(part => MaterializeWide(block, pending, part)).ToImmutableArray());
        if (operand.Kind == LirOperandKind.Address && operand.Address is not null && AddressTouchesWordPair(operand.Address))
            return LirOperand.ForAddress(MaterializeWideAddress(block, pending, operand.Address));
        if (IsWordPairValue(operand) && operand.Kind == LirOperandKind.Immediate)
        {
            LirVirtualRegister constant = NewVirtualRegister(operand.Type, sourceName: null, valueNumber: null);
            (LirVirtualRegister constantLow, LirVirtualRegister constantHigh) = WordPairOf(constant);
            (LirOperand lowValue, LirOperand highValue) = SplitWords(operand);
            WordConvert(block, pending, constantLow.Type, lowValue, constantLow);
            WordConvert(block, pending, constantHigh.Type, highValue, constantHigh);
            operand = LirOperand.ForRegister(constant);
        }
        if (!IsWordPairRegister(operand))
            return operand;

        var (low, high) = WordPairOf(operand.Register!);
        LirStackSlot slot = WordPairSlot(operand.Register!);
        LirAddress address = LirAddress.ForStackSlot(slot);
        WordStore(block, pending, LirOperand.ForRegister(low), address, 0);
        WordStore(block, pending, LirOperand.ForRegister(high), address, _target.SizeOf(operand.Type) / 2);
        LirVirtualRegister wide = NewVirtualRegister(operand.Type, sourceName: null, valueNumber: null);
        wide.HomeSlot = slot;
        return LirOperand.ForRegister(wide);
    }

    private LirAddress MaterializeWideAddress(LirBlock block, PendingInstruction pending, LirAddress address)
    {
        if (!AddressTouchesWordPair(address))
            return address;
        return address.Kind switch
        {
            LirAddressKind.Indirect => LirAddress.Indirect(MaterializeWide(block, pending, address.BaseOperand!), address.ElementType),
            LirAddressKind.Element => LirAddress.Element(MaterializeWideAddress(block, pending, address.BaseAddress!),
                address.Index is null ? null : MaterializeWide(block, pending, address.Index), address.ElementType, address.Scale),
            LirAddressKind.Field => LirAddress.ForField(MaterializeWideAddress(block, pending, address.BaseAddress!), address.Field, address.ElementType, address.Displacement),
            _ => address,
        };
    }

    private void EmitNop(LirBlock block, GimpleStatement statement)
        => Emit(block, LirInstructionKind.Nop, null, ImmutableArray<LirOperand>.Empty, address: null, op: string.Empty, conversionKind: null,
            callSignature: null, parallelCopies: default, switchCases: default, target: null, trueTarget: null, falseTarget: null,
            sourceStatement: statement, sourceValue: null, sourceInstruction: _currentInstruction, valueNumber: null);

    private bool HasTerminator(LirBlock block)
    {
        return _instructions.TryGetValue(block, out var list) &&
               list.Count != 0 &&
               list[^1].IsTerminator;
    }

    private LirBlock NewBlock(string name, ControlFlowBlock? sourceBlock, bool isEdgeSplit)
    {
        var block = new LirBlock(_blocks.Count, name, sourceBlock, isEdgeSplit);
        _blocks.Add(block);
        return block;
    }

    private LirVirtualRegister NewVirtualRegister(QualifiedType type, GimpleName? sourceName, ValueNumber? valueNumber)
    {
        var registerClass = GetRegisterClass(type);
        var fixedRegister = TryGetFixedRegister(sourceName, registerClass);
        var register = new LirVirtualRegister(_registers.Count, type, registerClass, sourceName, valueNumber, fixedRegister);
        _registers.Add(register);
        return register;
    }

    private LirVirtualRegister GetResultRegister(QualifiedType type, GimpleOperandInfo? expression, LirVirtualRegister? destination)
        => GetResultRegister(type, GetValueNumber(expression), destination);

    private LirVirtualRegister GetResultRegister(QualifiedType type, ValueNumber? valueNumber, LirVirtualRegister? destination)
    {
        if (destination is not null && SameType(destination.Type, type))
            return destination;

        return NewVirtualRegister(type, sourceName: null, valueNumber);
    }

    private MachineRegister TryGetFixedRegister(GimpleName? sourceName, LirRegisterClass registerClass)
    {
        if (sourceName?.Variable.Symbol is not VariableSymbol variable || variable.ExplicitRegisterName is null)
            return MachineRegister.Invalid;
        return TargetRegisterInfo.TryParseExplicitRegister(_target, variable.ExplicitRegisterName, registerClass, out var register)
            ? register
            : MachineRegister.Invalid;
    }

    private LirVirtualRegister GetRegister(GimpleName name)
    {
        if (!_registersByName.TryGetValue(name, out var register))
        {
            _function.ValueNumbering.TryGetValueNumber(name, out var valueNumber);
            register = NewVirtualRegister(name.Type, name, valueNumber);
            _registersByName.Add(name, register);
        }

        return register;
    }

    private LirOperand GetPhiInputOperand(GimpleValue input)
        => input is GimpleConstantValue constant ? ConstantOperand(constant) : GetOperand((GimpleName)input);

    private LirOperand GetOperand(GimpleName name)
    {
        if (name.IsUndefined)
            return LirOperand.Undefined(name, name.Type);
        if (_foldedPointers.ContainsKey(name) || _foldedIndices.ContainsKey(name))
            return MaterializeFold(name);

        return LirOperand.ForRegister(GetRegister(name));
    }

    private LirStackSlot GetOrCreateStackSlot(GimpleVariableDeclaration declaration)
    {
        if (declaration.Symbol is not null && _stackSlotsBySymbol.TryGetValue(declaration.Symbol, out var existing))
            return existing;

        var name = declaration.Symbol?.Name ?? "local";
        var slot = NewStackSlot(name, declaration.Type, declaration.Symbol, temporary: null, isParameter: declaration.Symbol is ParameterSymbol, declaration.StorageClass);
        if (declaration.Symbol is not null)
            _stackSlotsBySymbol[declaration.Symbol] = slot;
        return slot;
    }

    private LirStackSlot GetOrCreateStackSlot(Symbol symbol, QualifiedType type, bool isParameter, StorageClass storageClass)
    {
        if (_stackSlotsBySymbol.TryGetValue(symbol, out var existing))
            return existing;

        var slot = NewStackSlot(symbol.Name, type, symbol, temporary: null, isParameter, storageClass);
        _stackSlotsBySymbol.Add(symbol, slot);
        return slot;
    }

    private LirStackSlot GetOrCreateStackSlot(GimpleTemporaryValue temporary)
    {
        if (_stackSlotsByTemporary.TryGetValue(temporary, out var existing))
            return existing;

        var slot = NewStackSlot(temporary.Name, temporary.Type, symbol: null, temporary, isParameter: false, StorageClass.Auto);
        _stackSlotsByTemporary.Add(temporary, slot);
        return slot;
    }

    private LirStackSlot GetOrCreateAnonymousStackSlot(QualifiedType type, string name)
        => NewStackSlot(name, type, symbol: null, temporary: null, isParameter: false, StorageClass.Auto);

    private LirStackSlot NewStackSlot(string name, QualifiedType type, Symbol? symbol, GimpleTemporaryValue? temporary, bool isParameter, StorageClass storageClass)
    {
        var size = _target.SizeOf(type);
        var alignment = symbol is TypedSymbol typed ? Math.Max(_target.AlignOf(type), typed.Alignment) : _target.AlignOf(type);
        var slot = new LirStackSlot(_stackSlots.Count, name, type, size, alignment, symbol, temporary, isParameter, storageClass);
        _stackSlots.Add(slot);
        return slot;
    }

    private GimpleDefinition? GetPrimaryDefinition(GimpleStatementAnnotations instruction)
    {
        foreach (var definition in instruction.Definitions)
        {
            if (definition.Name.Variable.Kind != GimpleVariableKind.Memory)
                return definition;
        }

        return null;
    }

    private bool TryGetExpression(GimpleStatementAnnotations instruction, int index, out GimpleOperandInfo expression)
    {
        if (index >= 0 && index < instruction.Operands.Length)
        {
            expression = instruction.Operands[index];
            return true;
        }

        expression = null!;
        return false;
    }

    private GimpleOperandInfo? GetChild(GimpleOperandInfo? expression, int index)
    {
        if (expression is null || index < 0 || index >= expression.Children.Length)
            return null;

        return expression.Children[index];
    }

    private ValueNumber? GetValueNumber(GimpleOperandInfo? expression)
    {
        if (expression is null)
            return null;

        _function.ValueNumbering.TryGetValueNumber(expression, out var valueNumber);
        return valueNumber;
    }

    private bool IsStackAllocatedLocal(GimpleVariableDeclaration declaration)
    {
        if (declaration.Symbol is not VariableSymbol variable)
            return declaration.Symbol is ParameterSymbol;

        return variable.StorageClass is StorageClass.None or StorageClass.Auto or StorageClass.Register;
    }

    private int GetFieldOffset(FieldSymbol? field)
        => field is null ? 0 : _target.GetFieldPlacement(field).ByteOffset;

    private static int AlignTo(int value, int alignment)
    {
        if (alignment <= 1)
            return value;

        var remainder = value % alignment;
        return remainder == 0 ? value : checked(value + alignment - remainder);
    }

    private static string GetBlockName(ControlFlowBlock block)
        => block.Label?.Name ?? "bb" + block.Ordinal.ToString(CultureInfo.InvariantCulture);

    private static string TokenText(SyntaxToken token)
        => string.IsNullOrEmpty(token.Text) ? token.Kind.ToString() : token.Text;

    private static bool IsComparisonOperator(string op)
        => op is "==" or "!=" or "<" or "<=" or ">" or ">=";

    private static bool TryGetImmediateTruth(LirOperand operand, out bool truth)
    {
        if (operand.Kind != LirOperandKind.Immediate)
        {
            truth = false;
            return false;
        }

        switch (operand.Immediate)
        {
            case null:
                truth = false;
                return true;
            case bool value:
                truth = value;
                return true;
            case char value:
                truth = value != 0;
                return true;
            case byte value:
                truth = value != 0;
                return true;
            case sbyte value:
                truth = value != 0;
                return true;
            case short value:
                truth = value != 0;
                return true;
            case ushort value:
                truth = value != 0;
                return true;
            case int value:
                truth = value != 0;
                return true;
            case uint value:
                truth = value != 0;
                return true;
            case long value:
                truth = value != 0;
                return true;
            case ulong value:
                truth = value != 0;
                return true;
            case float value:
                truth = value != 0.0f;
                return true;
            case double value:
                truth = value != 0.0;
                return true;
            case decimal value:
                truth = value != 0m;
                return true;
            default:
                truth = false;
                return false;
        }
    }

    private static bool SameType(QualifiedType left, QualifiedType right)
        => left.Type.ToDisplayString() == right.Type.ToDisplayString();

    private static bool IsVoid(QualifiedType type)
        => type.Type is BuiltinType builtin && builtin.BuiltinKind == BuiltinTypeKind.Void;

    private LirRegisterClass GetRegisterClass(QualifiedType type) => CAbi.PreferredLirRegisterClass(_target, type);

    internal readonly struct LoweredLirFunction
    {
        public LirFunction Function { get; }
        public ImmutableArray<LirProblem> Problems { get; }

        public LoweredLirFunction(LirFunction function, ImmutableArray<LirProblem> problems)
        {
            Function = function ?? throw new ArgumentNullException(nameof(function));
            Problems = problems.IsDefault ? ImmutableArray<LirProblem>.Empty : problems;
        }
    }
}

public sealed class LirPrinter
{
    private readonly StringBuilder _builder = new();
    private readonly LirOptions _options;
    private int _indent;

    private LirPrinter(LirOptions? options)
    {
        _options = options ?? LirOptions.Default;
    }

    public static string Print(LirModule module, LirOptions? options = null)
    {
        if (module is null)
            throw new ArgumentNullException(nameof(module));

        var printer = new LirPrinter(options);
        printer.WriteModule(module);
        return printer._builder.ToString();
    }

    public static string Print(LirFunction function, LirOptions? options = null)
    {
        if (function is null)
            throw new ArgumentNullException(nameof(function));

        var printer = new LirPrinter(options);
        printer.WriteFunction(function);
        return printer._builder.ToString();
    }

    public static void WriteTo(TextWriter writer, LirModule module, LirOptions? options = null)
    {
        if (writer is null)
            throw new ArgumentNullException(nameof(writer));

        writer.Write(Print(module, options));
    }

    public static void WriteTo(TextWriter writer, LirFunction function, LirOptions? options = null)
    {
        if (writer is null)
            throw new ArgumentNullException(nameof(writer));

        writer.Write(Print(function, options));
    }

    private void WriteModule(LirModule module)
    {
        WriteLine("lir module");
        _indent++;

        foreach (var global in module.Globals)
            WriteLine("global " + FormatSymbol(global.Symbol) + " : " + global.Type.ToDisplayString() + " storage=" + global.StorageClass);

        if (module.Globals.Length != 0 && module.Functions.Length != 0)
            WriteLine(string.Empty);

        for (var i = 0; i < module.Functions.Length; i++)
        {
            if (i != 0)
                WriteLine(string.Empty);
            WriteFunction(module.Functions[i]);
        }

        if (module.Problems.Length != 0)
        {
            WriteLine(string.Empty);
            WriteLine("problems");
            _indent++;
            foreach (var problem in module.Problems)
                WriteLine(problem.Kind + ": " + problem.Message);
            _indent--;
        }

        _indent--;
    }

    private void WriteFunction(LirFunction function)
    {
        var name = function.Symbol?.Name ?? "<anonymous-function>";
        WriteLine("function @" + name);
        _indent++;

        if (function.VirtualRegisters.Length != 0)
        {
            WriteLine("vregs");
            _indent++;
            foreach (var register in function.VirtualRegisters)
            {
                var line = register.Name + " : " + register.Type.ToDisplayString() + " class=" + register.RegisterClass;
                if (register.SourceName is not null)
                    line += " source=" + register.SourceName;
                if (_options.EmitValueNumberComments && register.ValueNumber is not null)
                    line += " ; " + register.ValueNumber;
                WriteLine(line);
            }
            _indent--;
        }

        if (function.StackSlots.Length != 0)
        {
            WriteLine("stack");
            _indent++;
            foreach (var slot in function.StackSlots)
            {
                var line = slot + " " + slot.Name + " : " + slot.Type.ToDisplayString() +
                           " size=" + slot.Size.ToString(CultureInfo.InvariantCulture) +
                           " align=" + slot.Alignment.ToString(CultureInfo.InvariantCulture);
                if (slot.IsParameter)
                    line += " parameter";
                WriteLine(line);
            }
            _indent--;
        }

        foreach (var block in function.Blocks)
        {
            WriteLine(block.Name + ":");
            _indent++;
            foreach (var instruction in block.Instructions)
                WriteInstruction(instruction);
            _indent--;
        }

        if (function.Problems.Length != 0)
        {
            WriteLine("problems");
            _indent++;
            foreach (var problem in function.Problems)
                WriteLine(problem.Kind + ": " + problem.Message);
            _indent--;
        }

        _indent--;
    }

    private void WriteInstruction(LirInstruction instruction)
    {
        var line = instruction.Ordinal.ToString(CultureInfo.InvariantCulture).PadLeft(4, ' ') + ": ";
        switch (instruction.Kind)
        {
            case LirInstructionKind.Nop:
                line += "nop";
                break;

            case LirInstructionKind.Vector:
                line += (instruction.Result is null ? string.Empty : FormatResult(instruction) + " = ") + "vector." + instruction.VectorOperation +
                    (instruction.TreeCode == GimpleTreeCode.None ? string.Empty : "." + GimpleOperators.Name(instruction.TreeCode)) +
                    " " + string.Join(", ", instruction.Operands.Select(FormatOperand));
                break;

            case LirInstructionKind.Parameter:
                line += FormatResult(instruction) + " = param";
                if (!string.IsNullOrEmpty(instruction.Operator))
                    line += " " + instruction.Operator;
                break;

            case LirInstructionKind.Copy:
                line += FormatResult(instruction) + " = copy " + FormatOperand(instruction.Operands[0]);
                break;

            case LirInstructionKind.ParallelCopy:
                line += "parallelcopy ";
                line += string.Join(", ", instruction.ParallelCopies.Select(move => move.Destination + " <- " + FormatOperand(move.Source)));
                break;

            case LirInstructionKind.Constant:
                line += FormatResult(instruction) + " = const " + FormatOperand(instruction.Operands[0]);
                break;

            case LirInstructionKind.Zero:
                line += FormatResult(instruction) + " = zero";
                break;

            case LirInstructionKind.Unary:
                line += FormatResult(instruction) + " = " + instruction.Operator + " " + FormatOperand(instruction.Operands[0]);
                break;

            case LirInstructionKind.Binary:
                line += FormatResult(instruction) + " = " + FormatOperand(instruction.Operands[0]) + " " + instruction.Operator + " " + FormatOperand(instruction.Operands[1]);
                break;

            case LirInstructionKind.MultiplyAdd:
                line += FormatResult(instruction) + " = " + instruction.Operator + " " + string.Join(", ", instruction.Operands.Select(FormatOperand));
                break;

            case LirInstructionKind.Select:
                line += FormatResult(instruction) + " = select " + FormatOperand(instruction.Operands[0]) + " " + instruction.Operator + " " +
                    FormatOperand(instruction.Operands[1]) + " ? " + FormatOperand(instruction.Operands[2]) + " : " + FormatOperand(instruction.Operands[3]);
                break;

            case LirInstructionKind.Convert:
                line += FormatResult(instruction) + " = convert." + instruction.Operator + " " + FormatOperand(instruction.Operands[0]);
                break;

            case LirInstructionKind.Cast:
                line += FormatResult(instruction) + " = cast " + FormatOperand(instruction.Operands[0]);
                break;

            case LirInstructionKind.AddressOf:
                line += FormatResult(instruction) + " = addressof " + FormatAddress(instruction.Address);
                break;

            case LirInstructionKind.Load:
                line += FormatResult(instruction) + " = load " + FormatAddress(instruction.Address);
                break;

            case LirInstructionKind.Store:
                line += "store " + FormatAddress(instruction.Address) + " <- " + FormatOperand(instruction.Operands[0]);
                break;

            case LirInstructionKind.Atomic:
                line += (instruction.Result is null ? string.Empty : FormatResult(instruction) + " = ") + "atomic." + instruction.Atomic.Operation + "." + instruction.Atomic.Order +
                    (instruction.Address is null ? string.Empty : " " + FormatAddress(instruction.Address)) +
                    (instruction.Operands.Length == 0 ? string.Empty : ", " + string.Join(", ", instruction.Operands.Select(FormatOperand)));
                break;

            case LirInstructionKind.ZeroMemory:
                line += "zeromem " + FormatAddress(instruction.Address);
                if (instruction.Operands.Length != 0)
                    line += " bytes=" + FormatOperand(instruction.Operands[0]);
                break;

            case LirInstructionKind.Call:
                if (instruction.Result is not null)
                    line += FormatResult(instruction) + " = ";
                line += (instruction.IsTailCall ? "tailcall " : "call ") + FormatOperand(instruction.Operands[0]) + "(" + string.Join(", ", instruction.Operands.Skip(1).Select(FormatOperand)) + ")";
                if (instruction.Target is not null)
                    line += " unwind " + instruction.Target;
                break;

            case LirInstructionKind.LandingPad:
                line += (instruction.Result is null ? "_" : FormatResult(instruction)) + string.Concat(instruction.ParallelCopies.Select(static copy => ", " + copy.Destination)) + " = landingpad";
                break;

            case LirInstructionKind.VaStart:
                if (instruction.Result is not null)
                    line += FormatResult(instruction) + " = ";
                line += "vastart";
                if (instruction.Operands.Length != 0)
                    line += " " + string.Join(", ", instruction.Operands.Select(FormatOperand));
                break;

            case LirInstructionKind.VaArg:
                if (instruction.Result is not null)
                    line += FormatResult(instruction) + " = ";
                line += "vaarg " + string.Join(", ", instruction.Operands.Select(FormatOperand));
                break;

            case LirInstructionKind.StackAllocate:
            case LirInstructionKind.StackSave:
            case LirInstructionKind.StackRestore:
                if (instruction.Result is not null)
                    line += FormatResult(instruction) + " = ";
                line += instruction.Kind switch
                {
                    LirInstructionKind.StackAllocate => "stackalloc",
                    LirInstructionKind.StackSave => "stacksave",
                    _ => "stackrestore",
                };
                if (instruction.Operands.Length != 0)
                    line += " " + string.Join(", ", instruction.Operands.Select(FormatOperand));
                break;

            case LirInstructionKind.InlineAssembly:
                line += "asm \"" + EscapeString(instruction.Operator) + "\"";
                break;

            case LirInstructionKind.Jump:
                line += "jump " + FormatBlock(instruction.Target);
                break;

            case LirInstructionKind.Branch:
                line += instruction.Operands.Length == 2 && !string.IsNullOrEmpty(instruction.Operator)
                    ? "branch " + FormatOperand(instruction.Operands[0]) + " " + instruction.Operator + " " + FormatOperand(instruction.Operands[1]) + " ? " + FormatBlock(instruction.TrueTarget) + " : " + FormatBlock(instruction.FalseTarget)
                    : "branch " + FormatOperand(instruction.Operands[0]) + " ? " + FormatBlock(instruction.TrueTarget) + " : " + FormatBlock(instruction.FalseTarget);
                break;

            case LirInstructionKind.Switch:
                line += "switch " + FormatOperand(instruction.Operands[0]) + " default " + FormatBlock(instruction.Target);
                if (instruction.SwitchCases.Length != 0)
                    line += " { " + string.Join(", ", instruction.SwitchCases.Select(c => FormatOperand(c.Value) + " -> " + FormatBlock(c.Target))) + " }";
                break;

            case LirInstructionKind.IndirectJump:
                line += "jump *" + string.Join(", ", instruction.Operands.Select(FormatOperand));
                break;

            case LirInstructionKind.Return:
                line += instruction.Operands.Length == 0 ? "return" : "return " + string.Join(", ", instruction.Operands.Select(FormatOperand));
                if (instruction.Operator.Length != 0)
                    line += " ; " + instruction.Operator;
                break;

            case LirInstructionKind.ReturnBuffer:
                line += FormatResult(instruction) + " = returnbuffer";
                break;

            case LirInstructionKind.Unreachable:
                line += "unreachable";
                break;

            default:
                line += instruction.Kind.ToString().ToLowerInvariant();
                break;
        }

        if (_options.EmitValueNumberComments && instruction.ValueNumber is not null)
            line += " ; " + instruction.ValueNumber;

        WriteLine(line);
    }

    private static string FormatResult(LirInstruction instruction)
        => instruction.Result?.ToString() ?? "%void";

    private static string FormatOperand(LirOperand operand)
    {
        switch (operand.Kind)
        {
            case LirOperandKind.Register:
                return operand.Register!.ToString();
            case LirOperandKind.Immediate:
                return FormatImmediate(operand.Immediate);
            case LirOperandKind.Symbol:
                return FormatSymbol(operand.Symbol);
            case LirOperandKind.StackSlot:
                return operand.StackSlot!.ToString();
            case LirOperandKind.Address:
                return FormatAddress(operand.Address);
            case LirOperandKind.Label:
                return FormatBlock(operand.Label);
            case LirOperandKind.Undefined:
                return operand.UndefinedName is null ? "undef" : "undef(" + operand.UndefinedName + ")";
            case LirOperandKind.Void:
                return "void";
            case LirOperandKind.Segments:
                return "segments(" + string.Join(", ", operand.Parts.Select(FormatOperand)) + ")";
            default:
                return "<none>";
        }
    }

    private static string FormatAddress(LirAddress? address)
    {
        if (address is null)
            return "<addr>";

        switch (address.Kind)
        {
            case LirAddressKind.StackSlot:
                return "&" + address.StackSlot;
            case LirAddressKind.Symbol:
                return "&" + FormatSymbol(address.Symbol);
            case LirAddressKind.Indirect:
                return "*" + FormatOperand(address.BaseOperand ?? LirOperand.None);
            case LirAddressKind.Element:
                return "element(" + FormatAddress(address.BaseAddress) +
                       (address.Index is null ? string.Empty : ", index=" + FormatOperand(address.Index)) +
                       ", scale=" + address.Scale.ToString(CultureInfo.InvariantCulture) + ")";
            case LirAddressKind.Field:
                return "field(" + FormatAddress(address.BaseAddress) + ", ." +
                       (address.Field?.Name ?? "<field>") + ", +" +
                       address.Displacement.ToString(CultureInfo.InvariantCulture) + ")";
            default:
                return "<addr>";
        }
    }

    private static string FormatSymbol(Symbol? symbol)
        => symbol is null ? "@<anonymous>" : "@" + symbol.Name;

    private static string FormatBlock(LirBlock? block)
        => block?.Name ?? "<missing>";

    private static string EscapeString(string text)
    {
        var builder = new StringBuilder(text.Length);
        foreach (var ch in text)
        {
            switch (ch)
            {
                case '\\': builder.Append("\\\\"); break;
                case '"': builder.Append("\\\""); break;
                case '\n': builder.Append("\\n"); break;
                case '\r': builder.Append("\\r"); break;
                case '\t': builder.Append("\\t"); break;
                default: builder.Append(ch); break;
            }
        }

        return NarrowStringEncoding.EscapeKeptBytes(builder.ToString());
    }

    private static string FormatImmediate(object? value)
    {
        if (value is null)
            return "null";

        if (value is string text)
            return "\"" + NarrowStringEncoding.EscapeKeptBytes(text.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal)) + "\"";

        if (value is char ch)
            return "'" + ch.ToString().Replace("\\", "\\\\", StringComparison.Ordinal).Replace("'", "\\'", StringComparison.Ordinal) + "'";

        if (value is IFormattable formattable)
            return formattable.ToString(null, CultureInfo.InvariantCulture);

        return value.ToString() ?? string.Empty;
    }

    private void WriteLine(string text)
    {
        if (text.Length != 0)
            _builder.Append(' ', _indent * 2);
        _builder.AppendLine(text);
    }
}
