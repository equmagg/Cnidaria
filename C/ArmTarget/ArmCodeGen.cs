using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using System.Text;
using Cnidaria.Arm;

namespace Cnidaria.C;

public sealed class ArmCodeGeneratorOptions
{
    public static ArmCodeGeneratorOptions Default => new ArmCodeGeneratorOptions();

    public bool EmitStartup { get; set; } = true;
    internal Action<NativeUnwindInfo>? RecordUnwindInfo { get; set; }
    internal bool EmitUnwindTables { get; set; }
    public string EntryFunctionName { get; set; } = "main";

    /// <summary>Hands control to __libc_start_main instead of calling main and exiting through a raw system call.</summary>
    public bool CLibraryStartup { get; set; }
}

public sealed class ArmCodeGenerator
{
    private const string TextSectionName = ".text";
    private const string RodataSectionName = ".rodata";
    private const string StringSectionName = ".rodata.str1.1";
    private const string DataSectionName = ".data";
    private const string BssSectionName = ".bss";

    private readonly LirModule _module;
    private readonly FileScopeLinkageMap _fileScopeLinkage;
    private readonly TargetInfo _target;
    private readonly ArmTarget _machineTarget;
    private readonly LSRAOptions _allocationOptions;
    private readonly ArmCodeGeneratorOptions _options;
    private readonly Dictionary<FunctionSymbol, string> _functionLabels = new Dictionary<FunctionSymbol, string>();
    private readonly Dictionary<string, string> _functionLabelsByName = new Dictionary<string, string>(StringComparer.Ordinal);
    private readonly Dictionary<GimpleLabel, string> _labelAddressLabels = new Dictionary<GimpleLabel, string>();
    private readonly Dictionary<LirBlock, List<string>> _labelAddressBlocks = new Dictionary<LirBlock, List<string>>();
    private readonly Dictionary<Symbol, string> _dataLabels = new Dictionary<Symbol, string>();
    private readonly Dictionary<string, string> _dataLabelsByName = new Dictionary<string, string>(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _stringLabels = new Dictionary<string, string>(StringComparer.Ordinal);
    private readonly HashSet<string> _usedLabels = new HashSet<string>(StringComparer.Ordinal);
    private readonly HashSet<string> _externalLabels = new HashSet<string>(StringComparer.Ordinal);
    private readonly List<ArmObjectSymbol> _symbols = new List<ArmObjectSymbol>();
    private readonly DataSectionBuilder _rodata = new DataSectionBuilder(RodataSectionName, ArmObjectSectionKind.Rodata);
    private readonly DataSectionBuilder _strings = new DataSectionBuilder(StringSectionName, ArmObjectSectionKind.Rodata);
    private readonly DataSectionBuilder _data = new DataSectionBuilder(DataSectionName, ArmObjectSectionKind.Data);
    private readonly BssSectionBuilder _bss = new BssSectionBuilder(BssSectionName);
    private TextSectionBuilder _text = null!;
    private readonly UnwindTables? _unwindTables;
    private UnwindFunction? _unwindFunction;
    private int _nextLocalId;

    private ArmCodeGenerator(LirModule module, LSRAOptions? allocationOptions, ArmCodeGeneratorOptions? options)
    {
        _module = module ?? throw new ArgumentNullException(nameof(module));
        _fileScopeLinkage = FileScopeLinkageMap.Create(_module.SemanticModel);
        _target = module.SemanticModel.Compilation.Options.Target;
        if (_target.Architecture is not TargetArchitectureKind.Arm32 and not TargetArchitectureKind.Arm64)
            throw new NotSupportedException("ARM C backend requires Arm32 or Arm64 target.");
        _machineTarget = ArmTarget.FromTargetInfo(_target);
        _allocationOptions = ReserveCodeGenScratchRegisters(_target, allocationOptions ?? LSRAOptions.ForTarget(_target));
        _options = options ?? ArmCodeGeneratorOptions.Default;
        if (_options.EmitUnwindTables)
            _unwindTables = new UnwindTables(_target, _machineTarget.Is64Bit ? new UnwindRegisters(31, 30, -8, UnwindRegisterNumber) : new UnwindRegisters(13, 14, -4, UnwindRegisterNumber),
                CreateLocalLabel, GetFunctionLabel, GetSymbolLabel);
    }

    private static LSRAOptions ReserveCodeGenScratchRegisters(TargetInfo target, LSRAOptions options)
    {
        var reservedGeneral = ImmutableHashSet.CreateBuilder<MachineRegister>();
        var reservedVector = ImmutableHashSet.CreateBuilder<MachineRegister>();
        if (target.Architecture == TargetArchitectureKind.Arm64)
        {
            reservedGeneral.UnionWith(new[]
            {
                MachineRegister.X8,
                MachineRegister.X9,
                MachineRegister.X10,
                MachineRegister.X11,
                MachineRegister.X12,
            });
            reservedVector.UnionWith(new[]
            {
                MachineRegister.V29,
                MachineRegister.V30,
                MachineRegister.V31,
            });
        }
        else if (target.OperatingSystem == OperatingSystemKind.Windows)
        {
            reservedGeneral.UnionWith(new[]
            {
                MachineRegister.X7,
                MachineRegister.X8,
                MachineRegister.X10,
                MachineRegister.X11,
                MachineRegister.X12,
            });
        }
        else
        {
            reservedGeneral.UnionWith(new[]
            {
                MachineRegister.X8,
                MachineRegister.X9,
                MachineRegister.X10,
                MachineRegister.X11,
                MachineRegister.X12,
            });
        }

        return new LSRAOptions(
            generalRegisters: options.GeneralRegisters.Where(r => !reservedGeneral.Contains(r)).ToImmutableArray(),
            floatingRegisters: ImmutableArray<MachineRegister>.Empty,
            vectorRegisters: target.Architecture == TargetArchitectureKind.Arm64
                ? options.VectorRegisters.Where(r => !reservedVector.Contains(r)).ToImmutableArray()
                : ImmutableArray<MachineRegister>.Empty,
            callBoundarySplitClasses: target.Architecture == TargetArchitectureKind.Arm64
                ? ImmutableArray.Create(LirRegisterClass.General, LirRegisterClass.Address, LirRegisterClass.Vector)
                : ImmutableArray.Create(LirRegisterClass.General, LirRegisterClass.Address),
            stackAlignment: options.StackAlignment,
            spillSlotSize: options.SpillSlotSize,
            spillSlotAlignment: options.SpillSlotAlignment,
            stackArgumentSlotSize: options.StackArgumentSlotSize);
    }

    public static ArmProgram Generate(
        LirModule module,
        LSRAOptions? allocationOptions = null,
        ArmCodeGeneratorOptions? options = null)
        => new ArmCodeGenerator(module, allocationOptions, options).Generate();

    private ArmProgram Generate()
    {
        _text = new TextSectionBuilder(TextSectionName);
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
            ? _target.OperatingSystem switch
            {
                OperatingSystemKind.Linux => EmitLinuxStart(selectedEntry),
                OperatingSystemKind.Windows => EmitWindowsStart(selectedEntry),
                _ => selectedEntry,
            }
            : selectedEntry;

        _text.RelaxBranches(_symbols, _machineTarget);
        AddSectionSymbols();
        var dataSections = ImmutableArray.CreateBuilder<ArmDataSection>();
        dataSections.Add(_rodata.ToSection());
        dataSections.Add(_strings.ToSection());
        dataSections.Add(_data.ToSection());
        dataSections.Add(_bss.ToSection());
        if (_unwindTables is not null)
        {
            foreach (UnwindSection section in _unwindTables.CreateSections())
                dataSections.Add(CreateUnwindSection(section));
        }

        return new ArmProgram(
            _machineTarget,
            _text.ToSection(),
            dataSections.ToImmutable(),
            _symbols.ToImmutableArray(),
            entry);
    }

    private const string LibcStartMain = "__libc_start_main";

    private string EmitLinuxStart(string userEntryLabel)
    {
        if (_options.CLibraryStartup && _machineTarget.Is64Bit)
            return EmitLinuxCLibraryStart(userEntryLabel);

        var label = CreateUniqueGlobalLabel("_start");
        var startOffset = _text.ByteLength;
        _text.DefineLabel(label);
        BeginUnwindFunction(isOutermost: true);

        if (_machineTarget.Is64Bit)
        {
            Emit(ArmInstruction.Binary(ArmInstrKind.Ldr, Reg(ArmRegister.X0, 8), Mem(ArmRegister.Sp, 0, 8)));
            EmitAddImmediate(ArmRegister.X1, ArmRegister.Sp, 8, 8);
            Emit(ArmInstruction.Ternary(ArmInstrKind.Add, Reg(ArmRegister.X2, 8), Reg(ArmRegister.X0, 8), ArmOperand.ImmediateOperand(1)));
            Emit(ArmInstruction.Ternary(ArmInstrKind.Lsl, Reg(ArmRegister.X2, 8), Reg(ArmRegister.X2, 8), ArmOperand.ImmediateOperand(3)));
            Emit(ArmInstruction.Ternary(ArmInstrKind.Add, Reg(ArmRegister.X2, 8), Reg(ArmRegister.X1, 8), Reg(ArmRegister.X2, 8)));
            if (!string.IsNullOrEmpty(userEntryLabel))
                EmitDirectCall(userEntryLabel);
            else
                EmitLoadImmediate(ArmRegister.X0, 0, 8);
            EmitLoadImmediate(ArmRegister.X8, 93, 8);
            Emit(ArmInstruction.Unary(ArmInstrKind.Svc, ArmOperand.ImmediateOperand(0)));
            Emit(ArmInstruction.Unary(ArmInstrKind.Brk, ArmOperand.ImmediateOperand(0)));
        }
        else
        {
            Emit(ArmInstruction.Binary(ArmInstrKind.Ldr, Reg(ArmRegister.R0, 4), Mem(ArmRegister.Sp32, 0, 4)));
            EmitAddImmediate(ArmRegister.R1, ArmRegister.Sp32, 4, 4);
            Emit(ArmInstruction.Ternary(ArmInstrKind.Add, Reg(ArmRegister.R2, 4), Reg(ArmRegister.R0, 4), ArmOperand.ImmediateOperand(1)));
            Emit(ArmInstruction.Ternary(ArmInstrKind.Lsl, Reg(ArmRegister.R2, 4), Reg(ArmRegister.R2, 4), ArmOperand.ImmediateOperand(2)));
            Emit(ArmInstruction.Ternary(ArmInstrKind.Add, Reg(ArmRegister.R2, 4), Reg(ArmRegister.R1, 4), Reg(ArmRegister.R2, 4)));
            if (!string.IsNullOrEmpty(userEntryLabel))
                EmitDirectCall(userEntryLabel);
            else
                EmitLoadImmediate(ArmRegister.R0, 0, 4);
            EmitLoadImmediate(ArmRegister.R7, 1, 4);
            Emit(ArmInstruction.Unary(ArmInstrKind.Svc, ArmOperand.ImmediateOperand(0)));
            Emit(ArmInstruction.Unary(ArmInstrKind.Bkpt, ArmOperand.ImmediateOperand(0)));
        }

        EndUnwindFunction();
        _symbols.Add(new ArmObjectSymbol(
            label, TextSectionName, startOffset, _text.ByteLength - startOffset, ArmObjectSymbolBinding.Global, ArmObjectSymbolKind.Function));
        return label;
    }

    /// <summary>The AArch64 entry sequence that crt1.o provides, so a glibc image is initialised before main runs.</summary>
    private string EmitLinuxCLibraryStart(string userEntryLabel)
    {
        if (string.IsNullOrEmpty(userEntryLabel))
            throw new InvalidOperationException("A C library entry sequence needs an entry function.");

        var label = CreateUniqueGlobalLabel("_start");
        var startOffset = _text.ByteLength;
        _text.DefineLabel(label);
        BeginUnwindFunction(isOutermost: true);
        AddExternalSymbol(LibcStartMain, ArmObjectSymbolKind.Function);

        EmitLoadImmediate(ArmRegister.X29, 0, 8);
        EmitLoadImmediate(ArmRegister.X30, 0, 8);
        Emit(ArmInstruction.Binary(ArmInstrKind.Mov, Reg(ArmRegister.X5, 8), Reg(ArmRegister.X0, 8)));
        Emit(ArmInstruction.Binary(ArmInstrKind.Ldr, Reg(ArmRegister.X1, 8), Mem(ArmRegister.Sp, 0, 8)));
        EmitAddImmediate(ArmRegister.X2, ArmRegister.Sp, 8, 8);
        EmitAddImmediate(ArmRegister.X6, ArmRegister.Sp, 0, 8);
        MaterializeSymbolAddress(userEntryLabel, ArmRegister.X0);
        EmitLoadImmediate(ArmRegister.X3, 0, 8);
        EmitLoadImmediate(ArmRegister.X4, 0, 8);
        EmitDirectCall(LibcStartMain);
        Emit(ArmInstruction.Unary(ArmInstrKind.Brk, ArmOperand.ImmediateOperand(0)));

        EndUnwindFunction();
        _symbols.Add(new ArmObjectSymbol(
            label, TextSectionName, startOffset, _text.ByteLength - startOffset, ArmObjectSymbolBinding.Global, ArmObjectSymbolKind.Function));
        return label;
    }

    private string EmitWindowsStart(string userEntryLabel)
    {
        var label = CreateUniqueGlobalLabel("mainCRTStartup");
        var startOffset = _text.ByteLength;
        _text.DefineLabel(label);
        BeginUnwindFunction(isOutermost: true);

        var argumentSize = _machineTarget.Is64Bit ? 8 : 4;
        EmitLoadImmediate(_machineTarget.Is64Bit ? ArmRegister.X0 : ArmRegister.R0, 0, argumentSize);
        EmitLoadImmediate(_machineTarget.Is64Bit ? ArmRegister.X1 : ArmRegister.R1, 0, argumentSize);
        EmitLoadImmediate(_machineTarget.Is64Bit ? ArmRegister.X2 : ArmRegister.R2, 0, argumentSize);
        if (!string.IsNullOrEmpty(userEntryLabel))
            EmitDirectCall(userEntryLabel);

        AddExternalSymbol("__imp_ExitProcess", ArmObjectSymbolKind.Object);
        var scratch = _machineTarget.Is64Bit ? ArmRegister.X16 : ArmRegister.R12;
        MaterializeSymbolAddress("__imp_ExitProcess", scratch);
        Emit(ArmInstruction.Binary(ArmInstrKind.Ldr, Reg(scratch, _target.PointerSize), Mem(scratch, 0, _target.PointerSize)));
        Emit(ArmInstruction.Unary(_machineTarget.Is64Bit ? ArmInstrKind.Blr : ArmInstrKind.Blx, Reg(scratch, _target.PointerSize)));
        Emit(ArmInstruction.Unary(_machineTarget.Is64Bit ? ArmInstrKind.Brk : ArmInstrKind.Bkpt, ArmOperand.ImmediateOperand(0)));

        EndUnwindFunction();
        _symbols.Add(new ArmObjectSymbol(
            label, TextSectionName, startOffset, _text.ByteLength - startOffset, ArmObjectSymbolBinding.Global, ArmObjectSymbolKind.Function));
        return label;
    }

    private void Emit(ArmInstruction instruction)
        => _text.Emit(instruction);

    private static ArmOperand Reg(ArmRegister register, int size)
        => ArmOperand.RegisterOperand(register, size);

    private static ArmOperand Mem(ArmRegister register, long displacement, int size)
        => ArmOperand.Memory(register, displacement, size);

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
        _symbols.Add(new ArmObjectSymbol(TextSectionName, TextSectionName, 0, _text.ByteLength, ArmObjectSymbolBinding.Local, ArmObjectSymbolKind.Section));
        _symbols.Add(new ArmObjectSymbol(RodataSectionName, RodataSectionName, 0, _rodata.ByteLength, ArmObjectSymbolBinding.Local, ArmObjectSymbolKind.Section));
        _symbols.Add(new ArmObjectSymbol(StringSectionName, StringSectionName, 0, _strings.ByteLength, ArmObjectSymbolBinding.Local, ArmObjectSymbolKind.Section));
        _symbols.Add(new ArmObjectSymbol(DataSectionName, DataSectionName, 0, _data.ByteLength, ArmObjectSymbolBinding.Local, ArmObjectSymbolKind.Section));
        _symbols.Add(new ArmObjectSymbol(BssSectionName, BssSectionName, 0, _bss.ByteLength, ArmObjectSymbolBinding.Local, ArmObjectSymbolKind.Section));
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
                var binding = internalLinkage ? ArmObjectSymbolBinding.Local : ArmObjectSymbolBinding.Global;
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
        => AddExternalSymbol(CreateExternalLabel(symbol.Name), ArmObjectSymbolKind.Object);

    private void AddExternalFunctionSymbol(FunctionSymbol symbol)
        => AddExternalSymbol(CreateExternalLabel(symbol.Name), ArmObjectSymbolKind.Function);

    private void AddExternalSymbol(string name, ArmObjectSymbolKind kind)
    {
        if (_externalLabels.Add(name))
            _symbols.Add(new ArmObjectSymbol(name, string.Empty, 0, 0, ArmObjectSymbolBinding.External, kind));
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
                if (_target.Endianness == TargetEndianness.Big)
                    Array.Reverse(raw);
                section.EmitBytes(raw, Math.Min(availableSize, 4));
                return Math.Min(availableSize, 4);
            }

            var raw64 = BitConverter.GetBytes(Convert.ToDouble(value, CultureInfo.InvariantCulture));
            if (_target.Endianness == TargetEndianness.Big)
                Array.Reverse(raw64);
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
        section.EmitInteger(ConvertIntegerConstant(value), size, _target.Endianness);
        return size;
    }

    private void EmitPointerRelocation(DataSectionBuilder section, string symbol, long addend = 0)
    {
        var offset = section.ByteLength;
        section.EmitZero(_target.PointerSize);
        section.AddRelocation(offset, symbol, addend, ArmObjectRelocationKind.AbsolutePointer);
        _text.Reference(symbol);
    }

    // The addend is the entry's place in its table, which leaves the distance from the table start to the target
    private void EmitTableEntryRelocation(DataSectionBuilder section, string symbol, int entryOffset)
    {
        section.AddRelocation(section.ByteLength, symbol, entryOffset, ArmObjectRelocationKind.PcRelative32);
        section.EmitZero(4);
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
            throw new NotSupportedException("Cannot emit anonymous functions to object code.");

        var allocation = LinearScanRegisterAllocator.Allocate(function, _target, _allocationOptions);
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
        _text.DefineLabel(label);
        BeginUnwindFunction(isOutermost: false, function.Symbol.Personality);
        context.EmitPrologue();
        context.EmitBlocks();
        if (!_text.EndsWithoutFallthrough)
            context.EmitTrap();
        EndUnwindFunction();
        var size = _text.ByteLength - startOffset;
        var binding = _fileScopeLinkage.IsInternal(function.Symbol) ? ArmObjectSymbolBinding.Local : ArmObjectSymbolBinding.Global;
        _symbols.Add(new ArmObjectSymbol(label, TextSectionName, startOffset, size, binding, ArmObjectSymbolKind.Function));
    }

    private ArmDataSection CreateUnwindSection(UnwindSection section)
    {
        var builder = new DataSectionBuilder(section.Name, ArmObjectSectionKind.Rodata);
        builder.Align(4);
        foreach (UnwindReference reference in section.References)
        {
            if (reference.Kind == UnwindReferenceKind.Distance)
            {
                section.SetWord(reference.Offset, _text.GetOffset(reference.Label) + reference.Addend - _text.GetOffset(reference.Origin!));
                continue;
            }

            builder.AddRelocation(reference.Offset, reference.Label, reference.Addend, ArmObjectRelocationKind.PcRelative32);
            _text.Reference(reference.Label);
        }

        builder.EmitBytes([.. section.Bytes], section.Length);
        if (section.Label is not null)
            builder.DefineSymbol(section.Label, 0, 0, ArmObjectSymbolBinding.Local, _symbols);
        return builder.ToSection();
    }

    // The numbers of the vector registers continue in the tables of 64-bit ARM, those of 32-bit ARM start much higher
    private int UnwindRegisterNumber(MachineRegister register)
    {
        int firstVector = _machineTarget.Is64Bit ? 64 : 256;
        return register switch
        {
            >= MachineRegister.V0 => firstVector + (register - MachineRegister.V0),
            >= MachineRegister.F0 => firstVector + (register - MachineRegister.F0),
            _ => register - MachineRegister.X0,
        };
    }

    private string GetFunctionLabel(string name)
    {
        if (_functionLabelsByName.TryGetValue(name, out string? label))
            return label;
        AddExternalSymbol(name, ArmObjectSymbolKind.Function);
        return CreateExternalLabel(name);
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
        _strings.DefineSymbol(label, offset, bytes.Length + 1, ArmObjectSymbolBinding.Local, _symbols);
        _strings.EmitBytes(bytes, bytes.Length);
        _strings.EmitByte(0);
        _stringLabels.Add(text, label);
        return label;
    }

    // Absolute code addresses: the image is linked at a fixed base, so no runtime relocation is needed
    private string CreateJumpTable(IReadOnlyList<string> targetLabels)
    {
        var label = CreateLocalLabel("jump_table");
        int offset = _rodata.Align(4);
        _rodata.DefineSymbol(label, offset, targetLabels.Count * 4, ArmObjectSymbolBinding.Local, _symbols);
        for (int i = 0; i < targetLabels.Count; i++)
            EmitTableEntryRelocation(_rodata, targetLabels[i], i * 4);
        return label;
    }

    private void EmitDirectCall(string label)
    {
        var offset = _text.ByteLength;
        Emit(ArmInstruction.Branch(ArmInstrKind.Bl, label));
        _text.AddRelocation(offset, label, 0, _machineTarget.Is64Bit ? ArmObjectRelocationKind.AArch64Call26 : ArmObjectRelocationKind.ArmCall24);
    }

    private void MaterializeSymbolAddress(string symbol, ArmRegister destination)
    {
        if (_machineTarget.Is64Bit)
        {
            var adrpOffset = _text.ByteLength;
            Emit(ArmInstruction.Binary(ArmInstrKind.Adrp, Reg(destination, 8), ArmOperand.SymbolOperand(symbol, ArmRelocationKind.Adrp)));
            _text.AddRelocation(adrpOffset, symbol, 0, ArmObjectRelocationKind.AArch64Adrp21);
            var addOffset = _text.ByteLength;
            Emit(ArmInstruction.Ternary(ArmInstrKind.Add, Reg(destination, 8), Reg(destination, 8), ArmOperand.ImmediateOperand(0)));
            _text.AddRelocation(addOffset, symbol, 0, ArmObjectRelocationKind.AArch64AddLow12);
        }
        else
        {
            var lowOffset = _text.ByteLength;
            Emit(ArmInstruction.Binary(ArmInstrKind.Movw, Reg(destination, 4), ArmOperand.ImmediateOperand(0)));
            _text.AddRelocation(lowOffset, symbol, 0, ArmObjectRelocationKind.ArmMovw16);
            var highOffset = _text.ByteLength;
            Emit(ArmInstruction.Binary(ArmInstrKind.Movt, Reg(destination, 4), ArmOperand.ImmediateOperand(0)));
            _text.AddRelocation(highOffset, symbol, 0, ArmObjectRelocationKind.ArmMovt16);
        }
    }

    private void EmitLoadImmediate(ArmRegister destination, long value, int size)
    {
        if (_machineTarget.Is64Bit)
        {
            var width = size == 4 ? 32 : 64;
            var mask = width == 32 ? 0xFFFFFFFFUL : ulong.MaxValue;
            var bits = unchecked((ulong)value) & mask;

            // movz starts from zero and movn from all ones, so whichever leaves fewer parts to fill wins
            var negated = ~bits & mask;
            var inverted = CountNonZeroParts(negated, width) < CountNonZeroParts(bits, width);
            var seed = inverted ? ArmInstrKind.Movn : ArmInstrKind.Movz;
            var parts = inverted ? negated : bits;

            var first = true;
            for (var shift = 0; shift < width; shift += 16)
            {
                var part = (int)((parts >> shift) & 0xFFFF);
                if (part == 0)
                    continue;
                // movn writes the complement of its own part, so only the seed reads the inverted value
                Emit(ArmInstruction.Ternary(
                    first ? seed : ArmInstrKind.Movk,
                    Reg(destination, size),
                    ArmOperand.ImmediateOperand(first ? part : (int)((bits >> shift) & 0xFFFF)),
                    ArmOperand.ImmediateOperand(shift)));
                first = false;
            }
            // Every part matched the seed's own fill, so the seed alone with a zero part is the value
            if (first)
                Emit(ArmInstruction.Ternary(seed, Reg(destination, size), ArmOperand.ImmediateOperand(0), ArmOperand.ImmediateOperand(0)));
            return;
        }

        var raw = unchecked((uint)value);
        Emit(ArmInstruction.Binary(ArmInstrKind.Movw, Reg(destination, 4), ArmOperand.ImmediateOperand(raw & 0xFFFF)));
        if ((raw >> 16) != 0)
            Emit(ArmInstruction.Binary(ArmInstrKind.Movt, Reg(destination, 4), ArmOperand.ImmediateOperand(raw >> 16)));
    }

    private static int CountNonZeroParts(ulong bits, int width)
    {
        var count = 0;
        for (var shift = 0; shift < width; shift += 16)
        {
            if (((bits >> shift) & 0xFFFF) != 0)
                count++;
        }
        return count;
    }

    private void EmitAddImmediate(ArmRegister destination, ArmRegister source, int immediate, int size)
    {
        if (immediate == 0)
        {
            if (destination != source)
            {
                if (_machineTarget.Is64Bit && (destination == ArmRegister.Sp || source == ArmRegister.Sp))
                    Emit(ArmInstruction.Ternary(ArmInstrKind.Add, Reg(destination, size), Reg(source, size), ArmOperand.ImmediateOperand(0)));
                else
                    Emit(ArmInstruction.Binary(ArmInstrKind.Mov, Reg(destination, size), Reg(source, size)));
            }
            return;
        }

        var magnitude = Math.Abs((long)immediate);
        if (_machineTarget.Is64Bit && (destination == ArmRegister.Sp || source == ArmRegister.Sp))
        {
            var remaining = magnitude;
            var currentSource = source;
            while (remaining != 0)
            {
                var part = Math.Min(remaining, 4095);
                Emit(ArmInstruction.Ternary(
                    immediate < 0 ? ArmInstrKind.Sub : ArmInstrKind.Add,
                    Reg(destination, size),
                    Reg(currentSource, size),
                    ArmOperand.ImmediateOperand(part)));
                currentSource = destination;
                remaining -= part;
            }
            return;
        }

        if (_machineTarget.Is64Bit && magnitude <= 4095)
        {
            Emit(ArmInstruction.Ternary(
                immediate < 0 ? ArmInstrKind.Sub : ArmInstrKind.Add,
                Reg(destination, size),
                Reg(source, size),
                ArmOperand.ImmediateOperand(magnitude)));
            return;
        }

        if (!_machineTarget.Is64Bit && magnitude <= 255)
        {
            Emit(ArmInstruction.Ternary(
                immediate < 0 ? ArmInstrKind.Sub : ArmInstrKind.Add,
                Reg(destination, size),
                Reg(source, size),
                ArmOperand.ImmediateOperand(magnitude)));
            return;
        }

        var scratch = _machineTarget.Is64Bit ? ArmRegister.X17 : ArmRegister.R12;
        EmitLoadImmediate(scratch, magnitude, size);
        Emit(ArmInstruction.Ternary(
            immediate < 0 ? ArmInstrKind.Sub : ArmInstrKind.Add,
            Reg(destination, size),
            Reg(source, size),
            Reg(scratch, size)));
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

    private static bool IsPointerLike(QualifiedType type)
        => type.Type.Kind is TypeKind.Pointer or TypeKind.Array or TypeKind.Function;

    private static bool IsAggregateType(QualifiedType type)
        => type.Type.Kind is TypeKind.Struct or TypeKind.Union or TypeKind.Array ||
            type.Type is BuiltinType builtin && builtin.BuiltinKind is BuiltinTypeKind.Int128 or BuiltinTypeKind.UnsignedInt128;

    private static bool IsFloatType(QualifiedType type)
        => IsFloat32(type) || IsFloat64(type);

    private static bool IsFloat32(QualifiedType type)
        => type.Type is BuiltinType builtin && builtin.BuiltinKind == BuiltinTypeKind.Float;

    private static bool IsFloat64(QualifiedType type)
        => type.Type is BuiltinType builtin && builtin.BuiltinKind is BuiltinTypeKind.Double or BuiltinTypeKind.LongDouble;

    private sealed class FunctionEmissionContext
    {
        private MachineRegister Scratch0 => _owner._machineTarget.Is64Bit
            ? MachineRegister.X8
            : _owner._target.OperatingSystem == OperatingSystemKind.Windows ? MachineRegister.X7 : MachineRegister.X8;
        private MachineRegister Scratch1 => _owner._machineTarget.Is64Bit
            ? MachineRegister.X9
            : _owner._target.OperatingSystem == OperatingSystemKind.Windows ? MachineRegister.X8 : MachineRegister.X9;
        private MachineRegister Scratch2 => MachineRegister.X10;
        private MachineRegister Scratch3 => MachineRegister.X11;
        private MachineRegister Scratch4 => MachineRegister.X12;
        private MachineRegister FpScratch0 => MachineRegister.V29;
        private MachineRegister FpScratch1 => MachineRegister.V30;
        private MachineRegister FpScratch2 => MachineRegister.V31;

        private readonly ArmCodeGenerator _owner;
        private readonly LirFunction _function;
        private readonly AllocationResult _allocation;
        private readonly string _functionLabel;
        private readonly IReadOnlyDictionary<LirBlock, string> _labels;
        private readonly IReadOnlyDictionary<LirBlock, LirBlock> _jumpOnlyBlocks;
        private readonly bool _hasCalls;
        private readonly int _lrSaveOffset;
        private readonly int _scratchSaveOffset;
        private readonly int _backendTempOffset;
        private readonly int _wideTempOffset;
        private readonly int _varArgsGpSaveAreaOffset;
        private readonly int _varArgsGpSaveAreaSize;
        private readonly int _varArgsVrSaveAreaOffset;
        private readonly int _varArgsVrSaveAreaSize;
        private readonly int _totalFrameSize;
        private readonly string _epilogueLabel;
        private bool _epilogueReferenced;
        private bool _epilogueEmitted;
        private readonly IntegerRepresentationFact[] _integerRepresentationFacts = new IntegerRepresentationFact[32];
        private int _currentInstructionPosition;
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

        public FunctionEmissionContext(
            ArmCodeGenerator owner,
            LirFunction function,
            AllocationResult allocation,
            string functionLabel,
            IReadOnlyDictionary<LirBlock, string> labels,
            IReadOnlyDictionary<LirBlock, LirBlock> jumpOnlyBlocks)
        {
            _owner = owner ?? throw new ArgumentNullException(nameof(owner));
            _function = function ?? throw new ArgumentNullException(nameof(function));
            _allocation = allocation ?? throw new ArgumentNullException(nameof(allocation));
            _functionLabel = functionLabel ?? string.Empty;
            _labels = labels ?? throw new ArgumentNullException(nameof(labels));
            _jumpOnlyBlocks = jumpOnlyBlocks;
            var instructions = function.Blocks.SelectMany(static b => b.Instructions).ToArray();
            _hasCalls = instructions.Any(i => i.Kind == LirInstructionKind.Call && !i.IsTailCall ||
                i.Kind == LirInstructionKind.InlineAssembly && (i.SourceStatement is not GimpleAsmStatement asmStatement || InlineAsmConstraints.MayCall(asmStatement, owner._target)));
            _lrSaveOffset = _hasCalls ? AlignUp(_allocation.Frame.FrameSize, _owner._target.PointerAlignment) : -1;
            var frameSize = _allocation.Frame.FrameSize;
            if (_hasCalls)
                frameSize = Math.Max(frameSize, checked(_lrSaveOffset + _owner._target.PointerSize));

            _scratchSaveOffset = _owner._machineTarget.Is64Bit ? -1 : AlignUp(frameSize, 4);
            if (!_owner._machineTarget.Is64Bit)
                frameSize = checked(_scratchSaveOffset + 16);

            var callStagingSlots = 0;
            foreach (LirInstruction instruction in instructions)
            {
                if (instruction.Kind != LirInstructionKind.Call || instruction.Operands.Length == 0)
                    continue;
                int slots = PlaceCallArguments(instruction, 1).NeedsStaging ? instruction.Operands.Length - 1 : 0;
                // ARM32 parks an indirect target in the slot after the arguments
                if (!_owner._machineTarget.Is64Bit && !(instruction.Operands[0].Kind == LirOperandKind.Symbol && instruction.Operands[0].Symbol is FunctionSymbol))
                    slots = instruction.Operands.Length;
                callStagingSlots = Math.Max(callStagingSlots, slots);
            }
            var memoryCopySlots = 0;
            foreach (LirInstruction instruction in instructions)
            {
                if (instruction.Kind != LirInstructionKind.ParallelCopy)
                    continue;
                LirParallelCopy[] copies = instruction.ParallelCopies
                    .Where(copy => allocation.RequiresPhysicalParallelCopy(copy) && !IsWideScalar(copy.Destination.Type))
                    .ToArray();
                if (copies.Length > 1 && !allocation.TryOrderParallelCopies(copies, out _) && !allocation.TrySequenceCyclicParallelCopy(instruction, copies, out _))
                    memoryCopySlots = Math.Max(memoryCopySlots, copies.Length);
            }
            var temporarySlotSize = AlignUp(_owner._target.RegisterSize, _owner._allocationOptions.SpillSlotAlignment);
            var backendTempSize = Math.Max(
                checked(callStagingSlots * _owner._allocationOptions.StackArgumentSlotSize),
                checked(memoryCopySlots * temporarySlotSize));
            _backendTempOffset = AlignUp(frameSize, _owner._target.PointerAlignment);
            frameSize = checked(_backendTempOffset + backendTempSize);

            _wideTempOffset = -1;
            if (!_owner._machineTarget.Is64Bit && instructions.Any(InvolvesWideScalar))
            {
                var wideCopies = instructions
                    .Where(static i => i.Kind == LirInstructionKind.ParallelCopy)
                    .Select(i => i.ParallelCopies.Count(copy => IsWideScalar(copy.Destination.Type)))
                    .DefaultIfEmpty(0)
                    .Max();
                _wideTempOffset = AlignUp(frameSize, 8);
                frameSize = checked(_wideTempOffset + WideStashOffset + wideCopies * 8);
            }
            ComputeArmVarArgsSaveAreaSizes(out _varArgsGpSaveAreaSize, out _varArgsVrSaveAreaSize);
            _totalFrameSize = AlignUp(
                checked(frameSize + _varArgsGpSaveAreaSize + _varArgsVrSaveAreaSize),
                _allocation.Frame.FrameAlignment);
            if (UsesAapcs64VaList)
            {
                _varArgsVrSaveAreaOffset = _varArgsVrSaveAreaSize == 0
                    ? -1
                    : checked(_totalFrameSize - _varArgsVrSaveAreaSize);
                _varArgsGpSaveAreaOffset = _varArgsGpSaveAreaSize == 0
                    ? -1
                    : checked(_totalFrameSize - _varArgsVrSaveAreaSize - _varArgsGpSaveAreaSize);
            }
            else
            {
                _varArgsVrSaveAreaOffset = -1;
                _varArgsGpSaveAreaOffset = _varArgsGpSaveAreaSize == 0
                    ? -1
                    : checked(_totalFrameSize - _varArgsGpSaveAreaSize);
            }
            _epilogueLabel = owner.CreateLocalLabel(functionLabel + "_epilogue");
        }

        private void RecordUnwindInfo()
        {
            if (_owner._options.RecordUnwindInfo is null || !_hasCalls)
                return;
            var saved = ImmutableArray.CreateBuilder<(MachineRegister Register, int Offset, int Size)>();
            foreach (var pair in _allocation.Frame.SavedRegisterOffsets)
                saved.Add((pair.Key, pair.Value, RegisterSaveSize(pair.Key)));
            _owner._options.RecordUnwindInfo(new NativeUnwindInfo(
                _functionLabel, _totalFrameSize, _lrSaveOffset,
                _allocation.Frame.HasDynamicStack ? _allocation.Frame.FrameBaseSaveOffset : -1,
                saved.ToImmutable()));
        }

        private void RecordUnwindStep(UnwindStepKind kind, MachineRegister register, int value = 0)
            => _owner._unwindFunction?.AddStep(kind, _owner._text.ByteLength, register, value);

        public void EmitPrologue()
        {
            RecordUnwindInfo();
            AdjustStack(-_totalFrameSize);
            if (_totalFrameSize != 0)
                RecordUnwindStep(UnwindStepKind.Allocate, MachineRegister.Invalid, _totalFrameSize);
            if (_allocation.Frame.HasDynamicStack)
            {
                MachineRegister frameRegister = TargetRegisterInfo.FrameBaseRegister(_owner._target);
                var frameBase = ToArmRegister(frameRegister);
                EmitMemoryStore(frameBase, StackPointerArm, _allocation.Frame.FrameBaseSaveOffset, _owner._target.PointerSize);
                RecordUnwindStep(UnwindStepKind.Save, frameRegister, _allocation.Frame.FrameBaseSaveOffset);
                MoveStackPointer(frameBase, StackPointerArm);
                RecordUnwindStep(UnwindStepKind.SetFrame, frameRegister);
            }
            SaveIncomingHiddenReturnBuffer();
            SaveIncomingVarArgs();
            TransferSavedRegisters(store: true);
            if (!_owner._machineTarget.Is64Bit)
            {
                StoreRegister(Scratch0, _scratchSaveOffset, 4);
                StoreRegister(Scratch1, _scratchSaveOffset + 4, 4);
                StoreRegister(Scratch2, _scratchSaveOffset + 8, 4);
                StoreRegister(Scratch3, _scratchSaveOffset + 12, 4);
                RecordUnwindStep(UnwindStepKind.Save, Scratch0, _scratchSaveOffset);
                RecordUnwindStep(UnwindStepKind.Save, Scratch1, _scratchSaveOffset + 4);
                RecordUnwindStep(UnwindStepKind.Save, Scratch2, _scratchSaveOffset + 8);
                RecordUnwindStep(UnwindStepKind.Save, Scratch3, _scratchSaveOffset + 12);
            }
        }

        private bool UsesAapcs64VaList
            => _owner._machineTarget.Is64Bit && _owner._machineTarget.Abi == ArmAbiKind.Aapcs64;

        private void ComputeArmVarArgsSaveAreaSizes(out int gpSize, out int vrSize)
        {
            gpSize = 0;
            vrSize = 0;
            if (!_allocation.Frame.HasVarArgsPointer || _function.Symbol?.FunctionType?.IsVariadic != true)
                return;

            var cursor = ComputeNamedArgumentCursor();
            var integerRegisters = TargetRegisterInfo.IntegerArgumentRegisters(_owner._target);
            if (UsesAapcs64VaList)
            {
                gpSize = checked(integerRegisters.Length * 8);
                vrSize = checked(TargetRegisterInfo.VectorArgumentRegisters(_owner._target).Length * 16);
                return;
            }

            gpSize = checked(Math.Max(0, integerRegisters.Length - cursor.Integer) * _owner._target.PointerSize);
        }

        private AbiCursor ComputeNamedArgumentCursor()
        {
            var cursor = new AbiCursor();
            if (_allocation.Frame.HasHiddenReturnBuffer)
                _ = CAbi.AssignHiddenReturnBufferLocation(_owner._target, ref cursor, _owner._allocationOptions.StackArgumentSlotSize);

            var functionType = _function.Symbol?.FunctionType;
            if (functionType is null)
                return cursor;

            foreach (var parameter in functionType.Parameters)
            {
                var value = CAbi.ClassifyValue(
                    _owner._target,
                    parameter.Type,
                    isReturn: false,
                    isVariadicUnnamedArgument: false,
                    isVariadicFunction: functionType.IsVariadic);
                _ = CAbi.AssignArgumentLocation(value, ref cursor, _owner._allocationOptions.StackArgumentSlotSize);
            }
            return cursor;
        }

        private void SaveIncomingVarArgs()
        {
            if (!_allocation.Frame.HasVarArgsPointer || _function.Symbol?.FunctionType?.IsVariadic != true)
                return;

            var cursor = ComputeNamedArgumentCursor();
            var integerRegisters = TargetRegisterInfo.IntegerArgumentRegisters(_owner._target);
            if (_varArgsGpSaveAreaOffset >= 0)
            {
                var firstRegister = UsesAapcs64VaList ? 0 : cursor.Integer;
                for (var register = firstRegister; register < integerRegisters.Length; register++)
                {
                    StoreRegister(
                        integerRegisters[register],
                        checked(_varArgsGpSaveAreaOffset + (register - firstRegister) * _owner._target.PointerSize),
                        _owner._target.PointerSize);
                }
            }

            if (UsesAapcs64VaList && _varArgsVrSaveAreaOffset >= 0)
            {
                var vectorRegisters = TargetRegisterInfo.VectorArgumentRegisters(_owner._target);
                for (var register = 0; register < vectorRegisters.Length; register++)
                {
                    var armRegister = (ArmRegister)((int)ArmRegister.V0 + ((int)vectorRegisters[register] - (int)MachineRegister.V0));
                    EmitMemoryStore(
                        armRegister,
                        FrameBaseArm,
                        checked(_varArgsVrSaveAreaOffset + register * 16),
                        16);
                }
            }

            if (UsesAapcs64VaList)
                return;

            if (_varArgsGpSaveAreaOffset >= 0)
                AddImmediate(Scratch0, FrameBase, _varArgsGpSaveAreaOffset);
            else
                AddImmediate(Scratch0, FrameBase, IncomingStackOffset(cursor.Stack * _owner._allocationOptions.StackArgumentSlotSize));
            StoreRegister(Scratch0, _allocation.Frame.VarArgsPointerOffset, _owner._target.PointerSize);
        }

        public void EmitBlocks()
        {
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
                _owner._text.DefineLabel(LabelOf(block));
                if (_owner._labelAddressBlocks.TryGetValue(block, out List<string>? addressLabels))
                {
                    foreach (string addressLabel in addressLabels)
                        _owner._text.DefineLabel(addressLabel);
                }
                foreach (var instruction in block.Instructions)
                {
                    EmitInstruction(instruction);
                    _currentInstructionPosition += 2;
                }
            }
            _fallthroughBlock = null;
            EmitSharedEpilogue();
        }

        public void EmitTrap()
            => Emit(ArmInstruction.Unary(_owner._machineTarget.Is64Bit ? ArmInstrKind.Brk : ArmInstrKind.Bkpt, ArmOperand.ImmediateOperand(0)));

        private void SaveIncomingHiddenReturnBuffer()
        {
            var returnType = _function.Symbol?.FunctionType?.ReturnType;
            if (!returnType.HasValue || !CAbi.RequiresHiddenReturnBuffer(_owner._target, returnType.Value) || !_allocation.Frame.HasHiddenReturnBuffer)
                return;

            var cursor = new AbiCursor();
            var location = CAbi.AssignHiddenReturnBufferLocation(_owner._target, ref cursor, _owner._allocationOptions.StackArgumentSlotSize);
            if (location.Kind == AbiLocationKind.Register)
            {
                StoreRegister(location.Register, _allocation.Frame.HiddenReturnBufferOffset, _owner._target.PointerSize);
                return;
            }

            if (location.Kind == AbiLocationKind.Stack)
            {
                LoadFromMemory(Scratch0, IncomingStackOffset(
                    location.StackByteOffset(_owner._allocationOptions.StackArgumentSlotSize)), _owner._target.PointerSize, false);
                StoreRegister(Scratch0, _allocation.Frame.HiddenReturnBufferOffset, _owner._target.PointerSize);
            }
        }

        private void EmitInstruction(LirInstruction instruction)
        {
            if (TryEmitWideScalar(instruction))
                return;

            switch (instruction.Kind)
            {
                case LirInstructionKind.Nop:
                    Emit(ArmInstruction.Nop());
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
                case LirInstructionKind.StackAllocate:
                    {
                        var size = _owner._target.PointerSize;
                        var bytes = LoadOperand(instruction.Operands[0], Scratch0);
                        _owner.EmitAddImmediate(ToArm(Scratch0), ToArm(bytes), 15, size);
                        LoadImmediate(Scratch1, -16, size);
                        Emit(ArmInstruction.Ternary(ArmInstrKind.And, Reg(ToArm(Scratch0), size), Reg(ToArm(Scratch0), size), Reg(ToArm(Scratch1), size)));
                        MoveStackPointer(ToArm(Scratch1), StackPointerArm);
                        Emit(ArmInstruction.Ternary(ArmInstrKind.Sub, Reg(ToArm(Scratch1), size), Reg(ToArm(Scratch1), size), Reg(ToArm(Scratch0), size)));
                        MoveStackPointer(StackPointerArm, ToArm(Scratch1));

                        var destination = GetWritableRegister(instruction.Result!, Scratch0);
                        MoveStackPointer(ToArm(destination), StackPointerArm);
                        _owner.EmitAddImmediate(ToArm(destination), ToArm(destination), _allocation.Frame.OutgoingArgumentAreaSize, size);
                        InvalidateIntegerRepresentation(destination);
                        StoreWritableRegisterIfSpilled(instruction.Result!, destination);
                        break;
                    }
                case LirInstructionKind.StackSave:
                    {
                        var destination = GetWritableRegister(instruction.Result!, Scratch0);
                        MoveStackPointer(ToArm(destination), StackPointerArm);
                        InvalidateIntegerRepresentation(destination);
                        StoreWritableRegisterIfSpilled(instruction.Result!, destination);
                        break;
                    }
                case LirInstructionKind.StackRestore:
                    MoveStackPointer(StackPointerArm, ToArm(LoadOperand(instruction.Operands[0], Scratch0)));
                    break;
                case LirInstructionKind.VaArg:
                    EmitVaArg(instruction);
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
                case LirInstructionKind.Switch:
                    EmitSwitch(instruction);
                    break;
                case LirInstructionKind.IndirectJump:
                    Emit(ArmInstruction.Unary(_owner._machineTarget.Is64Bit ? ArmInstrKind.Br : ArmInstrKind.Bx,
                        Reg(ToArm(LoadOperand(instruction.Operands[0], Scratch0)), _owner._target.PointerSize)));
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
                    throw Unsupported(instruction, "Unsupported LIR instruction kind.");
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
            var outputFinalizers = new List<Action>();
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
                    formatted = new InlineAsmFormattedOperand(output.Name, modifier => FormatArmAsmMemoryOperand(operand));
                }
                else
                {
                    if (copyIndex >= instruction.ParallelCopies.Length)
                        throw Unsupported(instruction, "Inline assembly output register is missing from LIR.");
                    var destination = instruction.ParallelCopies[copyIndex++].Destination;
                    formatted = CreateArmAsmOutputOperand(output, destination, AssignedArmAsmRegister(assigned.Outputs, index), instruction, outputFinalizers);
                }

                AddAsmOperand(operands, namedOperands, formatted);
            }

            for (var index = 0; index < asmStatement.Inputs.Length; index++)
            {
                if (operandIndex >= instruction.Operands.Length)
                    throw Unsupported(instruction, "Inline assembly input operand is missing from LIR.");

                var operand = instruction.Operands[operandIndex++];
                InlineAsmFormattedOperand formatted = CreateArmAsmInputOperand(asmStatement.Inputs[index], operand, AssignedArmAsmRegister(assigned.Inputs, index), instruction);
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

            var expanded = InlineAsmTemplateExpander.Expand(
                asmStatement.Text,
                operands,
                namedOperands,
                labels,
                namedLabels,
                _owner.CreateLocalLabel(_functionLabel + "_asm_id"));
            EmitInlineAssemblyText(instruction, expanded);

            foreach (var finalize in outputFinalizers)
                finalize();

            if (asmStatement.IsGoto && instruction.Target is not null && !IsFallthroughTarget(instruction.Target))
                EmitJump(LabelOf(instruction.Target));
        }

        private static void AddAsmOperand(
            List<InlineAsmFormattedOperand> operands,
            Dictionary<string, int> namedOperands,
            InlineAsmFormattedOperand operand)
        {
            if (operand.Name is not null && !namedOperands.ContainsKey(operand.Name))
                namedOperands.Add(operand.Name, operands.Count);
            operands.Add(operand);
        }

        private static MachineRegister AssignedArmAsmRegister(ImmutableArray<MachineRegister> registers, int index)
            => index < registers.Length ? registers[index] : MachineRegister.Invalid;

        private InlineAsmFormattedOperand CreateArmAsmOutputOperand(
            GimpleAsmOperand operand,
            LirVirtualRegister destination,
            MachineRegister register,
            LirInstruction instruction,
            List<Action> finalizers)
        {
            RequireScalar(destination.Type, instruction);
            var fixedRegister = TryGetArmConstraintRegister(operand.Constraint, destination.Type);
            if (fixedRegister.HasValue)
            {
                if (operand.IsReadWrite)
                    LoadOperandIntoAs(LirOperand.ForRegister(destination), fixedRegister.Value, destination.Type, instruction);
                finalizers.Add(() => StoreArmAsmOutput(destination, fixedRegister.Value));
                return new InlineAsmFormattedOperand(
                    operand.Name,
                    modifier => FormatArmAsmRegister(fixedRegister.Value, destination.Type, modifier));
            }

            RequireAssignedArmAsmRegister(operand, register, instruction);
            if (operand.IsReadWrite)
                LoadOperandIntoAs(LirOperand.ForRegister(destination), register, destination.Type, instruction);
            finalizers.Add(() => StoreArmAsmOutput(destination, register));
            return new InlineAsmFormattedOperand(
                operand.Name,
                modifier => FormatArmAsmRegister(register, destination.Type, modifier));
        }

        private void RequireAssignedArmAsmRegister(GimpleAsmOperand operand, MachineRegister register, LirInstruction instruction)
        {
            if (InlineAsmConstraints.HasExplicitRegister(operand.Constraint))
                throw Unsupported(instruction, $"Invalid or unsupported explicit register constraint '{operand.Constraint}'.");
            if (register == MachineRegister.Invalid)
                throw Unsupported(instruction, $"Cannot satisfy inline assembly constraint '{operand.Constraint}'.");
        }

        private InlineAsmFormattedOperand CreateArmAsmInputOperand(
            GimpleAsmOperand operand,
            LirOperand value,
            MachineRegister register,
            LirInstruction instruction)
        {
            RequireScalar(value.Type, instruction);
            var storage = InlineAsmConstraints.PreferredStorage(operand.Constraint, value.Type);
            if (storage == InlineAsmOperandStorage.Memory)
                return new InlineAsmFormattedOperand(operand.Name, modifier => FormatArmAsmMemoryOperand(value));
            if (storage == InlineAsmOperandStorage.Immediate)
                return new InlineAsmFormattedOperand(operand.Name, modifier => FormatArmAsmImmediate(value));

            var fixedRegister = TryGetArmConstraintRegister(operand.Constraint, value.Type);
            if (fixedRegister.HasValue)
            {
                LoadOperandIntoAs(value, fixedRegister.Value, value.Type, instruction);
                return new InlineAsmFormattedOperand(
                    operand.Name,
                    modifier => FormatArmAsmRegister(fixedRegister.Value, value.Type, modifier));
            }

            RequireAssignedArmAsmRegister(operand, register, instruction);
            LoadOperandIntoAs(value, register, value.Type, instruction);
            return new InlineAsmFormattedOperand(
                operand.Name,
                modifier => FormatArmAsmRegister(register, value.Type, modifier));
        }

        private void StoreArmAsmOutput(LirVirtualRegister destination, MachineRegister source)
        {
            var writable = GetWritableRegister(destination, source);
            if (writable != source)
                MoveRegister(writable, source, RegisterSize(destination.Type));
            if (!IsFloatType(destination.Type))
                NormalizeIntegerRegister(writable, destination.Type);
            StoreWritableRegisterIfSpilled(destination, writable);
        }

        private MachineRegister? TryGetArmConstraintRegister(string constraint, QualifiedType type)
        {
            var explicitRegister = InlineAsmConstraints.ExplicitRegisterName(constraint);
            if (explicitRegister is null)
                return null;

            var registerClass = CAbi.PreferredLirRegisterClass(_owner._target, type);
            return TargetRegisterInfo.TryParseExplicitRegister(_owner._target, explicitRegister, registerClass, out var register)
                ? register
                : null;
        }

        private string FormatArmAsmRegister(MachineRegister register, QualifiedType type, char? modifier)
        {
            var size = RegisterSize(type);
            if (_owner._machineTarget.Is64Bit)
            {
                if (modifier is 'w' or 'W')
                    size = 4;
                else if (modifier is 'x' or 'X')
                    size = 8;
            }
            return ArmRegisters.Format(ToArmRegister(register), size, _owner._machineTarget);
        }

        private string FormatArmAsmMemoryOperand(LirOperand operand)
        {
            if (operand.Kind == LirOperandKind.Address && operand.Address is not null)
            {
                var address = BuildAddress(operand.Address, Scratch0, Scratch1);
                var register = ArmRegisters.Format(ToArm(address.BaseRegister), _owner._target.PointerSize, _owner._machineTarget);
                return address.Offset == 0
                    ? $"[{register}]"
                    : $"[{register}, #{address.Offset.ToString(CultureInfo.InvariantCulture)}]";
            }

            var pointer = LoadOperand(operand, Scratch0);
            return $"[{ArmRegisters.Format(ToArm(pointer), _owner._target.PointerSize, _owner._machineTarget)}]";
        }

        private string FormatArmAsmImmediate(LirOperand operand)
        {
            return operand.Kind switch
            {
                LirOperandKind.Immediate => ConvertIntegerConstant(operand.Immediate).ToString(CultureInfo.InvariantCulture),
                LirOperandKind.Symbol when operand.Symbol is not null => _owner.GetSymbolLabel(operand.Symbol),
                _ => ArmRegisters.Format(ToArm(LoadOperand(operand, Scratch1)), _owner._target.PointerSize, _owner._machineTarget),
            };
        }

        private void EmitInlineAssemblyText(LirInstruction instruction, string text)
        {
            try
            {
                _owner._text.EmitAssembly(text, _owner.CreateLocalLabel(_functionLabel + "_asm"), _owner._machineTarget);
                ClearIntegerRepresentationFacts();
            }
            catch (Exception ex) when (ex is FormatException or ArgumentException or InvalidOperationException or NotSupportedException)
            {
                throw Unsupported(instruction, $"Invalid ARM inline assembly: {ex.Message}");
            }
        }

        private void EmitVaStart(LirInstruction instruction)
        {
            if (UsesAapcs64VaList)
            {
                EmitAapcs64VaStart(instruction);
                return;
            }

            if (instruction.Operands.Length == 1)
            {
                var ap = LoadOperand(instruction.Operands[0], Scratch0);
                if (_allocation.Frame.HasVarArgsPointer)
                    LoadFromMemory(Scratch1, _allocation.Frame.VarArgsPointerOffset, _owner._target.PointerSize, false);
                else
                    LoadImmediate(Scratch1, 0, _owner._target.PointerSize);
                StoreToMemory(Scratch1, ap, 0, _owner._target.PointerSize);
                return;
            }

            if (instruction.Result is null)
                return;
            var destination = GetWritableRegister(instruction.Result, Scratch0);
            if (_allocation.Frame.HasVarArgsPointer)
                LoadFromMemory(destination, _allocation.Frame.VarArgsPointerOffset, _owner._target.PointerSize, false);
            else
                LoadImmediate(destination, 0, _owner._target.PointerSize);
            StoreWritableRegisterIfSpilled(instruction.Result, destination);
        }

        private void EmitAapcs64VaStart(LirInstruction instruction)
        {
            if (instruction.Operands.Length != 1)
                throw Unsupported(instruction, "AAPCS64 VaStart expects a va_list pointer.");

            var loadedAp = LoadOperand(instruction.Operands[0], Scratch4);
            if (loadedAp != Scratch4)
                MoveRegister(Scratch4, loadedAp, _owner._target.PointerSize);
            var cursor = ComputeNamedArgumentCursor();

            AddImmediate(
                Scratch0,
                FrameBase,
                IncomingStackOffset(cursor.Stack * _owner._allocationOptions.StackArgumentSlotSize));
            StoreToMemory(Scratch0, Scratch4, 0, 8);

            var gpTopOffset = checked(_varArgsGpSaveAreaOffset + _varArgsGpSaveAreaSize);
            AddImmediate(Scratch0, FrameBase, gpTopOffset);
            StoreToMemory(Scratch0, Scratch4, 8, 8);

            var vrTopOffset = checked(_varArgsVrSaveAreaOffset + _varArgsVrSaveAreaSize);
            AddImmediate(Scratch0, FrameBase, vrTopOffset);
            StoreToMemory(Scratch0, Scratch4, 16, 8);

            LoadImmediate(Scratch0, checked(cursor.Integer * 8 - _varArgsGpSaveAreaSize), 4);
            StoreToMemory(Scratch0, Scratch4, 24, 4);
            LoadImmediate(Scratch0, checked(cursor.Vector * 16 - _varArgsVrSaveAreaSize), 4);
            StoreToMemory(Scratch0, Scratch4, 28, 4);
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
            if (UsesAapcs64VaList)
                EmitAapcs64VaArg(instruction, kind, size, align);
            else
                EmitPointerVaArg(instruction, size, align);
        }

        private void EmitPointerVaArg(LirInstruction instruction, int size, int align)
        {
            var loadedAp = LoadOperand(instruction.Operands[0], Scratch4);
            if (loadedAp != Scratch4)
                MoveRegister(Scratch4, loadedAp, _owner._target.PointerSize);
            bool indirect = CAbi.PassesVariadicByReference(_owner._target, size);
            LoadFromMemory(Scratch1, Scratch4, 0, _owner._target.PointerSize, false);
            AlignPointerRegister(Scratch1, indirect ? 1 : Math.Min(align, CAbi.MaxArgumentAlignment(_owner._target)));
            var destination = GetWritableRegister(instruction.Result!, Scratch0);
            MoveRegister(destination, Scratch1, _owner._target.PointerSize);
            AddImmediate(Scratch1, Scratch1, indirect ? _owner._target.PointerSize : AlignUp(size, _owner._target.PointerSize));
            StoreToMemory(Scratch1, Scratch4, 0, _owner._target.PointerSize);
            if (indirect)
                LoadFromMemory(destination, destination, 0, _owner._target.PointerSize, false);
            StoreWritableRegisterIfSpilled(instruction.Result!, destination);
        }

        private void EmitAapcs64VaArg(LirInstruction instruction, int kind, int size, int align)
        {
            var loadedAp = LoadOperand(instruction.Operands[0], Scratch4);
            if (loadedAp != Scratch4)
                MoveRegister(Scratch4, loadedAp, 8);

            AbiValue value = default;
            bool gathers = instruction.Operands.Length == 5 && instruction.Operands[4].Type.Type is PointerType pointer &&
                CAbi.GathersVariadicAggregate(_owner._target, pointer.PointeeType, out value);
            bool indirect = !gathers && CAbi.PassesVariadicByReference(_owner._target, size);
            if (indirect)
                (kind, size, align) = (0, 8, 8);
            var overflowLabel = _owner.CreateLocalLabel(_functionLabel + "_va_overflow");
            var doneLabel = _owner.CreateLocalLabel(_functionLabel + "_va_done");
            if (gathers)
            {
                EmitAapcs64RegisterVaArg(Scratch4, 16, 28, value.Segments.Length * 16, 16, overflowLabel);
                MachineRegister gathered = LoadOperand(instruction.Operands[4], Scratch2);
                for (int i = 0; i < value.Segments.Length; i++)
                {
                    LoadFromMemory(FpScratch0, Scratch1, i * 16, value.Segments[i].Size, false);
                    StoreToMemory(FpScratch0, gathered, value.Segments[i].Offset, value.Segments[i].Size);
                }
                MoveRegister(Scratch1, gathered, 8);
            }
            else if (kind == 0 && size <= 16)
                EmitAapcs64RegisterVaArg(Scratch4, 8, 24, AlignUp(size, 8), Math.Min(Math.Max(align, 1), 16), overflowLabel);
            else if (kind == 1 && size <= 16)
                EmitAapcs64RegisterVaArg(Scratch4, 16, 28, 16, 16, overflowLabel);
            else
                EmitJump(overflowLabel);

            EmitJump(doneLabel);
            _owner._text.DefineLabel(overflowLabel);
            EmitAapcs64OverflowVaArg(Scratch4, size, align);
            _owner._text.DefineLabel(doneLabel);

            var destination = GetWritableRegister(instruction.Result!, Scratch0);
            if (indirect)
                LoadFromMemory(destination, Scratch1, 0, 8, false);
            else
                MoveRegister(destination, Scratch1, 8);
            StoreWritableRegisterIfSpilled(instruction.Result!, destination);
        }

        private void EmitAapcs64RegisterVaArg(
            MachineRegister ap,
            int topField,
            int offsetField,
            int needed,
            int align,
            string overflowLabel)
        {
            LoadFromMemory(Scratch1, ap, offsetField, 4, false);
            SignExtend32ToPointer(Scratch1);
            Emit(ArmInstruction.Binary(ArmInstrKind.Cmp, Reg(ToArm(Scratch1), 8), ArmOperand.ImmediateOperand(0)));
            EmitConditionalJump(ArmCondition.Ge, overflowLabel);

            LoadFromMemory(Scratch2, ap, topField, 8, false);
            Emit(ArmInstruction.Ternary(
                ArmInstrKind.Add,
                Reg(ToArm(Scratch3), 8),
                Reg(ToArm(Scratch2), 8),
                Reg(ToArm(Scratch1), 8)));
            AlignPointerRegister(Scratch3, align);
            Emit(ArmInstruction.Ternary(
                ArmInstrKind.Sub,
                Reg(ToArm(Scratch1), 8),
                Reg(ToArm(Scratch3), 8),
                Reg(ToArm(Scratch2), 8)));
            AddImmediate(Scratch1, Scratch1, needed);
            // An argument that did not fit used up the registers left over
            StoreToMemory(Scratch1, ap, offsetField, 4);
            Emit(ArmInstruction.Binary(ArmInstrKind.Cmp, Reg(ToArm(Scratch1), 8), ArmOperand.ImmediateOperand(0)));
            EmitConditionalJump(ArmCondition.Gt, overflowLabel);
            MoveRegister(Scratch1, Scratch3, 8);
        }

        private void EmitAapcs64OverflowVaArg(MachineRegister ap, int size, int align)
        {
            LoadFromMemory(Scratch1, ap, 0, 8, false);
            AlignPointerRegister(Scratch1, Math.Min(Math.Max(align, 1), 16));
            MoveRegister(Scratch2, Scratch1, 8);
            AddImmediate(Scratch2, Scratch2, AlignUp(size, 8));
            StoreToMemory(Scratch2, ap, 0, 8);
        }

        private void SignExtend32ToPointer(MachineRegister register)
        {
            if (_owner._machineTarget.Is64Bit)
            {
                Emit(ArmInstruction.Binary(ArmInstrKind.Sxtw, Reg(ToArm(register), 8), Reg(ToArm(register), 4)));
            }
            else
            {
                Emit(ArmInstruction.Ternary(
                    ArmInstrKind.Lsl,
                    Reg(ToArm(register), 8),
                    Reg(ToArm(register), 8),
                    ArmOperand.ImmediateOperand(32)));
                Emit(ArmInstruction.Ternary(
                    ArmInstrKind.Asr,
                    Reg(ToArm(register), 8),
                    Reg(ToArm(register), 8),
                    ArmOperand.ImmediateOperand(32)));
            }
            InvalidateIntegerRepresentation(register);
        }

        private void AlignPointerRegister(MachineRegister register, int alignment)
        {
            if (alignment <= 1)
                return;
            AddImmediate(register, register, alignment - 1);
            LoadImmediate(Scratch0, -alignment, _owner._target.PointerSize);
            Emit(ArmInstruction.Ternary(
                ArmInstrKind.And,
                Reg(ToArm(register), _owner._target.PointerSize),
                Reg(ToArm(register), _owner._target.PointerSize),
                Reg(ToArm(Scratch0), _owner._target.PointerSize)));
            InvalidateIntegerRepresentation(register);
        }

        private void EmitParameter(LirInstruction instruction)
        {
            if (instruction.Result is null)
                return;

            var parameterIndex = FindParameterIndex(instruction.Operator);
            if (parameterIndex < 0)
                throw Unsupported(instruction, "Cannot map parameter to function signature.");

            var functionType = _function.Symbol?.FunctionType ?? throw Unsupported(instruction, "Parameter instruction requires function type.");
            var cursor = new AbiCursor();
            if (_allocation.Frame.HasHiddenReturnBuffer)
                _ = CAbi.AssignHiddenReturnBufferLocation(_owner._target, ref cursor, _owner._allocationOptions.StackArgumentSlotSize);

            for (var i = 0; i < parameterIndex; i++)
            {
                var preceding = CAbi.ClassifyValue(
                    _owner._target,
                    functionType.Parameters[i].Type,
                    false,
                    false,
                    functionType.IsVariadic);
                _ = CAbi.AssignArgumentLocation(preceding, ref cursor, _owner._allocationOptions.StackArgumentSlotSize);
            }

            var type = functionType.Parameters[parameterIndex].Type;
            var value = CAbi.ClassifyValue(_owner._target, type, false, false, functionType.IsVariadic);

            if (instruction.Operands.Length == 1 && instruction.Operands[0].Immediate is int segmentIndex)
            {
                var partType = instruction.Result.Type;
                var partLocation = CAbi.AssignParameterSegmentLocation(value, segmentIndex, ref cursor, _owner._allocationOptions.StackArgumentSlotSize);
                if (IsVfpSlot(partLocation))
                {
                    StoreVfpSlot(partLocation.Register, partLocation.RegisterByteOffset, instruction.Result);
                    return;
                }

                var part = GetWritableRegister(instruction.Result, PreferredScratch(partType, Scratch0, FpScratch0));
                if (partLocation.Kind == AbiLocationKind.Register)
                    MoveRegister(part, partLocation.Register, RegisterSize(partType));
                else if (partLocation.Kind == AbiLocationKind.Stack)
                    LoadFromMemory(part, IncomingStackOffset(partLocation.StackByteOffset(_owner._allocationOptions.StackArgumentSlotSize)), SizeOf(partType), false);
                else
                    throw Unsupported(instruction, "Invalid parameter segment ABI location.");
                if (!IsFloatType(partType))
                    NormalizeIntegerRegister(part, partType);
                StoreWritableRegisterIfSpilled(instruction.Result, part);
                return;
            }

            var placement = CAbi.PlaceArgument(value, ref cursor, _owner._allocationOptions.StackArgumentSlotSize);
            value = placement.Value;
            if (value.PassingKind == AbiPassingKind.Indirect)
            {
                var indirect = placement.Locations[0];
                var home = MaterializeVirtualRegisterStorageAddress(instruction.Result, Scratch0);
                CopyMemory(home, IncomingIndirectArgumentAddress(indirect, Scratch1, instruction), value.Size);
                return;
            }

            if (value.PassingKind == AbiPassingKind.MultiRegister || IsArm32Double(type) && value.PassingKind == AbiPassingKind.Scalar)
            {
                var home = MaterializeVirtualRegisterStorageAddress(instruction.Result, Scratch0);
                for (var i = 0; i < value.Segments.Length; i++)
                {
                    var segment = value.Segments[i];
                    var segmentLocation = placement.Locations[i];
                    var source = segmentLocation.Register;
                    if (segmentLocation.Kind == AbiLocationKind.Stack)
                    {
                        if (IsArm32Double(type) && segment.Size == 8)
                        {
                            AddImmediate(Scratch1, FrameBase, IncomingStackOffset(segmentLocation.StackByteOffset(_owner._allocationOptions.StackArgumentSlotSize)));
                            CopyMemory(home, Scratch1, 8);
                            continue;
                        }
                        source = segment.RegisterClass == AbiRegisterClass.Vector ? FpScratch1 : Scratch1;
                        LoadFromMemory(source, IncomingStackOffset(segmentLocation.StackByteOffset(_owner._allocationOptions.StackArgumentSlotSize)), RawStorageSize(segment.Size), false);
                    }
                    else if (segmentLocation.Kind != AbiLocationKind.Register)
                    {
                        throw Unsupported(instruction, "Invalid aggregate parameter segment location.");
                    }

                    StoreToMemory(source, home, segment.Offset, RawStorageSize(segment.Size),
                        segmentLocation.Kind == AbiLocationKind.Register ? segmentLocation.RegisterByteOffset : 0);
                }
                return;
            }

            if (value.PassingKind == AbiPassingKind.Stack && IsAggregateType(type))
            {
                var stacked = placement.Locations[0];
                var home = MaterializeVirtualRegisterStorageAddress(instruction.Result, Scratch0);
                AddImmediate(Scratch1, FrameBase, IncomingStackOffset(stacked.StackByteOffset(_owner._allocationOptions.StackArgumentSlotSize)));
                CopyMemory(home, Scratch1, value.Size);
                return;
            }

            RequireScalar(instruction.Result.Type, instruction);
            if (value.PassingKind != AbiPassingKind.Scalar || value.Segments.Length != 1 || !IsScalarAbiClass(value.Segments[0].RegisterClass))
                throw Unsupported(instruction, "Unsupported scalar ARM parameter class.");

            var location = placement.Locations[0];
            if (IsVfpSlot(location))
            {
                StoreVfpSlot(location.Register, location.RegisterByteOffset, instruction.Result);
                return;
            }

            var destination = GetWritableRegister(
                instruction.Result,
                PreferredScratch(type, Scratch0, FpScratch0));
            if (location.Kind == AbiLocationKind.Register)
                MoveRegister(destination, location.Register, RegisterSize(type));
            else if (location.Kind == AbiLocationKind.Stack)
                LoadFromMemory(
                    destination,
                    IncomingStackOffset(location.StackByteOffset(_owner._allocationOptions.StackArgumentSlotSize)),
                    SizeOf(type),
                    IsSignedIntegerType(type));
            else
                throw Unsupported(instruction, "Invalid parameter ABI location.");

            if (!IsFloatType(type))
                NormalizeIntegerRegister(destination, type);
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

        private void EmitVector(LirInstruction instruction)
        {
            VectorType type = instruction.VectorType ?? throw Unsupported(instruction, "Vector operation requires a shape");
            int size = type.ElementSize;
            ArmOperand Packed(MachineRegister register, int elementSize = 0)
                => ArmOperand.Vector(ToArmRegister(register), elementSize == 0 ? size : elementSize, 16);
            if (instruction.VectorOperation == VectorOperation.Store)
            {
                var address = LoadOperand(instruction.Operands[0], Scratch0);
                var source = LoadOperand(instruction.Operands[1], FpScratch0);
                if (type.PayloadSize < 4)
                {
                    Emit(ArmInstruction.Binary(ArmInstrKind.Umov, Reg(ToArm(Scratch1), 4), ArmOperand.VectorElement(ToArmRegister(source), type.PayloadSize, 0)));
                    StoreToMemory(Scratch1, address, 0, type.PayloadSize);
                }
                else
                    StoreToMemory(source, address, 0, type.PayloadSize);
                return;
            }
            LirVirtualRegister result = instruction.Result ?? throw Unsupported(instruction, "Vector operation requires a result");
            if (instruction.VectorOperation == VectorOperation.Reduce)
            {
                var source = LoadOperand(instruction.Operands[0], FpScratch0);
                var seed = LoadOperand(instruction.Operands[1], Scratch1);
                var destination = GetWritableRegister(result, Scratch0);
                MoveRegister(destination, seed, RegisterSize(result.Type));
                if (instruction.TreeCode == GimpleTreeCode.PlusExpr && type.PayloadSize == 16)
                {
                    if (size < 8)
                        Emit(ArmInstruction.Binary(ArmInstrKind.Addv, Reg(ToArmRegister(FpScratch1), size), Packed(source)));
                    else
                        Emit(ArmInstruction.Binary(ArmInstrKind.Addp, Reg(ToArmRegister(FpScratch1), 8), Packed(source)));
                    Emit(ArmInstruction.Binary(ArmInstrKind.Umov, Reg(ToArm(Scratch1), size == 8 ? 8 : 4),
                        ArmOperand.VectorElement(ToArmRegister(FpScratch1), size, 0)));
                    Emit(ArmInstruction.Ternary(ArmInstrKind.Add, Reg(ToArm(destination), RegisterSize(result.Type)),
                        Reg(ToArm(destination), RegisterSize(result.Type)), Reg(ToArm(Scratch1), RegisterSize(result.Type))));
                }
                else
                {
                    ArmInstrKind opcode = instruction.TreeCode switch
                    {
                        GimpleTreeCode.PlusExpr => ArmInstrKind.Add,
                        GimpleTreeCode.BitAndExpr => ArmInstrKind.And,
                        GimpleTreeCode.BitIorExpr => ArmInstrKind.Orr,
                        GimpleTreeCode.BitXorExpr => ArmInstrKind.Eor,
                        _ => throw Unsupported(instruction, "Unsupported vector reduction"),
                    };
                    for (int lane = 0; lane < type.PayloadSize / size; lane++)
                    {
                        Emit(ArmInstruction.Binary(ArmInstrKind.Umov, Reg(ToArm(Scratch1), size == 8 ? 8 : 4),
                            ArmOperand.VectorElement(ToArmRegister(source), size, lane)));
                        Emit(ArmInstruction.Ternary(opcode, Reg(ToArm(destination), RegisterSize(result.Type)),
                            Reg(ToArm(destination), RegisterSize(result.Type)), Reg(ToArm(Scratch1), RegisterSize(result.Type))));
                    }
                }
                NormalizeIntegerRegister(destination, result.Type);
                StoreWritableRegisterIfSpilled(result, destination);
                return;
            }
            var dst = GetWritableRegister(result, FpScratch2);
            switch (instruction.VectorOperation)
            {
                case VectorOperation.Load:
                    var address = LoadOperand(instruction.Operands[0], Scratch0);
                    LoadVectorPayload(dst, address, type.PayloadSize);
                    break;
                case VectorOperation.Convert:
                    var inputType = (VectorType)instruction.Operands[0].Type.Type;
                    var input = LoadOperand(instruction.Operands[0], FpScratch0);
                    if (inputType.ElementSize == size)
                    {
                        MoveRegister(dst, input, 16);
                        break;
                    }
                    if (inputType.ElementSize < size)
                    {
                        ArmInstrKind extend = (inputType.IsMask || GimpleTypes.IsSigned(inputType.ElementType, _owner._target)) ? ArmInstrKind.Sshll : ArmInstrKind.Ushll;
                        for (int conversionWidth = inputType.ElementSize; conversionWidth < size; conversionWidth *= 2)
                        {
                            Emit(ArmInstruction.Ternary(extend, ArmOperand.Vector(ToArmRegister(dst), conversionWidth * 2, 16),
                                ArmOperand.Vector(ToArmRegister(input), conversionWidth, 8), ArmOperand.ImmediateOperand(0)));
                            input = dst;
                        }
                    }
                    else
                    {
                        for (int conversionWidth = inputType.ElementSize / 2; conversionWidth >= size; conversionWidth /= 2)
                        {
                            Emit(ArmInstruction.Binary(ArmInstrKind.Xtn, ArmOperand.Vector(ToArmRegister(dst), conversionWidth, 8),
                                ArmOperand.Vector(ToArmRegister(input), conversionWidth * 2, 16)));
                            input = dst;
                        }
                    }
                    break;
                case VectorOperation.MaskedLoad:
                    EmitMaskedVectorLoad(instruction, dst, type);
                    break;
                case VectorOperation.Compare:
                    var compareLeft = LoadOperand(instruction.Operands[0], FpScratch0);
                    var compareRight = LoadOperand(instruction.Operands[1], FpScratch1);
                    GimpleTreeCode code = instruction.TreeCode;
                    if (code is GimpleTreeCode.LtExpr or GimpleTreeCode.LeExpr)
                        (compareLeft, compareRight) = (compareRight, compareLeft);
                    bool floatingCompare = GimpleTypes.IsFloating(type.ElementType);
                    bool signed = GimpleTypes.IsSigned(type.ElementType, _owner._target);
                    ArmInstrKind compare = code switch
                    {
                        GimpleTreeCode.EqExpr or GimpleTreeCode.NeExpr => floatingCompare ? ArmInstrKind.Fcmeq : ArmInstrKind.Cmeq,
                        GimpleTreeCode.GtExpr or GimpleTreeCode.LtExpr => floatingCompare ? ArmInstrKind.Fcmgt : signed ? ArmInstrKind.Cmgt : ArmInstrKind.Cmhi,
                        GimpleTreeCode.GeExpr or GimpleTreeCode.LeExpr => floatingCompare ? ArmInstrKind.Fcmge : signed ? ArmInstrKind.Cmge : ArmInstrKind.Cmhs,
                        _ => throw Unsupported(instruction, "Unsupported vector comparison"),
                    };
                    Emit(ArmInstruction.Ternary(compare, Packed(dst), Packed(compareLeft), Packed(compareRight)));
                    if (code == GimpleTreeCode.NeExpr)
                        Emit(ArmInstruction.Binary(ArmInstrKind.Not, Packed(dst, 1), Packed(dst, 1)));
                    break;
                case VectorOperation.Select:
                    MoveRegister(FpScratch0, LoadOperand(instruction.Operands[1], FpScratch0), 16);
                    MoveRegister(FpScratch1, LoadOperand(instruction.Operands[2], FpScratch1), 16);
                    MoveRegister(dst, LoadOperand(instruction.Operands[0], FpScratch2), 16);
                    Emit(ArmInstruction.Ternary(ArmInstrKind.Bsl, Packed(dst, 1), Packed(FpScratch0, 1), Packed(FpScratch1, 1)));
                    break;
                case VectorOperation.Broadcast:
                    bool floating = GimpleTypes.IsFloating(type.ElementType);
                    var scalar = LoadOperand(instruction.Operands[0], floating ? FpScratch0 : Scratch0);
                    Emit(ArmInstruction.Binary(ArmInstrKind.Dup, Packed(dst), floating
                        ? ArmOperand.VectorElement(ToArmRegister(scalar), size, 0)
                        : Reg(ToArm(scalar), size == 8 ? 8 : 4)));
                    break;
                case VectorOperation.Binary:
                    var left = LoadOperand(instruction.Operands[0], FpScratch0);
                    var right = LoadOperand(instruction.Operands[1], FpScratch1);
                    bool fp = GimpleTypes.IsFloating(type.ElementType);
                    ArmInstrKind opcode = instruction.TreeCode switch
                    {
                        GimpleTreeCode.PlusExpr => fp ? ArmInstrKind.Fadd : ArmInstrKind.Add,
                        GimpleTreeCode.MinusExpr => fp ? ArmInstrKind.Fsub : ArmInstrKind.Sub,
                        GimpleTreeCode.MultExpr => fp ? ArmInstrKind.Fmul : ArmInstrKind.Mul,
                        GimpleTreeCode.BitAndExpr => ArmInstrKind.And,
                        GimpleTreeCode.BitIorExpr => ArmInstrKind.Orr,
                        GimpleTreeCode.BitXorExpr => ArmInstrKind.Eor,
                        _ => throw Unsupported(instruction, "Unsupported vector arithmetic"),
                    };
                    int width = instruction.TreeCode is GimpleTreeCode.BitAndExpr or GimpleTreeCode.BitIorExpr or GimpleTreeCode.BitXorExpr ? 1 : size;
                    Emit(ArmInstruction.Ternary(opcode, Packed(dst, width), Packed(left, width), Packed(right, width)));
                    break;
                case VectorOperation.MultiplyAdd:
                    var multiplicand = LoadOperand(instruction.Operands[0], FpScratch0);
                    var multiplier = LoadOperand(instruction.Operands[1], FpScratch1);
                    var addend = LoadOperand(instruction.Operands[2], FpScratch2);
                    MachineRegister sum = dst != addend && (dst == multiplicand || dst == multiplier) ? FpScratch2 : dst;
                    if (instruction.TreeCode is GimpleTreeCode.FmsExpr or GimpleTreeCode.FnmsExpr)
                    {
                        // The addend is negated in place, so a factor in the same register would change with it
                        if (sum == multiplicand || sum == multiplier)
                            sum = FpScratch2;
                        Emit(ArmInstruction.Binary(ArmInstrKind.Fneg, Packed(sum), Packed(addend)));
                    }
                    else
                        MoveRegister(sum, addend, 16);
                    Emit(ArmInstruction.Ternary(instruction.TreeCode is GimpleTreeCode.FnmaExpr or GimpleTreeCode.FnmsExpr ? ArmInstrKind.Fmls : ArmInstrKind.Fmla,
                        Packed(sum), Packed(multiplicand), Packed(multiplier)));
                    MoveRegister(dst, sum, 16);
                    break;
                case VectorOperation.Unary:
                    var source = LoadOperand(instruction.Operands[0], FpScratch0);
                    int element = instruction.TreeCode == GimpleTreeCode.BitNotExpr ? 1 : size;
                    Emit(ArmInstruction.Binary(instruction.TreeCode == GimpleTreeCode.BitNotExpr ? ArmInstrKind.Not : ArmInstrKind.Neg,
                        Packed(dst, element), Packed(source, element)));
                    break;
                default:
                    throw Unsupported(instruction, "Unsupported fixed-width vector operation");
            }
            StoreWritableRegisterIfSpilled(result, dst);
        }

        private void LoadVectorPayload(MachineRegister destination, MachineRegister address, int size)
        {
            if (size >= 4)
                LoadFromMemory(destination, address, 0, size, false);
            else
            {
                LoadFromMemory(Scratch1, address, 0, size, false);
                Emit(ArmInstruction.Binary(ArmInstrKind.Ins, ArmOperand.VectorElement(ToArmRegister(destination), size, 0), Reg(ToArm(Scratch1), 4)));
            }
        }

        private void EmitMaskedVectorLoad(LirInstruction instruction, MachineRegister destination, VectorType type)
        {
            int size = type.ElementSize;
            var address = LoadOperand(instruction.Operands[0], Scratch0);
            MoveRegister(FpScratch0, LoadOperand(instruction.Operands[1], FpScratch0), 16);
            ArmOperand packed = ArmOperand.Vector(ToArmRegister(destination), 1, 16);
            string mixed = _owner.CreateLocalLabel(_functionLabel + "_masked_load");
            string done = _owner.CreateLocalLabel(_functionLabel + "_masked_done");
            Emit(ArmInstruction.Binary(ArmInstrKind.Uminv, Reg(ToArmRegister(FpScratch1), 1), ArmOperand.Vector(ToArmRegister(FpScratch0), 1, 16)));
            Emit(ArmInstruction.Binary(ArmInstrKind.Umov, Reg(ToArm(Scratch1), 4), ArmOperand.VectorElement(ToArmRegister(FpScratch1), 1, 0)));
            Emit(ArmInstruction.Binary(ArmInstrKind.Cbz, Reg(ToArm(Scratch1), 4), ArmOperand.SymbolOperand(mixed, ArmRelocationKind.CompareBranch)));
            LoadVectorPayload(destination, address, type.PayloadSize);
            EmitJump(done);
            _owner._text.DefineLabel(mixed);
            Emit(ArmInstruction.Ternary(ArmInstrKind.Eor, packed, packed, packed));
            // NEON has no fault-suppressing packed load, guard each lane before touching its address
            for (int lane = 0; lane < type.PayloadSize / size; lane++)
            {
                string skip = _owner.CreateLocalLabel(_functionLabel + "_masked_skip");
                Emit(ArmInstruction.Binary(ArmInstrKind.Umov, Reg(ToArm(Scratch1), size == 8 ? 8 : 4),
                    ArmOperand.VectorElement(ToArmRegister(FpScratch0), size, lane)));
                Emit(ArmInstruction.Binary(ArmInstrKind.Cbz, Reg(ToArm(Scratch1), size == 8 ? 8 : 4), ArmOperand.SymbolOperand(skip, ArmRelocationKind.CompareBranch)));
                LoadFromMemory(Scratch1, address, lane * size, size, false);
                Emit(ArmInstruction.Binary(ArmInstrKind.Ins, ArmOperand.VectorElement(ToArmRegister(destination), size, lane), Reg(ToArm(Scratch1), size == 8 ? 8 : 4)));
                _owner._text.DefineLabel(skip);
            }
            _owner._text.DefineLabel(done);
        }

        private void EmitCopyLike(LirInstruction instruction)
        {
            if (instruction.Result is null)
                return;
            if (instruction.Operands.Length == 0)
                throw Unsupported(instruction, "Copy-like instruction has no source operand.");

            if (IsAggregateType(instruction.Result.Type))
            {
                EmitAggregateCopy(instruction.Result, instruction.Operands[0], instruction);
                return;
            }

            RequireScalar(instruction.Result.Type, instruction);
            RequireScalar(instruction.Operands[0].Type, instruction);

            var copyAllocation = _allocation[instruction.Result];
            if (copyAllocation.IsSpilled &&
                TryStoreZeroToStack(
                    instruction.Operands[0],
                    instruction.Result.Type,
                    copyAllocation.StackOffset,
                    Math.Min(RegisterSize(instruction.Result.Type), SizeOf(instruction.Result.Type))))
                return;

            var destination = GetWritableRegister(
                instruction.Result,
                PreferredScratch(instruction.Result.Type, Scratch0, FpScratch0));
            LoadOperandIntoAs(instruction.Operands[0], destination, instruction.Result.Type, instruction);
            StoreWritableRegisterIfSpilled(instruction.Result, destination);
        }

        private void EmitConvert(LirInstruction instruction)
        {
            if (instruction.Result is null || instruction.Operands.Length == 0)
                return;
            RequireScalar(instruction.Result.Type, instruction);
            RequireScalar(instruction.Operands[0].Type, instruction);
            if (TryEmitBitcast(instruction))
                return;

            var destination = GetWritableRegister(
                instruction.Result,
                PreferredScratch(instruction.Result.Type, Scratch0, FpScratch0));
            if (instruction.Result.Type.Type is BuiltinType builtin && builtin.BuiltinKind == BuiltinTypeKind.Bool)
            {
                if (IsFloatType(instruction.Operands[0].Type))
                {
                    var source = LoadOperand(instruction.Operands[0], FpScratch0);
                    LoadFloatingImmediate(FpScratch1, 0.0, instruction.Operands[0].Type);
                    EmitFloatingComparisonResult(destination, source, FpScratch1, ArmCondition.Ne, RegisterSize(instruction.Operands[0].Type));
                }
                else
                {
                    var source = LoadOperand(instruction.Operands[0], destination == Scratch0 ? Scratch1 : Scratch0);
                    EmitBooleanFromRegister(destination, source, RegisterSize(instruction.Operands[0].Type));
                }
            }
            else
            {
                LoadOperandIntoAs(instruction.Operands[0], destination, instruction.Result.Type, instruction);
            }
            StoreWritableRegisterIfSpilled(instruction.Result, destination);
        }

        private void EmitZero(LirInstruction instruction)
        {
            if (instruction.Result is null)
                return;
            RequireScalar(instruction.Result.Type, instruction);
            var destination = GetWritableRegister(
                instruction.Result,
                PreferredScratch(instruction.Result.Type, Scratch0, FpScratch0));
            if (UsesFloatingRegisters(instruction.Result.Type))
                LoadFloatingImmediate(destination, 0.0, instruction.Result.Type);
            else
                LoadImmediate(destination, 0, RegisterSize(instruction.Result.Type));
            StoreWritableRegisterIfSpilled(instruction.Result, destination);
        }

        private void EmitUnary(LirInstruction instruction)
        {
            if (instruction.Result is null || instruction.Operands.Length == 0)
                throw Unsupported(instruction, "Unary instruction is incomplete.");
            RequireScalar(instruction.Result.Type, instruction);
            RequireScalar(instruction.Operands[0].Type, instruction);

            if (IsFloatType(instruction.Operands[0].Type))
            {
                EmitFloatingUnary(instruction);
                return;
            }

            var size = RegisterSize(instruction.Result.Type);
            var destination = GetWritableRegister(instruction.Result, Scratch0);
            var source = LoadOperandAtWidth(instruction.Operands[0], Scratch1, size);
            if (instruction.Operator != "+")
                InvalidateIntegerRepresentation(destination);
            switch (instruction.Operator)
            {
                case "+":
                    MoveRegister(destination, source, size);
                    break;
                case "-":
                    if (_owner._machineTarget.Is64Bit)
                    {
                        Emit(ArmInstruction.Ternary(ArmInstrKind.Sub, Reg(ToArm(destination), size), Reg(ArmRegister.Xzr, size), Reg(ToArm(source), size)));
                        break;
                    }
                    LoadImmediate(Scratch2, 0, size);
                    Emit(ArmInstruction.Ternary(ArmInstrKind.Sub, Reg(ToArm(destination), size), Reg(ToArm(Scratch2), size), Reg(ToArm(source), size)));
                    break;
                case "~":
                    Emit(ArmInstruction.Binary(ArmInstrKind.Mvn, Reg(ToArm(destination), size), Reg(ToArm(source), size)));
                    break;
                case "!":
                    EmitComparisonResult(destination, source, Scratch2, ArmCondition.Eq, RegisterSize(instruction.Operands[0].Type), rightIsZero: true);
                    break;
                default:
                    throw Unsupported(instruction, $"Unsupported unary operator '{instruction.Operator}'.");
            }

            RecordIntegerRegisterWrite(destination, size);
            NormalizeIntegerRegister(destination, instruction.Result.Type);
            StoreWritableRegisterIfSpilled(instruction.Result, destination);
        }

        private void EmitBinary(LirInstruction instruction)
        {
            if (instruction.Result is null || instruction.Operands.Length != 2)
                throw Unsupported(instruction, "Binary instruction is incomplete.");
            RequireScalar(instruction.Result.Type, instruction);
            RequireScalar(instruction.Operands[0].Type, instruction);
            RequireScalar(instruction.Operands[1].Type, instruction);

            if (IsFloatType(instruction.Operands[0].Type) || IsFloatType(instruction.Operands[1].Type))
            {
                EmitFloatingBinary(instruction);
                return;
            }

            if (TryEmitPointerBinary(instruction))
                return;

            var size = Math.Max(RegisterSize(instruction.Operands[0].Type), RegisterSize(instruction.Operands[1].Type));
            var destination = GetWritableRegister(instruction.Result, Scratch0);
            if (!TryEmitIntegerBinaryImmediate(instruction, destination, size))
            {
                // AArch64 data processing is three-address, so staging the operands in scratch only adds moves
                var left = LoadOperandAtWidth(instruction.Operands[0], Scratch1, size);
                var right = LoadOperandAtWidth(instruction.Operands[1], Scratch2, size);
                InvalidateIntegerRepresentation(destination);
                EmitIntegerBinaryRegisters(instruction, destination, left, right, size);
            }

            RecordIntegerRegisterWrite(destination, size);
            NormalizeIntegerRegister(destination, instruction.Result.Type);
            StoreWritableRegisterIfSpilled(instruction.Result, destination);
        }

        private void EmitIntegerBinaryRegisters(
            LirInstruction instruction,
            MachineRegister destination,
            MachineRegister left,
            MachineRegister right,
            int size)
        {
            switch (instruction.Operator)
            {
                case "+":
                    Emit(ArmInstruction.Ternary(ArmInstrKind.Add, Reg(ToArm(destination), size), Reg(ToArm(left), size), Reg(ToArm(right), size)));
                    break;
                case "-":
                    Emit(ArmInstruction.Ternary(ArmInstrKind.Sub, Reg(ToArm(destination), size), Reg(ToArm(left), size), Reg(ToArm(right), size)));
                    break;
                case "*":
                    Emit(ArmInstruction.Ternary(ArmInstrKind.Mul, Reg(ToArm(destination), size), Reg(ToArm(left), size), Reg(ToArm(right), size)));
                    break;
                case "h*":
                    Emit(ArmInstruction.Ternary(
                        IsSignedIntegerType(instruction.Operands[0].Type) ? ArmInstrKind.Smulh : ArmInstrKind.Umulh,
                        Reg(ToArm(destination), size),
                        Reg(ToArm(left), size),
                        Reg(ToArm(right), size)));
                    break;
                case "/":
                    Emit(ArmInstruction.Ternary(
                        IsSignedIntegerType(instruction.Operands[0].Type) ? ArmInstrKind.Sdiv : ArmInstrKind.Udiv,
                        Reg(ToArm(destination), size),
                        Reg(ToArm(left), size),
                        Reg(ToArm(right), size)));
                    break;
                case "%":
                    Emit(ArmInstruction.Ternary(
                        IsSignedIntegerType(instruction.Operands[0].Type) ? ArmInstrKind.Sdiv : ArmInstrKind.Udiv,
                        Reg(ToArm(Scratch3), size),
                        Reg(ToArm(left), size),
                        Reg(ToArm(right), size)));
                    Emit(ArmInstruction.Quaternary(_owner._machineTarget.Is64Bit ? ArmInstrKind.Msub : ArmInstrKind.Mls,
                        Reg(ToArm(destination), size),
                        Reg(ToArm(Scratch3), size),
                        Reg(ToArm(right), size),
                        Reg(ToArm(left), size)));
                    break;
                case "&":
                    Emit(ArmInstruction.Ternary(ArmInstrKind.And, Reg(ToArm(destination), size), Reg(ToArm(left), size), Reg(ToArm(right), size)));
                    break;
                case "|":
                    Emit(ArmInstruction.Ternary(ArmInstrKind.Orr, Reg(ToArm(destination), size), Reg(ToArm(left), size), Reg(ToArm(right), size)));
                    break;
                case "^":
                    Emit(ArmInstruction.Ternary(ArmInstrKind.Eor, Reg(ToArm(destination), size), Reg(ToArm(left), size), Reg(ToArm(right), size)));
                    break;
                case "<<":
                    Emit(ArmInstruction.Ternary(ArmInstrKind.Lsl, Reg(ToArm(destination), size), Reg(ToArm(left), size), Reg(ToArm(right), size)));
                    break;
                case ">>":
                    Emit(ArmInstruction.Ternary(
                        IsSignedIntegerType(instruction.Operands[0].Type) ? ArmInstrKind.Asr : ArmInstrKind.Lsr,
                        Reg(ToArm(destination), size),
                        Reg(ToArm(left), size),
                        Reg(ToArm(right), size)));
                    break;
                case "rotr":
                    Emit(ArmInstruction.Ternary(ArmInstrKind.Ror, Reg(ToArm(destination), size), Reg(ToArm(left), size), Reg(ToArm(right), size)));
                    break;
                case "==":
                case "!=":
                case "<":
                case "<=":
                case ">":
                case ">=":
                    EmitComparisonResult(
                        destination,
                        left,
                        right,
                        SelectCondition(instruction.Operator, IsSignedIntegerType(instruction.Operands[0].Type)),
                        size,
                        rightIsZero: false);
                    break;
                case "&&":
                    EmitBooleanFromRegister(Scratch3, left, RegisterSize(instruction.Operands[0].Type));
                    EmitBooleanFromRegister(Scratch4, right, RegisterSize(instruction.Operands[1].Type));
                    Emit(ArmInstruction.Ternary(ArmInstrKind.And, Reg(ToArm(destination), size), Reg(ToArm(Scratch3), size), Reg(ToArm(Scratch4), size)));
                    SetIntegerRepresentation(destination, IntegerRepresentationFact.ZeroExtended(1));
                    break;
                case "||":
                    Emit(ArmInstruction.Ternary(ArmInstrKind.Orr, Reg(ToArm(Scratch3), size), Reg(ToArm(left), size), Reg(ToArm(right), size)));
                    EmitBooleanFromRegister(destination, Scratch3, size);
                    break;
                default:
                    throw Unsupported(instruction, $"Unsupported binary operator '{instruction.Operator}'.");
            }
        }

        // AArch64 carries a constant inside the instruction; AArch32 keeps the register form, its encoding is narrower
        private bool TryEmitIntegerBinaryImmediate(LirInstruction instruction, MachineRegister destination, int size)
        {
            if (!_owner._machineTarget.Is64Bit)
                return false;

            var leftOperand = instruction.Operands[0];
            var rightOperand = instruction.Operands[1];
            var op = instruction.Operator;

            if (rightOperand.Kind != LirOperandKind.Immediate && leftOperand.Kind == LirOperandKind.Immediate)
            {
                if (op is "+" or "*" or "&" or "|" or "^" or "==" or "!=")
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

            var operationBits = size * 8;
            var bits = GetIntegerImmediateBits(rightOperand, operationBits);

            switch (op)
            {
                case "+":
                case "-":
                {
                    var subtract = op == "-";
                    if (!TryGetAddSubImmediate(bits, operationBits, ref subtract, out var addend))
                        return false;
                    EmitBinaryImmediate(subtract ? ArmInstrKind.Sub : ArmInstrKind.Add, destination, leftOperand, addend, size);
                    return true;
                }
                case "/":
                case "%":
                    return TryEmitDivideByMagic(instruction, destination, leftOperand, size);
                case "&":
                case "|":
                case "^":
                {
                    if (!ArmCodeEncoder.IsEncodableLogicalImmediate(bits, operationBits))
                        return false;
                    var logicalOpcode = op == "&" ? ArmInstrKind.And : op == "|" ? ArmInstrKind.Orr : ArmInstrKind.Eor;
                    EmitBinaryImmediate(logicalOpcode, destination, leftOperand, unchecked((long)bits), size);
                    return true;
                }
                case "<<":
                case ">>":
                {
                    // The register form masks the amount by the operation width, so masking here matches it
                    var amount = (int)(bits & (ulong)(operationBits - 1));
                    var shiftOpcode = op == "<<"
                        ? ArmInstrKind.Lsl
                        : IsSignedIntegerType(instruction.Operands[0].Type) ? ArmInstrKind.Asr : ArmInstrKind.Lsr;
                    EmitBinaryImmediate(shiftOpcode, destination, leftOperand, amount, size);
                    return true;
                }
                case "rotr":
                    EmitBinaryImmediate(ArmInstrKind.Ror, destination, leftOperand, (int)(bits & (ulong)(operationBits - 1)), size);
                    return true;
                case "==":
                case "!=":
                case "<":
                case "<=":
                case ">":
                case ">=":
                {
                    if (!TryGetCompareImmediate(bits, operationBits, out var compareOpcode, out var compareValue))
                        return false;
                    var source = LoadOperandAtWidth(leftOperand, Scratch1, size);
                    InvalidateIntegerRepresentation(destination);
                    EmitComparisonResult(
                        destination,
                        source,
                        compareOpcode,
                        ArmOperand.ImmediateOperand(compareValue),
                        SelectCondition(op, IsSignedIntegerType(leftOperand.Type)),
                        size);
                    return true;
                }
                default:
                    return false;
            }
        }

        /// <summary>Replaces a division by a constant with a multiply by its reciprocal</summary>
        private bool TryEmitDivideByMagic(LirInstruction instruction, MachineRegister destination, LirOperand leftOperand, int size)
        {
            if (!_owner._machineTarget.Is64Bit)
                return false;
            if (!LirStrengthReduction.TryGetMagicDivisor(instruction, _owner._target, out var magic))
                return false;

            var signed = IsSignedIntegerType(instruction.Operands[0].Type);
            var bits = size * 8;
            var dividend = Scratch1;
            MoveRegister(dividend, LoadOperandAtWidth(leftOperand, Scratch1, size), size);

            var quotient = Scratch2;
            // The product is taken at the full width, so the reciprocal has to arrive extended to it
            LoadImmediate(Scratch3, magic.Multiplier, 8);
            if (size < 8)
            {
                // Both halves fit a full register once widened, so one 64-bit multiply holds the product
                var wide = ExtendOperandToWidth(dividend, instruction.Operands[0].Type, 64, Scratch0);
                Emit(ArmInstruction.Ternary(ArmInstrKind.Mul, Reg(ToArm(quotient), 8), Reg(ToArm(wide), 8), Reg(ToArm(Scratch3), 8)));
                Emit(ArmInstruction.Ternary(
                    signed ? ArmInstrKind.Asr : ArmInstrKind.Lsr,
                    Reg(ToArm(quotient), 8), Reg(ToArm(quotient), 8), ArmOperand.ImmediateOperand(32)));
            }
            else
            {
                Emit(ArmInstruction.Ternary(
                    signed ? ArmInstrKind.Smulh : ArmInstrKind.Umulh,
                    Reg(ToArm(quotient), 8), Reg(ToArm(dividend), 8), Reg(ToArm(Scratch3), 8)));
            }
            InvalidateIntegerRepresentation(quotient);

            if (signed)
            {
                if (magic.AddDividend)
                    Emit(ArmInstruction.Ternary(ArmInstrKind.Add, Reg(ToArm(quotient), size), Reg(ToArm(quotient), size), Reg(ToArm(dividend), size)));
                else if (magic.SubtractDividend)
                    Emit(ArmInstruction.Ternary(ArmInstrKind.Sub, Reg(ToArm(quotient), size), Reg(ToArm(quotient), size), Reg(ToArm(dividend), size)));
                if (magic.Shift != 0)
                    Emit(ArmInstruction.Ternary(ArmInstrKind.Asr, Reg(ToArm(quotient), size), Reg(ToArm(quotient), size), ArmOperand.ImmediateOperand(magic.Shift)));
                Emit(ArmInstruction.Ternary(ArmInstrKind.Lsr, Reg(ToArm(Scratch3), size), Reg(ToArm(quotient), size), ArmOperand.ImmediateOperand(bits - 1)));
                Emit(ArmInstruction.Ternary(ArmInstrKind.Add, Reg(ToArm(quotient), size), Reg(ToArm(quotient), size), Reg(ToArm(Scratch3), size)));
            }
            else if (magic.AddDividend)
            {
                Emit(ArmInstruction.Ternary(ArmInstrKind.Sub, Reg(ToArm(Scratch3), size), Reg(ToArm(dividend), size), Reg(ToArm(quotient), size)));
                Emit(ArmInstruction.Ternary(ArmInstrKind.Lsr, Reg(ToArm(Scratch3), size), Reg(ToArm(Scratch3), size), ArmOperand.ImmediateOperand(1)));
                Emit(ArmInstruction.Ternary(ArmInstrKind.Add, Reg(ToArm(quotient), size), Reg(ToArm(quotient), size), Reg(ToArm(Scratch3), size)));
                Emit(ArmInstruction.Ternary(ArmInstrKind.Lsr, Reg(ToArm(quotient), size), Reg(ToArm(quotient), size), ArmOperand.ImmediateOperand(magic.Shift - 1)));
            }
            else if (magic.Shift != 0)
            {
                Emit(ArmInstruction.Ternary(ArmInstrKind.Lsr, Reg(ToArm(quotient), size), Reg(ToArm(quotient), size), ArmOperand.ImmediateOperand(magic.Shift)));
            }

            InvalidateIntegerRepresentation(destination);
            if (instruction.Operator == "%")
            {
                LoadImmediate(Scratch3, ConvertIntegerConstant(instruction.Operands[1].Immediate), size);
                Emit(ArmInstruction.Quaternary(
                    ArmInstrKind.Msub,
                    Reg(ToArm(destination), size),
                    Reg(ToArm(quotient), size),
                    Reg(ToArm(Scratch3), size),
                    Reg(ToArm(dividend), size)));
                return true;
            }

            MoveRegister(destination, quotient, size);
            return true;
        }

        private void EmitBinaryImmediate(ArmInstrKind opcode, MachineRegister destination, LirOperand left, long immediate, int size)
        {
            var source = LoadOperandAtWidth(left, Scratch1, size);
            InvalidateIntegerRepresentation(destination);
            Emit(ArmInstruction.Ternary(
                opcode,
                Reg(ToArm(destination), size),
                Reg(ToArm(source), size),
                ArmOperand.ImmediateOperand(immediate)));
        }

        // add and sub share one immediate encoding, so a constant that misses one may still fit the other negated
        private static bool TryGetAddSubImmediate(ulong bits, int operationBits, ref bool subtract, out long immediate)
        {
            if (TryEncodeAddSubImmediate(bits, out immediate))
                return true;
            if (TryEncodeAddSubImmediate(MaskIntegerBits(unchecked(0UL - bits), operationBits), out immediate))
            {
                subtract = !subtract;
                return true;
            }
            return false;
        }

        // cmn compares against the negated constant, which widens the reach of the compare immediate
        private static bool TryGetCompareImmediate(ulong bits, int operationBits, out ArmInstrKind opcode, out long immediate)
        {
            opcode = ArmInstrKind.Cmp;
            if (TryEncodeAddSubImmediate(bits, out immediate))
                return true;
            if (TryEncodeAddSubImmediate(MaskIntegerBits(unchecked(0UL - bits), operationBits), out immediate))
            {
                opcode = ArmInstrKind.Cmn;
                return true;
            }
            return false;
        }

        private static bool TryEncodeAddSubImmediate(ulong value, out long immediate)
        {
            immediate = unchecked((long)value);
            if (value <= 0xFFF)
                return true;
            return (value & 0xFFF) == 0 && (value >> 12) <= 0xFFF;
        }

        private static bool IsIntegerImmediate(LirOperand operand)
            => operand.Kind == LirOperandKind.Immediate && operand.Immediate is not string && !IsFloatType(operand.Type);

        /// <summary>Reports whether the zero register can stand in for this operand read as that type</summary>
        private bool IsZeroSource(LirOperand operand, QualifiedType asType)
            => _owner._machineTarget.Is64Bit &&
                !IsFloatType(asType) &&
                IsIntegerImmediate(operand) &&
                ConvertIntegerConstant(operand.Immediate) == 0;

        private bool TryStoreZeroToStack(LirOperand operand, QualifiedType asType, int offset, int size)
        {
            if (!IsZeroSource(operand, asType))
                return false;
            EmitMemoryStore(ArmRegister.Xzr, FrameBaseArm, offset, size);
            return true;
        }

        private ulong GetIntegerImmediateBits(LirOperand operand, int operationBits)
        {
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

        private static ulong MaskIntegerBits(ulong value, int bits)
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

        private void EmitFloatingUnary(LirInstruction instruction)
        {
            var sourceType = instruction.Operands[0].Type;
            var size = RegisterSize(sourceType);
            var source = LoadOperand(instruction.Operands[0], FpScratch1);
            if (source != FpScratch1)
                MoveRegister(FpScratch1, source, size);

            if (instruction.Operator == "!")
            {
                var destination = GetWritableRegister(instruction.Result!, Scratch0);
                LoadFloatingImmediate(FpScratch2, 0.0, sourceType);
                EmitFloatingComparisonResult(destination, FpScratch1, FpScratch2, ArmCondition.Eq, size);
                NormalizeIntegerRegister(destination, instruction.Result!.Type);
                StoreWritableRegisterIfSpilled(instruction.Result!, destination);
                return;
            }

            var floatingDestination = GetWritableRegister(instruction.Result!, FpScratch0);
            switch (instruction.Operator)
            {
                case "+":
                    MoveRegister(floatingDestination, FpScratch1, size);
                    break;
                case "-":
                    Emit(ArmInstruction.Binary(
                        ArmInstrKind.Fneg,
                        Reg(ToArmRegister(floatingDestination), size),
                        Reg(ToArmRegister(FpScratch1), size)));
                    break;
                default:
                    throw Unsupported(instruction, $"Unsupported floating-point unary operator '{instruction.Operator}'.");
            }
            StoreWritableRegisterIfSpilled(instruction.Result!, floatingDestination);
        }

        private void EmitFloatingBinary(LirInstruction instruction)
        {
            var leftType = instruction.Operands[0].Type;
            var rightType = instruction.Operands[1].Type;
            if (!IsFloatType(leftType) || !IsFloatType(rightType) || RegisterSize(leftType) != RegisterSize(rightType))
                throw Unsupported(instruction, "Mixed AArch64 floating-point binary operands require prior conversion.");

            var size = RegisterSize(leftType);
            var left = LoadOperand(instruction.Operands[0], FpScratch1);
            var right = LoadOperand(instruction.Operands[1], FpScratch2);

            if (instruction.Operator is "==" or "!=" or "<" or "<=" or ">" or ">=")
            {
                var destination = GetWritableRegister(instruction.Result!, Scratch0);
                EmitFloatingComparisonResult(
                    destination,
                    left,
                    right,
                    SelectFloatingCondition(instruction.Operator),
                    size);
                NormalizeIntegerRegister(destination, instruction.Result!.Type);
                StoreWritableRegisterIfSpilled(instruction.Result!, destination);
                return;
            }

            if (instruction.Operator is "&&" or "||")
            {
                LoadFloatingImmediate(FpScratch0, 0.0, leftType);
                EmitFloatingComparisonResult(Scratch1, left, FpScratch0, ArmCondition.Ne, size);
                EmitFloatingComparisonResult(Scratch2, right, FpScratch0, ArmCondition.Ne, size);
                var destination = GetWritableRegister(instruction.Result!, Scratch0);
                Emit(ArmInstruction.Ternary(
                    instruction.Operator == "&&" ? ArmInstrKind.And : ArmInstrKind.Orr,
                    Reg(ToArm(destination), _owner._target.RegisterSize),
                    Reg(ToArm(Scratch1), _owner._target.RegisterSize),
                    Reg(ToArm(Scratch2), _owner._target.RegisterSize)));
                NormalizeIntegerRegister(destination, instruction.Result!.Type);
                StoreWritableRegisterIfSpilled(instruction.Result!, destination);
                return;
            }

            var floatingDestination = GetWritableRegister(instruction.Result!, FpScratch0);
            var opcode = instruction.Operator switch
            {
                "+" => ArmInstrKind.Fadd,
                "-" => ArmInstrKind.Fsub,
                "*" => ArmInstrKind.Fmul,
                "/" => ArmInstrKind.Fdiv,
                _ => throw Unsupported(instruction, $"Unsupported floating-point binary operator '{instruction.Operator}'."),
            };
            Emit(ArmInstruction.Ternary(
                opcode,
                Reg(ToArmRegister(floatingDestination), size),
                Reg(ToArmRegister(left), size),
                Reg(ToArmRegister(right), size)));
            StoreWritableRegisterIfSpilled(instruction.Result!, floatingDestination);
        }

        private void EmitMultiplyAdd(LirInstruction instruction)
        {
            LirVirtualRegister result = instruction.Result!;
            int size = RegisterSize(result.Type);
            MachineRegister left = LoadOperand(instruction.Operands[0], FpScratch0);
            MachineRegister right = LoadOperand(instruction.Operands[1], FpScratch1);
            MachineRegister addend = LoadOperand(instruction.Operands[2], FpScratch2);
            MachineRegister destination = GetWritableRegister(result, FpScratch0);
            // fmsub negates the product, and the names of the other two negate the whole of a * b + c and c - a * b
            ArmInstrKind opcode = instruction.TreeCode switch
            {
                GimpleTreeCode.FmaExpr => ArmInstrKind.Fmadd,
                GimpleTreeCode.FmsExpr => ArmInstrKind.Fnmsub,
                GimpleTreeCode.FnmaExpr => ArmInstrKind.Fmsub,
                GimpleTreeCode.FnmsExpr => ArmInstrKind.Fnmadd,
                _ => throw Unsupported(instruction, "Unsupported multiply-add"),
            };
            Emit(ArmInstruction.Quaternary(opcode, Reg(ToArmRegister(destination), size), Reg(ToArmRegister(left), size),
                Reg(ToArmRegister(right), size), Reg(ToArmRegister(addend), size)));
            StoreWritableRegisterIfSpilled(result, destination);
        }

        private static ArmCondition SelectFloatingCondition(string op)
            => op switch
            {
                "==" => ArmCondition.Eq,
                "!=" => ArmCondition.Ne,
                "<" => ArmCondition.Mi,
                "<=" => ArmCondition.Ls,
                ">" => ArmCondition.Gt,
                ">=" => ArmCondition.Ge,
                _ => throw new ArgumentOutOfRangeException(nameof(op)),
            };

        private bool TryEmitPointerBinary(LirInstruction instruction)
        {
            if (instruction.Result is null)
                return false;
            var leftType = instruction.Operands[0].Type;
            var rightType = instruction.Operands[1].Type;
            var op = instruction.Operator;
            var size = _owner._target.PointerSize;

            if (op == "+" && IsPointerLike(leftType) && IsIntegerLike(rightType))
            {
                EmitScaledPointerArithmetic(instruction, ArmInstrKind.Add, instruction.Operands[0], instruction.Operands[1], PointerScale(leftType), size);
                return true;
            }

            if (op == "+" && IsIntegerLike(leftType) && IsPointerLike(rightType))
            {
                EmitScaledPointerArithmetic(instruction, ArmInstrKind.Add, instruction.Operands[1], instruction.Operands[0], PointerScale(rightType), size);
                return true;
            }

            if (op == "-" && IsPointerLike(leftType) && IsIntegerLike(rightType))
            {
                EmitScaledPointerArithmetic(instruction, ArmInstrKind.Sub, instruction.Operands[0], instruction.Operands[1], PointerScale(leftType), size);
                return true;
            }

            if (op == "-" && IsPointerLike(leftType) && IsPointerLike(rightType))
            {
                var destination = GetWritableRegister(instruction.Result!, Scratch0);
                var left = LoadOperand(instruction.Operands[0], Scratch1);
                var right = LoadOperand(instruction.Operands[1], Scratch2);
                InvalidateIntegerRepresentation(destination);
                Emit(ArmInstruction.Ternary(ArmInstrKind.Sub, Reg(ToArm(destination), size), Reg(ToArm(left), size), Reg(ToArm(right), size)));
                var scale = PointerScale(leftType);
                if (scale > 1)
                {
                    if (IsPowerOfTwo(scale))
                    {
                        Emit(ArmInstruction.Ternary(ArmInstrKind.Asr, Reg(ToArm(destination), size), Reg(ToArm(destination), size), ArmOperand.ImmediateOperand(Log2(scale))));
                    }
                    else
                    {
                        LoadImmediate(Scratch3, scale, size);
                        Emit(ArmInstruction.Ternary(ArmInstrKind.Sdiv, Reg(ToArm(destination), size), Reg(ToArm(destination), size), Reg(ToArm(Scratch3), size)));
                    }
                }
                NormalizeIntegerRegister(destination, instruction.Result.Type);
                StoreWritableRegisterIfSpilled(instruction.Result, destination);
                return true;
            }

            return false;
        }

        // Relational operators read backwards when the constant side moves to the right of the compare
        private static string? TrySwapComparison(string op)
            => op switch
            {
                "==" => "==",
                "!=" => "!=",
                "<" => ">",
                "<=" => ">=",
                ">" => "<",
                ">=" => "<=",
                _ => null,
            };

        // add and sub take a shifted register operand, so a power of two element size needs no separate shift
        private void EmitScaledPointerArithmetic(
            LirInstruction instruction,
            ArmInstrKind opcode,
            LirOperand pointerOperand,
            LirOperand indexOperand,
            int scale,
            int size)
        {
            var destination = GetWritableRegister(instruction.Result!, Scratch0);
            var pointer = LoadOperand(pointerOperand, Scratch1);

            if (_owner._machineTarget.Is64Bit && IsIntegerImmediate(indexOperand))
            {
                var offsetBits = MaskIntegerBits(
                    unchecked((ulong)(GetIntegerImmediateBits(indexOperand, size * 8) * (ulong)(uint)scale)), size * 8);
                var subtract = opcode == ArmInstrKind.Sub;
                if (TryGetAddSubImmediate(offsetBits, size * 8, ref subtract, out var offset))
                {
                    InvalidateIntegerRepresentation(destination);
                    Emit(ArmInstruction.Ternary(
                        subtract ? ArmInstrKind.Sub : ArmInstrKind.Add,
                        Reg(ToArm(destination), size),
                        Reg(ToArm(pointer), size),
                        ArmOperand.ImmediateOperand(offset)));
                    StoreWritableRegisterIfSpilled(instruction.Result!, destination);
                    return;
                }
            }

            var index = LoadOperandAtWidth(indexOperand, Scratch2, size);
            if (scale != 1 && !(_owner._machineTarget.Is64Bit && IsPowerOfTwo(scale)))
            {
                // A scale that has no shifted form has to be applied in a scratch of its own
                if (index != Scratch2)
                {
                    MoveRegister(Scratch2, index, size);
                    index = Scratch2;
                }
                ScaleIndex(index, scale, Scratch3);
                scale = 1;
            }

            InvalidateIntegerRepresentation(destination);
            Emit(ArmInstruction.Ternary(
                opcode,
                Reg(ToArm(destination), size),
                Reg(ToArm(pointer), size),
                scale == 1
                    ? Reg(ToArm(index), size)
                    : ArmOperand.ShiftedRegister(ToArm(index), ArmShiftKind.Lsl, Log2(scale), size)));
            StoreWritableRegisterIfSpilled(instruction.Result!, destination);
        }

        private static ArmCondition SelectCondition(string op, bool signed)
        {
            return op switch
            {
                "==" => ArmCondition.Eq,
                "!=" => ArmCondition.Ne,
                "<" => signed ? ArmCondition.Lt : ArmCondition.Lo,
                "<=" => signed ? ArmCondition.Le : ArmCondition.Ls,
                ">" => signed ? ArmCondition.Gt : ArmCondition.Hi,
                ">=" => signed ? ArmCondition.Ge : ArmCondition.Hs,
                _ => throw new ArgumentOutOfRangeException(nameof(op)),
            };
        }

        private void EmitComparisonResult(MachineRegister destination, MachineRegister left, MachineRegister right, ArmCondition condition, int size, bool rightIsZero)
            => EmitComparisonResult(
                destination,
                left,
                ArmInstrKind.Cmp,
                rightIsZero ? ArmOperand.ImmediateOperand(0) : Reg(ToArm(right), size),
                condition,
                size);

        private void EmitComparisonResult(MachineRegister destination, MachineRegister left, ArmInstrKind compare, ArmOperand right, ArmCondition condition, int size)
        {
            Emit(ArmInstruction.Binary(compare, Reg(ToArm(left), size), right));
            if (_owner._machineTarget.Is64Bit)
            {
                EmitConditionalOne(destination, condition, size);
                return;
            }
            LoadImmediate(destination, 0, size);
            Emit(ArmInstruction.Binary(ArmInstrKind.Mov, Reg(ToArm(destination), size), ArmOperand.ImmediateOperand(1), condition));
        }

        private void EmitFloatingComparisonResult(
            MachineRegister destination,
            MachineRegister left,
            MachineRegister right,
            ArmCondition condition,
            int size)
        {
            Emit(ArmInstruction.Binary(
                ArmInstrKind.Fcmp,
                Reg(ToArmRegister(left), size),
                Reg(ToArmRegister(right), size)));
            if (_owner._machineTarget.Is64Bit)
            {
                EmitConditionalOne(destination, condition, _owner._target.RegisterSize);
                return;
            }
            var trueLabel = _owner.CreateLocalLabel(_functionLabel + "_fcmp_true");
            var doneLabel = _owner.CreateLocalLabel(_functionLabel + "_fcmp_done");
            LoadImmediate(destination, 0, _owner._target.RegisterSize);
            EmitConditionalJump(condition, trueLabel);
            EmitJump(doneLabel);
            _owner._text.DefineLabel(trueLabel);
            LoadImmediate(destination, 1, _owner._target.RegisterSize);
            _owner._text.DefineLabel(doneLabel);
        }

        // A data-dependent branch to set a register to 1 mispredicts; csel against the zero register does not
        private void EmitConditionalOne(MachineRegister destination, ArmCondition condition, int size)
        {
            LoadImmediate(destination, 1, size);
            Emit(ArmInstruction.Ternary(ArmInstrKind.Csel, Reg(ToArm(destination), size), Reg(ToArm(destination), size),
                Reg(ArmRegister.Xzr, size), condition));
        }

        // The test reads only as far as the value goes: above it the register holds nothing this may see
        private void EmitBooleanFromRegister(MachineRegister destination, MachineRegister source, int size)
            => EmitComparisonResult(destination, source, Scratch4, ArmCondition.Ne, size, rightIsZero: true);

        // A view conversion between a floating and an integer type of one size keeps the bits
        private bool TryEmitBitcast(LirInstruction instruction)
        {
            var result = instruction.Result!;
            var operand = instruction.Operands[0];
            var size = SizeOf(result.Type);
            if (instruction.Kind != LirInstructionKind.Cast || UsesFloatingRegisters(result.Type) == UsesFloatingRegisters(operand.Type) ||
                size != SizeOf(operand.Type) || size is not (4 or 8) || size > _owner._target.RegisterSize)
            {
                return false;
            }

            var destination = GetWritableRegister(result, PreferredScratch(result.Type, Scratch0, FpScratch0));
            var source = LoadOperand(operand, PreferredScratch(operand.Type, Scratch1, FpScratch1));
            MoveRegister(destination, source, size);
            StoreWritableRegisterIfSpilled(result, destination);
            return true;
        }

        private void EmitAddressOf(LirInstruction instruction)
        {
            if (instruction.Result is null || instruction.Address is null)
                throw Unsupported(instruction, "Invalid addressof instruction.");
            var destination = GetWritableRegister(instruction.Result, Scratch0);
            MaterializeAddress(instruction.Address, destination);
            StoreWritableRegisterIfSpilled(instruction.Result, destination);
        }

        private void EmitLoad(LirInstruction instruction)
        {
            if (instruction.Result is null || instruction.Address is null)
                throw Unsupported(instruction, "Invalid load instruction.");

            if (IsAggregateType(instruction.Result.Type))
            {
                var aggregateDestination = MaterializeVirtualRegisterStorageAddress(instruction.Result, Scratch0);
                MaterializeAddress(instruction.Address, Scratch1);
                CopyMemory(aggregateDestination, Scratch1, SizeOf(instruction.Result.Type));
                return;
            }

            RequireScalar(instruction.Result.Type, instruction);
            var destination = GetWritableRegister(
                instruction.Result,
                PreferredScratch(instruction.Result.Type, Scratch0, FpScratch0));
            var address = BuildAddress(instruction.Address, Scratch1, Scratch2);
            LoadFromMemory(destination, address.BaseRegister, address.Offset, SizeOf(instruction.Result.Type), IsSignedIntegerType(instruction.Result.Type));
            if (!IsFloatType(instruction.Result.Type))
                NormalizeIntegerRegister(destination, instruction.Result.Type);
            StoreWritableRegisterIfSpilled(instruction.Result, destination);
        }

        private void EmitAtomic(LirInstruction instruction)
        {
            LirAtomic atomic = instruction.Atomic;
            bool is64Bit = _owner._machineTarget.Is64Bit;
            if (atomic.Operation == AtomicOperation.ThreadFence)
            {
                EmitFence(atomic.Order);
                return;
            }
            // Before version 8 no access orders others by itself
            if (!is64Bit && atomic.Operation == AtomicOperation.Load)
            {
                EmitLoad(instruction);
                EmitFence(atomic.Order);
                return;
            }
            if (!is64Bit && atomic.IsRelease)
                EmitFence(atomic.Order);
            if (!is64Bit && atomic.Operation == AtomicOperation.Store)
            {
                EmitStore(instruction);
                if (atomic.IsAcquire)
                    EmitFence(atomic.Order);
                return;
            }

            LirAddress address = instruction.Address ?? throw Unsupported(instruction, "Atomic instruction expects an address.");
            QualifiedType type = address.ElementType;
            int size = SizeOf(type);
            int width = Math.Max(size, 4);
            AddressParts parts = BuildAddress(address, Scratch0, Scratch1);
            MachineRegister pointer = parts.BaseRegister;
            if (parts.Offset != 0)
            {
                pointer = Scratch0;
                AddImmediate(pointer, parts.BaseRegister, parts.Offset);
            }

            ArmOperand memory = Mem(ToArmRegister(pointer), 0, size);
            if (atomic.Operation == AtomicOperation.Store)
            {
                Emit(ArmInstruction.Binary(SelectSize(size, ArmInstrKind.Stlrb, ArmInstrKind.Stlrh, ArmInstrKind.Stlr),
                    Reg(ToArm(LoadOperandAs(instruction.Operands[0], type, Scratch1, instruction)), width), memory));
                return;
            }

            MachineRegister result = instruction.Result is null ? Scratch2 : GetWritableRegister(instruction.Result, Scratch2);
            if (atomic.Operation == AtomicOperation.Load)
            {
                Emit(ArmInstruction.Binary(SelectSize(size, ArmInstrKind.Ldarb, ArmInstrKind.Ldarh, ArmInstrKind.Ldar), Reg(ToArm(result), width), memory));
            }
            else
            {
                MachineRegister value = LoadOperandAs(instruction.Operands[^1], type, Scratch1, instruction);
                bool isCompareExchange = atomic.Operation == AtomicOperation.CompareExchange;
                MachineRegister expected = isCompareExchange ? LoadOperandAtWidth(instruction.Operands[0], Scratch3, width) : MachineRegister.Invalid;
                string retry = _owner.CreateLocalLabel(_functionLabel + "_atomic");
                string done = _owner.CreateLocalLabel(_functionLabel + "_atomic_done");
                _owner._text.DefineLabel(retry);
                ArmInstrKind load = is64Bit
                    ? SelectSize(size, ArmInstrKind.Ldaxrb, ArmInstrKind.Ldaxrh, ArmInstrKind.Ldaxr)
                    : SelectSize(size, ArmInstrKind.Ldrexb, ArmInstrKind.Ldrexh, ArmInstrKind.Ldrex);
                Emit(ArmInstruction.Binary(load, Reg(ToArm(result), width), memory));
                MachineRegister stored = value;
                if (isCompareExchange)
                {
                    Emit(ArmInstruction.Binary(ArmInstrKind.Cmp, Reg(ToArm(result), width), Reg(ToArm(expected), width)));
                    EmitConditionalJump(ArmCondition.Ne, done);
                }
                else if (atomic.Operation != AtomicOperation.Exchange)
                {
                    stored = Scratch3;
                    ArmInstrKind opcode = atomic.Operation switch
                    {
                        AtomicOperation.And => ArmInstrKind.And,
                        AtomicOperation.Or => ArmInstrKind.Orr,
                        AtomicOperation.Xor => ArmInstrKind.Eor,
                        _ => ArmInstrKind.Add,
                    };
                    Emit(ArmInstruction.Ternary(opcode, Reg(ToArm(stored), width), Reg(ToArm(result), width), Reg(ToArm(value), width)));
                }
                ArmInstrKind store = is64Bit
                    ? SelectSize(size, ArmInstrKind.Stlxrb, ArmInstrKind.Stlxrh, ArmInstrKind.Stlxr)
                    : SelectSize(size, ArmInstrKind.Strexb, ArmInstrKind.Strexh, ArmInstrKind.Strex);
                Emit(ArmInstruction.Ternary(store, Reg(ToArm(Scratch4), 4), Reg(ToArm(stored), width), memory));
                if (is64Bit)
                {
                    EmitZeroTestJump(Scratch4, 4, nonZero: true, retry);
                }
                else
                {
                    Emit(ArmInstruction.Binary(ArmInstrKind.Cmp, Reg(ToArm(Scratch4), 4), ArmOperand.ImmediateOperand(0)));
                    EmitConditionalJump(ArmCondition.Ne, retry);
                }
                _owner._text.DefineLabel(done);
                if (!is64Bit && atomic.IsAcquire)
                    EmitFence(atomic.Order);
                InvalidateIntegerRepresentation(Scratch3);
                InvalidateIntegerRepresentation(Scratch4);
            }

            SetIntegerRepresentation(result, IntegerRepresentationFact.ZeroExtended(size * 8));
            if (instruction.Result is null)
                return;
            NormalizeIntegerRegister(result, type);
            StoreWritableRegisterIfSpilled(instruction.Result, result);
        }

        private void EmitFence(MemoryOrder order)
        {
            const int InnerShareableLoad = 9, InnerShareable = 11;
            bool isLoad = _owner._machineTarget.Is64Bit && order is MemoryOrder.Acquire or MemoryOrder.Consume;
            Emit(ArmInstruction.Unary(ArmInstrKind.Dmb, ArmOperand.ImmediateOperand(isLoad ? InnerShareableLoad : InnerShareable)));
        }

        private static ArmInstrKind SelectSize(int size, ArmInstrKind whenByte, ArmInstrKind whenHalf, ArmInstrKind otherwise)
            => size switch
            {
                1 => whenByte,
                2 => whenHalf,
                _ => otherwise,
            };

        private void EmitStore(LirInstruction instruction)
        {
            if (instruction.Address is null || instruction.Operands.Length == 0)
                throw Unsupported(instruction, "Invalid store instruction.");

            if (IsAggregateType(instruction.Address.ElementType))
            {
                MaterializeAddress(instruction.Address, Scratch0);
                var aggregateSource = MaterializeOperandStorageAddress(instruction.Operands[0], Scratch1, instruction);
                CopyMemory(Scratch0, aggregateSource, SizeOf(instruction.Address.ElementType));
                return;
            }

            RequireScalar(instruction.Address.ElementType, instruction);
            RequireScalar(instruction.Operands[0].Type, instruction);
            var storeSize = Math.Min(RegisterSize(instruction.Address.ElementType), SizeOf(instruction.Address.ElementType));

            // The zero register is a source everywhere, so storing a constant zero needs nothing to hold it
            if (IsZeroSource(instruction.Operands[0], instruction.Address.ElementType))
            {
                var zeroAddress = BuildAddress(instruction.Address, Scratch1, Scratch2);
                EmitMemoryStore(ArmRegister.Xzr, ToArmRegister(zeroAddress.BaseRegister), zeroAddress.Offset, storeSize);
                return;
            }

            var source = LoadOperandAs(
                instruction.Operands[0],
                instruction.Address.ElementType,
                PreferredScratch(instruction.Address.ElementType, Scratch0, FpScratch0),
                instruction);
            var address = BuildAddress(instruction.Address, Scratch1, Scratch2);
            StoreToMemory(source, address.BaseRegister, address.Offset, storeSize);
        }

        private void EmitZeroMemory(LirInstruction instruction)
        {
            if (instruction.Address is null)
                throw Unsupported(instruction, "Invalid zeromem instruction.");
            var size = instruction.Operands.Length == 0 ? SizeOf(instruction.Address.ElementType) : ImmediateToInt32(instruction.Operands[0]);
            MaterializeAddress(instruction.Address, Scratch0);
            ZeroMemory(Scratch0, size);
        }

        private void EmitCall(LirInstruction instruction)
        {
            if (instruction.Operands.Length == 0)
                throw Unsupported(instruction, "Call has no callee operand.");

            var preservations = _allocation.GetCallPreservations(_currentInstructionPosition);
            SaveCallPreservations(preservations);
            _useCallPreservationSources = preservations.Length != 0;
            try
            {
                var callee = instruction.Operands[0];
                CallArguments arguments = PlaceCallArguments(instruction, 1);
                if (instruction.IsTailCall)
                {
                    EmitTailJump(instruction, callee, arguments);
                }
                else if (TryResolveWindowsImportCall(callee, out var importLabel))
                {
                    MarshalCallArguments(instruction, arguments);
                    _owner.AddExternalSymbol(importLabel, ArmObjectSymbolKind.Object);
                    MaterializeSymbolAddress(importLabel, Scratch0);
                    LoadFromMemory(Scratch0, Scratch0, 0, _owner._target.PointerSize, false);
                    Emit(ArmInstruction.Unary(_owner._machineTarget.Is64Bit ? ArmInstrKind.Blr : ArmInstrKind.Blx, Reg(ToArm(Scratch0), _owner._target.PointerSize)));
                }
                else if (TryResolveDirectCallLabel(callee, out var label))
                {
                    MarshalCallArguments(instruction, arguments);
                    EmitDirectCall(label);
                }
                else
                {
                    MachineRegister target;
                    if (TryGetCallOperandRegister(callee, out MachineRegister calleeRegister) && !arguments.Writes(calleeRegister))
                    {
                        MarshalCallArguments(instruction, arguments);
                        target = calleeRegister;
                    }
                    else if (_owner._machineTarget.Is64Bit)
                    {
                        // Nothing between here and the branch uses x16, the first intra-procedure-call scratch
                        target = MachineRegister.X16;
                        MoveRegister(target, LoadOperand(callee, target), _owner._target.PointerSize);
                        MarshalCallArguments(instruction, arguments);
                    }
                    else
                    {
                        int calleeSlot = checked(_backendTempOffset + (instruction.Operands.Length - 1) * _owner._allocationOptions.StackArgumentSlotSize);
                        StoreToMemory(LoadOperand(callee, Scratch0), calleeSlot, _owner._target.PointerSize);
                        MarshalCallArguments(instruction, arguments);
                        target = Scratch0;
                        LoadFromMemory(target, calleeSlot, _owner._target.PointerSize, false);
                    }
                    Emit(ArmInstruction.Unary(_owner._machineTarget.Is64Bit ? ArmInstrKind.Blr : ArmInstrKind.Blx, Reg(ToArm(target), _owner._target.PointerSize)));
                }

                _owner.RecordUnwindCall(instruction, instruction.Target is null ? null : LabelOf(instruction.Target));
                ClearCallerClobberedIntegerRepresentationFacts();
            }
            finally
            {
                _useCallPreservationSources = false;
            }

            EmitCallResult(instruction);
            RestoreCallPreservations(preservations);
        }

        // The intra-procedure-call scratch carries no argument, and the teardown builds its large offsets elsewhere
        private void EmitTailJump(LirInstruction instruction, LirOperand callee, CallArguments arguments)
        {
            MachineRegister target = _owner._machineTarget.Is64Bit ? MachineRegister.X16 : MachineRegister.X12;
            ArmInstrKind branch = _owner._machineTarget.Is64Bit ? ArmInstrKind.Br : ArmInstrKind.Bx;
            if (TryResolveWindowsImportCall(callee, out var importLabel))
            {
                MarshalCallArguments(instruction, arguments);
                EmitEpilogue();
                _owner.AddExternalSymbol(importLabel, ArmObjectSymbolKind.Object);
                MaterializeSymbolAddress(importLabel, target);
                LoadFromMemory(target, target, 0, _owner._target.PointerSize, false);
                Emit(ArmInstruction.Unary(branch, Reg(ToArm(target), _owner._target.PointerSize)));
            }
            else if (TryResolveDirectCallLabel(callee, out var label))
            {
                MarshalCallArguments(instruction, arguments);
                EmitEpilogue();
                EmitJump(label);
            }
            else
            {
                if (!_owner._machineTarget.Is64Bit)
                    throw Unsupported(instruction, "AArch32 has no register to carry an indirect tail call target past the frame teardown.");
                MoveRegister(target, LoadOperand(callee, target), _owner._target.PointerSize);
                MarshalCallArguments(instruction, arguments);
                EmitEpilogue();
                Emit(ArmInstruction.Unary(branch, Reg(ToArm(target), _owner._target.PointerSize)));
            }
        }

        private void SaveCallPreservations(ImmutableArray<CallPreservation> preservations)
        {
            foreach (var preservation in preservations)
            {
                if (!preservation.NeedsSave)
                    continue;
                var size = RegisterSize(preservation.Register.Type);
                if (preservation.UsesRegister)
                {
                    MoveRegister(preservation.PreservationRegister, preservation.PhysicalRegister, size);
                    continue;
                }
                StoreToMemory(preservation.PhysicalRegister, preservation.StackOffset, size);
            }
        }

        private void RestoreCallPreservations(ImmutableArray<CallPreservation> preservations)
        {
            foreach (var preservation in preservations)
            {
                if (!preservation.NeedsRestore)
                    continue;
                var size = RegisterSize(preservation.Register.Type);
                if (preservation.UsesRegister)
                {
                    MoveRegister(preservation.PhysicalRegister, preservation.PreservationRegister, size);
                    continue;
                }
                LoadFromMemory(preservation.PhysicalRegister, preservation.StackOffset, size, IsSignedIntegerType(preservation.Register.Type));
                if (!IsFloatType(preservation.Register.Type))
                    NormalizeIntegerRegister(preservation.PhysicalRegister, preservation.Register.Type);
            }
        }

        private void MarshalCallArguments(LirInstruction instruction, CallArguments arguments)
        {
            foreach (CallArgument argument in arguments.VfpSlots)
                LoadVfpSlot(argument.Location.Register, argument.Location.RegisterByteOffset, argument.Operand, instruction);
            if (arguments.NeedsStaging)
                StageCallArguments(instruction, arguments);
            else
                MoveCallArguments(instruction, arguments.Scalars);

            // The buffer register is a scratch the arguments above were still using, so it is filled last
            if (arguments.HiddenReturnBuffer is AbiLocation buffer)
            {
                MachineRegister address = MaterializeVirtualRegisterStorageAddress(instruction.Result!, Scratch0);
                if (buffer.Kind == AbiLocationKind.Register)
                    MoveRegister(buffer.Register, address, _owner._target.PointerSize);
                else if (buffer.Kind == AbiLocationKind.Stack)
                    StoreOutgoingArgument(instruction, address, buffer, _owner._target.PointerSize);
                else
                    throw Unsupported(instruction, "Invalid hidden return buffer ABI location.");
            }
        }

        // A value may sit in the register another argument goes to, so the arguments move into theirs as one parallel move
        private void MoveCallArguments(LirInstruction instruction, List<CallArgument> scalars)
        {
            var moved = new List<CallArgument>();
            var destinations = new List<MachineRegister>();
            var sources = new List<MachineRegister>();
            foreach (CallArgument argument in scalars)
            {
                if (argument.Location.Kind == AbiLocationKind.Register)
                {
                    moved.Add(argument);
                    destinations.Add(argument.Location.Register);
                    sources.Add(TryGetCallOperandRegister(argument.Operand, out MachineRegister register) ? register : MachineRegister.Invalid);
                    continue;
                }

                MachineRegister source = LoadOperand(argument.Operand, PreferredScratch(argument.Operand.Type, Scratch0, FpScratch0));
                StoreOutgoingArgument(instruction, source, argument.Location, Math.Min(argument.ValueSize, argument.RegisterSize));
            }

            foreach ((int move, MachineRegister from, MachineRegister to) in RegisterMoveSequencer.Order(destinations, sources, register => IsVectorRegister(register) ? FpScratch0 : Scratch0))
            {
                if (from != MachineRegister.Invalid)
                {
                    MoveRegister(to, from, move >= 0 ? moved[move].RegisterSize : IsVectorRegister(from) ? 8 : _owner._target.RegisterSize);
                    continue;
                }

                LirOperand operand = moved[move].Operand;
                MachineRegister value = LoadOperand(operand, IsVectorRegister(to) == UsesFloatingRegisters(operand.Type) ? to : PreferredScratch(operand.Type, Scratch0, FpScratch0));
                MoveRegister(to, value, moved[move].RegisterSize);
            }
        }

        // Every argument is read into the frame before any lands where it travels, since an aggregate or an address may read a register another argument fills
        private void StageCallArguments(LirInstruction instruction, CallArguments arguments)
        {
            int stagingBase = _backendTempOffset;
            for (var i = 0; i < arguments.Scalars.Count; i++)
            {
                CallArgument argument = arguments.Scalars[i];
                int stagingOffset = stagingBase + i * _owner._allocationOptions.StackArgumentSlotSize;
                if (TryStoreZeroToStack(argument.Operand, argument.Operand.Type, stagingOffset, argument.RegisterSize))
                    continue;
                MachineRegister source = LoadOperand(argument.Operand, PreferredScratch(argument.Operand.Type, Scratch0, FpScratch0));
                StoreToMemory(source, stagingOffset, argument.RegisterSize);
            }

            foreach ((LirOperand operand, AbiPlacement placement) in arguments.InMemory)
                EmitMemoryCallArgument(instruction, operand, placement);

            for (var i = 0; i < arguments.Scalars.Count; i++)
            {
                CallArgument argument = arguments.Scalars[i];
                MachineRegister staged = PreferredScratch(argument.Operand.Type, Scratch0, FpScratch0);
                LoadFromMemory(staged, stagingBase + i * _owner._allocationOptions.StackArgumentSlotSize, argument.RegisterSize, false);
                if (argument.Location.Kind == AbiLocationKind.Register)
                    MoveRegister(argument.Location.Register, staged, argument.RegisterSize);
                else
                    StoreOutgoingArgument(instruction, staged, argument.Location, Math.Min(argument.ValueSize, argument.RegisterSize));
            }
        }

        // A tail call hands its stack arguments over in the area this function's own arguments came in
        private (MachineRegister Base, int Offset) OutgoingArgument(LirInstruction instruction, AbiLocation location)
        {
            int offset = location.StackByteOffset(_owner._allocationOptions.StackArgumentSlotSize);
            return instruction.IsTailCall
                ? (FrameBase, IncomingStackOffset(offset))
                : (StackPointer, _allocation.Frame.OutgoingArgumentAreaOffset + offset);
        }

        private void StoreOutgoingArgument(LirInstruction instruction, MachineRegister source, AbiLocation location, int size)
        {
            (MachineRegister argumentBase, int offset) = OutgoingArgument(instruction, location);
            StoreToMemory(source, argumentBase, offset, size);
        }

        private void MaterializeOutgoingArgumentAddress(LirInstruction instruction, MachineRegister destination, AbiLocation location)
        {
            (MachineRegister argumentBase, int offset) = OutgoingArgument(instruction, location);
            AddImmediate(destination, argumentBase, offset);
        }

        private bool TryGetCallOperandRegister(LirOperand operand, out MachineRegister register)
        {
            register = MachineRegister.Invalid;
            if (operand.Kind != LirOperandKind.Register || operand.Register is null || _allocation[operand.Register].IsSpilled)
                return false;
            if (_useCallPreservationSources &&
                _allocation.TryGetCallPreservation(_currentInstructionPosition, operand.Register, out CallPreservation preservation))
            {
                if (!preservation.UsesRegister)
                    return false;
                register = preservation.PreservationRegister;
                return true;
            }

            register = _allocation[operand.Register].PhysicalRegister;
            return true;
        }

        private readonly record struct CallArgument(LirOperand Operand, AbiLocation Location, int ValueSize, int RegisterSize);

        private sealed class CallArguments
        {
            public List<CallArgument> Scalars { get; } = new();
            public List<CallArgument> VfpSlots { get; } = new();
            public List<(LirOperand Operand, AbiPlacement Placement)> InMemory { get; } = new();
            public AbiLocation? HiddenReturnBuffer { get; init; }
            public bool NeedsStaging => InMemory.Count != 0 || Scalars.Exists(static argument => argument.Operand.Kind == LirOperandKind.Address);

            public bool Writes(MachineRegister register)
                => HiddenReturnBuffer is AbiLocation buffer && buffer.Kind == AbiLocationKind.Register && buffer.Register == register ||
                   Scalars.Exists(argument => argument.Location.Kind == AbiLocationKind.Register && argument.Location.Register == register) ||
                   InMemory.Exists(argument => argument.Placement.Locations.Any(location => location.Kind == AbiLocationKind.Register && location.Register == register));
        }

        private CallArguments PlaceCallArguments(LirInstruction instruction, int startOperand)
        {
            var cursor = new AbiCursor();
            AbiLocation? hiddenReturnBuffer = null;
            if (instruction.Result is not null && CAbi.RequiresHiddenReturnBuffer(_owner._target, instruction.Result.Type))
                hiddenReturnBuffer = CAbi.AssignHiddenReturnBufferLocation(_owner._target, ref cursor, _owner._allocationOptions.StackArgumentSlotSize);

            var arguments = new CallArguments { HiddenReturnBuffer = hiddenReturnBuffer };
            for (var i = startOperand; i < instruction.Operands.Length; i++)
            {
                var operand = instruction.Operands[i];
                var argumentIndex = i - startOperand;
                var isVariadicUnnamed = instruction.CallSignature is not null
                    && instruction.CallSignature.IsVariadic
                    && argumentIndex >= instruction.CallSignature.Parameters.Length;
                var value = CAbi.ClassifyValue(
                    _owner._target,
                    operand.Type,
                    false,
                    isVariadicUnnamed,
                    instruction.CallSignature?.IsVariadic == true);
                var placement = CAbi.PlaceArgument(value, ref cursor, _owner._allocationOptions.StackArgumentSlotSize);
                if (operand.Kind == LirOperandKind.Segments)
                {
                    if (!placement.KeepsClassification(value))
                        throw Unsupported(instruction, "Aggregate argument segments do not match where the argument travels.");
                    for (var segment = 0; segment < value.Segments.Length; segment++)
                    {
                        var part = operand.Parts[segment];
                        var partLocation = RequireArgumentLocation(placement.Locations[segment], instruction);
                        (IsVfpSlot(partLocation) ? arguments.VfpSlots : arguments.Scalars).Add(new CallArgument(part, partLocation, RegisterSize(part.Type), RegisterSize(part.Type)));
                    }
                    continue;
                }
                if (IsMemoryCallArgument(operand, placement))
                {
                    arguments.InMemory.Add((operand, placement));
                    continue;
                }

                value = placement.Value;
                RequireScalar(operand.Type, instruction);
                if (value.PassingKind != AbiPassingKind.Scalar || value.Segments.Length != 1 || !IsScalarAbiClass(value.Segments[0].RegisterClass))
                    throw Unsupported(instruction, "Unsupported scalar ARM call argument class.");
                var location = RequireArgumentLocation(placement.Locations[0], instruction);
                (IsVfpSlot(location) ? arguments.VfpSlots : arguments.Scalars).Add(new CallArgument(operand, location, Math.Max(1, value.Size), RegisterSize(operand.Type)));
            }

            return arguments;
        }

        private bool IsScalarAbiClass(AbiRegisterClass registerClass)
            => registerClass is AbiRegisterClass.General or AbiRegisterClass.Vector ||
               registerClass == AbiRegisterClass.Floating && !_owner._machineTarget.Is64Bit;

        private bool IsVfpSlot(AbiLocation location)
            => location.Kind == AbiLocationKind.Register && IsArm32VfpRegister(location.Register);

        private AbiLocation RequireArgumentLocation(AbiLocation location, LirInstruction instruction)
            => location.Kind is AbiLocationKind.Register or AbiLocationKind.Stack
                ? location
                : throw Unsupported(instruction, "Invalid call argument ABI location.");

        private bool IsMemoryCallArgument(LirOperand operand, AbiPlacement placement)
            => placement.Value.PassingKind is AbiPassingKind.Indirect or AbiPassingKind.MultiRegister ||
               IsArm32Double(operand.Type) && placement.Value.PassingKind == AbiPassingKind.Scalar ||
               placement.Value.PassingKind == AbiPassingKind.Stack && IsAggregateType(operand.Type);

        private void EmitMemoryCallArgument(LirInstruction instruction, LirOperand operand, AbiPlacement placement)
        {
            var value = placement.Value;
            if (value.PassingKind == AbiPassingKind.Indirect)
            {
                var source = MaterializeOperandStorageAddress(operand, Scratch1, instruction);
                var location = placement.Locations[0];
                if (location.Kind == AbiLocationKind.Register)
                    MoveRegister(location.Register, source, _owner._target.PointerSize);
                else if (location.Kind == AbiLocationKind.Stack)
                    StoreOutgoingArgument(instruction, source, location, _owner._target.PointerSize);
                else
                    throw Unsupported(instruction, "Invalid indirect call argument ABI location.");
                return;
            }

            if (value.PassingKind == AbiPassingKind.MultiRegister || IsArm32Double(operand.Type) && value.PassingKind == AbiPassingKind.Scalar)
            {
                var source = MaterializeOperandStorageAddress(operand, Scratch0, instruction);
                for (var i = 0; i < value.Segments.Length; i++)
                {
                    var segment = value.Segments[i];
                    var location = placement.Locations[i];
                    var width = RawStorageSize(segment.Size);
                    if (location.Kind == AbiLocationKind.Register)
                    {
                        LoadFromMemory(location.Register, source, segment.Offset, width, false, location.RegisterByteOffset);
                    }
                    else if (location.Kind == AbiLocationKind.Stack)
                    {
                        if (IsArm32Double(operand.Type) && segment.Size == 8)
                        {
                            MaterializeOutgoingArgumentAddress(instruction, Scratch1, location);
                            CopyMemory(Scratch1, source, 8);
                            continue;
                        }
                        var staged = segment.RegisterClass == AbiRegisterClass.Vector ? FpScratch1 : Scratch1;
                        LoadFromMemory(staged, source, segment.Offset, width, false);
                        StoreOutgoingArgument(instruction, staged, location, width);
                    }
                    else
                    {
                        throw Unsupported(instruction, "Invalid aggregate call argument segment location.");
                    }
                }
                return;
            }

            MachineRegister stackSource = MaterializeOperandStorageAddress(operand, Scratch1, instruction);
            MaterializeOutgoingArgumentAddress(instruction, Scratch0, placement.Locations[0]);
            CopyMemory(Scratch0, stackSource, value.Size);
        }

        // No value lives in a caller-saved register across an unwind, so any of them can hold the selector while the exception moves into its register
        private void EmitLandingPad(LirInstruction instruction)
        {
            MachineRegister selector = CAbi.LandingPadSelectorRegister(_owner._target);
            if (instruction.Result is not null && GetWritableRegister(instruction.Result, Scratch0) == selector)
            {
                MoveRegister(Scratch0, selector, 4);
                selector = Scratch0;
            }

            EmitCallResult(instruction);
            if (instruction.ParallelCopies is [LirParallelCopy copy])
            {
                MachineRegister destination = GetWritableRegister(copy.Destination, selector);
                MoveRegister(destination, selector, 4);
                StoreWritableRegisterIfSpilled(copy.Destination, destination);
            }
        }

        private void EmitCallResult(LirInstruction instruction)
        {
            if (instruction.Result is null)
                return;

            var aggregate = CAbi.ClassifyValue(_owner._target, instruction.Result.Type, true, false, instruction.CallSignature?.IsVariadic == true);
            if (aggregate.PassingKind == AbiPassingKind.Indirect)
                return;

            if (aggregate.PassingKind == AbiPassingKind.MultiRegister || IsArm32Double(instruction.Result.Type) && aggregate.PassingKind == AbiPassingKind.Scalar)
            {
                var home = MaterializeVirtualRegisterStorageAddress(instruction.Result, Scratch0);
                for (var i = 0; i < aggregate.Segments.Length; i++)
                {
                    var segment = aggregate.Segments[i];
                    StoreToMemory(CAbi.SegmentReturnRegister(aggregate, i), home, segment.Offset, RawStorageSize(segment.Size),
                        CAbi.SegmentReturnRegisterByteOffset(aggregate, i));
                }
                return;
            }

            RequireScalar(instruction.Result.Type, instruction);
            var value = CAbi.ClassifyValue(_owner._target, instruction.Result.Type, true, false);
            if (value.PassingKind != AbiPassingKind.Scalar || value.Segments.Length != 1 || !IsScalarAbiClass(value.Segments[0].RegisterClass))
                throw Unsupported(instruction, "Unsupported scalar ARM call result class.");
            if (IsArm32VfpRegister(CAbi.ReturnRegister(value.Segments[0], 0)))
            {
                StoreVfpSlot(CAbi.ReturnRegister(value.Segments[0], 0), CAbi.ReturnRegisterByteOffset(value.Segments[0], 0), instruction.Result);
                return;
            }
            var destination = GetWritableRegister(
                instruction.Result,
                PreferredScratch(instruction.Result.Type, Scratch0, FpScratch0));
            MoveRegister(destination, CAbi.ReturnRegister(value.Segments[0], 0), RegisterSize(instruction.Result.Type));
            if (!IsFloatType(instruction.Result.Type))
                NormalizeIntegerRegister(destination, instruction.Result.Type);
            StoreWritableRegisterIfSpilled(instruction.Result, destination);
        }

        private bool TryResolveWindowsImportCall(LirOperand callee, out string label)
        {
            label = string.Empty;
            if (_owner._target.OperatingSystem != OperatingSystemKind.Windows ||
                callee.Kind != LirOperandKind.Symbol ||
                callee.Symbol is not FunctionSymbol function ||
                !PeImportTable.Kernel32Imports.Any(import => import.SymbolName == function.Name) ||
                _owner._functionLabels.ContainsKey(function) ||
                _owner._functionLabelsByName.ContainsKey(function.Name))
            {
                return false;
            }

            if (_owner._fileScopeLinkage.IsInternal(function))
                throw new InvalidOperationException($"Undefined internal function '{function.Name}'.");

            label = $"__imp_{_owner.CreateExternalLabel(function.Name)}";
            return true;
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
            _owner.AddExternalFunctionSymbol(function);
            return true;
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
            RequireScalar(instruction.Operands[0].Type, instruction);
            var trueFallsThrough = IsFallthroughTarget(instruction.TrueTarget);
            var falseFallsThrough = IsFallthroughTarget(instruction.FalseTarget);
            if (IsFloatType(instruction.Operands[0].Type))
            {
                var floatingCondition = LoadOperand(instruction.Operands[0], FpScratch0);
                LoadFloatingImmediate(FpScratch1, 0.0, instruction.Operands[0].Type);
                Emit(ArmInstruction.Binary(
                    ArmInstrKind.Fcmp,
                    Reg(ToArmRegister(floatingCondition), RegisterSize(instruction.Operands[0].Type)),
                    Reg(ToArmRegister(FpScratch1), RegisterSize(instruction.Operands[0].Type))));
                if (trueFallsThrough && !falseFallsThrough)
                {
                    EmitConditionalJump(ArmCondition.Eq, LabelOf(instruction.FalseTarget));
                    return;
                }
                EmitConditionalJump(ArmCondition.Ne, LabelOf(instruction.TrueTarget));
                if (!falseFallsThrough)
                    EmitJump(LabelOf(instruction.FalseTarget));
                return;
            }
            var integerCondition = LoadOperand(instruction.Operands[0], Scratch0);
            if (_owner._machineTarget.Is64Bit)
            {
                int conditionSize = RegisterSize(instruction.Operands[0].Type);
                if (trueFallsThrough && !falseFallsThrough)
                {
                    EmitZeroTestJump(integerCondition, conditionSize, nonZero: false, LabelOf(instruction.FalseTarget));
                    return;
                }
                EmitZeroTestJump(integerCondition, conditionSize, nonZero: true, LabelOf(instruction.TrueTarget));
                if (!falseFallsThrough)
                    EmitJump(LabelOf(instruction.FalseTarget));
                return;
            }
            Emit(ArmInstruction.Binary(ArmInstrKind.Cmp, Reg(ToArm(integerCondition), RegisterSize(instruction.Operands[0].Type)), ArmOperand.ImmediateOperand(0)));
            if (trueFallsThrough && !falseFallsThrough)
            {
                EmitConditionalJump(ArmCondition.Eq, LabelOf(instruction.FalseTarget));
                return;
            }
            EmitConditionalJump(ArmCondition.Ne, LabelOf(instruction.TrueTarget));
            if (!falseFallsThrough)
                EmitJump(LabelOf(instruction.FalseTarget));
        }

        private void EmitComparisonBranch(LirInstruction instruction)
        {
            var left = instruction.Operands[0];
            var right = instruction.Operands[1];
            RequireScalar(left.Type, instruction);
            RequireScalar(right.Type, instruction);

            // The selected conditions are all false on unordered operands, so their inverses stay NaN-correct
            var inverted = PrefersInvertedBranch(instruction);
            var branchTarget = LabelOf(inverted ? instruction.FalseTarget : instruction.TrueTarget);

            if (IsFloatType(left.Type) || IsFloatType(right.Type))
            {
                if (!IsFloatType(left.Type) || !IsFloatType(right.Type) || RegisterSize(left.Type) != RegisterSize(right.Type))
                    throw Unsupported(instruction, "Mixed AArch64 floating-point comparison operands require prior conversion.");

                var size = RegisterSize(left.Type);
                var leftRegister = LoadOperand(left, FpScratch1);
                var rightRegister = LoadOperand(right, FpScratch2);
                Emit(ArmInstruction.Binary(
                    ArmInstrKind.Fcmp,
                    Reg(ToArmRegister(leftRegister), size),
                    Reg(ToArmRegister(rightRegister), size)));
                EmitConditionalJump(MaybeInvert(SelectFloatingCondition(instruction.Operator), inverted), branchTarget);
            }
            else
            {
                var size = Math.Max(RegisterSize(left.Type), RegisterSize(right.Type));
                var op = instruction.Operator;
                // The condition follows whichever operand ends up on the left of the compare
                var conditionType = left.Type;
                LirOperand? zeroTested = !_owner._machineTarget.Is64Bit || op is not ("==" or "!=") ? null
                    : IsZeroImmediate(right, size) ? left
                    : IsZeroImmediate(left, size) ? right
                    : null;
                if (zeroTested is not null)
                {
                    EmitZeroTestJump(LoadOperandAtWidth(zeroTested, Scratch1, size), size, nonZero: op == "!=" != inverted, branchTarget);
                }
                else
                {
                    if (_owner._machineTarget.Is64Bit && IsIntegerImmediate(right) &&
                        TryGetCompareImmediate(GetIntegerImmediateBits(right, size * 8), size * 8, out ArmInstrKind compareOpcode, out long compareValue))
                    {
                        Emit(ArmInstruction.Binary(compareOpcode, Reg(ToArm(LoadOperandAtWidth(left, Scratch1, size)), size), ArmOperand.ImmediateOperand(compareValue)));
                    }
                    else if (_owner._machineTarget.Is64Bit && IsIntegerImmediate(left) && !IsIntegerImmediate(right) &&
                        TrySwapComparison(op) is string swappedOperator &&
                        TryGetCompareImmediate(GetIntegerImmediateBits(left, size * 8), size * 8, out ArmInstrKind swappedOpcode, out long swappedValue))
                    {
                        op = swappedOperator;
                        conditionType = right.Type;
                        Emit(ArmInstruction.Binary(swappedOpcode, Reg(ToArm(LoadOperandAtWidth(right, Scratch1, size)), size), ArmOperand.ImmediateOperand(swappedValue)));
                    }
                    else
                    {
                        MachineRegister leftRegister = LoadOperandAtWidth(left, Scratch1, size);
                        MachineRegister rightRegister = LoadOperandAtWidth(right, Scratch2, size);
                        Emit(ArmInstruction.Binary(ArmInstrKind.Cmp, Reg(ToArm(leftRegister), size), Reg(ToArm(rightRegister), size)));
                    }
                    EmitConditionalJump(MaybeInvert(SelectCondition(op, IsSignedIntegerType(conditionType)), inverted), branchTarget);
                }
            }

            if (!inverted && !IsFallthroughTarget(instruction.FalseTarget))
                EmitJump(LabelOf(instruction.FalseTarget));
        }

        private bool IsZeroImmediate(LirOperand operand, int size)
            => IsIntegerImmediate(operand) && GetIntegerImmediateBits(operand, size * 8) == 0;

        /// <summary>Reports whether the true target falls through, so branching on the negated condition removes the jump</summary>
        private bool PrefersInvertedBranch(LirInstruction instruction)
            => IsFallthroughTarget(instruction.TrueTarget) && !IsFallthroughTarget(instruction.FalseTarget);

        private static ArmCondition MaybeInvert(ArmCondition condition, bool invert)
            => invert ? (ArmCondition)((byte)condition ^ 1) : condition;

        private static bool IsComparisonOperator(string op)
            => op is "==" or "!=" or "<" or "<=" or ">" or ">=";

        private void EmitSwitch(LirInstruction instruction)
        {
            if (instruction.Operands.Length != 1)
                throw Unsupported(instruction, "Switch expects one key operand.");
            RequireScalar(instruction.Operands[0].Type, instruction);
            var size = RegisterSize(instruction.Operands[0].Type);
            if (TryEmitSwitchTable(instruction, size))
                return;
            var key = LoadOperand(instruction.Operands[0], Scratch0);
            foreach (var @case in instruction.SwitchCases)
            {
                if (_owner._machineTarget.Is64Bit && IsIntegerImmediate(@case.Value) &&
                    TryGetCompareImmediate(GetIntegerImmediateBits(@case.Value, size * 8), size * 8, out var compareOpcode, out var compareValue))
                {
                    Emit(ArmInstruction.Binary(compareOpcode, Reg(ToArm(key), size), ArmOperand.ImmediateOperand(compareValue)));
                }
                else
                {
                    LoadImmediate(Scratch1, ImmediateToInt64(@case.Value), size);
                    Emit(ArmInstruction.Binary(ArmInstrKind.Cmp, Reg(ToArm(key), size), Reg(ToArm(Scratch1), size)));
                }
                EmitConditionalJump(ArmCondition.Eq, LabelOf(@case.Target));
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

            var index = LoadOperand(instruction.Operands[0], Scratch0);
            if (plan.Minimum != 0)
            {
                var subtract = true;
                if (TryGetAddSubImmediate(MaskIntegerBits(unchecked((ulong)plan.Minimum), size * 8), size * 8, ref subtract, out var bias))
                {
                    Emit(ArmInstruction.Ternary(
                        subtract ? ArmInstrKind.Sub : ArmInstrKind.Add,
                        Reg(ToArm(Scratch0), size),
                        Reg(ToArm(index), size),
                        ArmOperand.ImmediateOperand(bias)));
                }
                else
                {
                    LoadImmediate(Scratch1, plan.Minimum, size);
                    Emit(ArmInstruction.Ternary(ArmInstrKind.Sub, Reg(ToArm(Scratch0), size), Reg(ToArm(index), size), Reg(ToArm(Scratch1), size)));
                }
                index = Scratch0;
                InvalidateIntegerRepresentation(Scratch0);
            }

            Emit(ArmInstruction.Binary(ArmInstrKind.Cmp, Reg(ToArm(index), size), ArmOperand.ImmediateOperand(plan.Targets.Length - 1)));
            EmitConditionalJump(ArmCondition.Hi, LabelOf(instruction.Target));

            // uxtw takes the low half of a 32-bit selector, which the range check above has already bounded
            MaterializeSymbolAddress(_owner.CreateJumpTable(targetLabels), Scratch1);
            Emit(ArmInstruction.Binary(
                ArmInstrKind.Ldrsw,
                Reg(ToArm(Scratch2), 8),
                ArmOperand.Memory(
                    ToArm(Scratch1),
                    0,
                    4,
                    ArmAddressingMode.Offset,
                    ToArm(index),
                    ArmShiftKind.Lsl,
                    2,
                    size == 8 ? ArmExtendKind.Uxtx : ArmExtendKind.Uxtw)));
            Emit(ArmInstruction.Ternary(ArmInstrKind.Add, Reg(ToArm(Scratch2), 8), Reg(ToArm(Scratch1), 8), Reg(ToArm(Scratch2), 8)));
            Emit(ArmInstruction.Unary(ArmInstrKind.Br, Reg(ToArm(Scratch2), 8)));
            InvalidateIntegerRepresentation(Scratch2);
            return true;
        }

        private void EmitReturn(LirInstruction instruction)
        {
            if (instruction.Operands.Length == 1 && instruction.Operands[0].Kind == LirOperandKind.Segments)
            {
                MoveReturnSegments(instruction);
            }
            else if (instruction.Operator.Length == 0 && instruction.Operands.Length != 0 && !IsVoid(instruction.Operands[0].Type))
            {
                var operand = instruction.Operands[0];
                var returnType = _function.Symbol?.FunctionType?.ReturnType ?? operand.Type;
                var value = CAbi.ClassifyValue(_owner._target, returnType, true, false, _function.Symbol?.FunctionType?.IsVariadic == true);

                if (value.PassingKind == AbiPassingKind.Indirect)
                {
                    var source = MaterializeOperandStorageAddress(operand, Scratch1, instruction);
                    LoadFromMemory(Scratch0, _allocation.Frame.HiddenReturnBufferOffset, _owner._target.PointerSize, false);
                    CopyMemory(Scratch0, source, value.Size);
                    LeaveFunction();
                    return;
                }

                if (value.PassingKind == AbiPassingKind.MultiRegister || IsArm32Double(returnType) && value.PassingKind == AbiPassingKind.Scalar)
                {
                    var source = MaterializeOperandStorageAddress(operand, Scratch0, instruction);
                    for (var i = 0; i < value.Segments.Length; i++)
                    {
                        var segment = value.Segments[i];
                        LoadFromMemory(CAbi.SegmentReturnRegister(value, i), source, segment.Offset, RawStorageSize(segment.Size), false,
                            CAbi.SegmentReturnRegisterByteOffset(value, i));
                    }

                    LeaveFunction();
                    return;
                }

                RequireScalar(operand.Type, instruction);
                if (value.PassingKind != AbiPassingKind.Scalar || value.Segments.Length != 1 || !IsScalarAbiClass(value.Segments[0].RegisterClass))
                    throw Unsupported(instruction, "Unsupported scalar ARM return class.");
                if (IsArm32VfpRegister(CAbi.ReturnRegister(value.Segments[0], 0)))
                    LoadVfpSlot(CAbi.ReturnRegister(value.Segments[0], 0), CAbi.ReturnRegisterByteOffset(value.Segments[0], 0), operand, instruction);
                else
                    LoadOperandIntoAs(operand, CAbi.ReturnRegister(value.Segments[0], 0), returnType, instruction);
            }

            LeaveFunction();
        }

        private void MoveReturnSegments(LirInstruction instruction)
        {
            var functionType = _function.Symbol!.FunctionType!;
            var value = CAbi.ClassifyValue(_owner._target, functionType.ReturnType, true, false, functionType.IsVariadic);
            var parts = new List<LirOperand>();
            var destinations = new List<MachineRegister>();
            var sources = new List<MachineRegister>();
            for (var i = 0; i < instruction.Operands[0].Parts.Length; i++)
            {
                var part = instruction.Operands[0].Parts[i];
                var destination = CAbi.SegmentReturnRegister(value, i);
                if (IsArm32VfpRegister(destination))
                {
                    LoadVfpSlot(destination, CAbi.SegmentReturnRegisterByteOffset(value, i), part, instruction);
                    continue;
                }

                parts.Add(part);
                destinations.Add(destination);
                sources.Add(_allocation.TryGetPhysicalRegister(part, out var register) ? register : MachineRegister.Invalid);
            }

            foreach (var (move, from, to) in RegisterMoveSequencer.Order(destinations, sources, register => IsVectorRegister(register) ? FpScratch0 : Scratch0))
            {
                if (from != MachineRegister.Invalid)
                    MoveRegister(to, from, move < 0 ? _owner._target.RegisterSize : RegisterSize(parts[move].Type));
                else
                    LoadOperandIntoAs(parts[move], to, parts[move].Type, instruction);
            }
        }

        private void EmitReturnBuffer(LirInstruction instruction)
        {
            var destination = GetWritableRegister(instruction.Result!, Scratch0);
            LoadFromMemory(destination, _allocation.Frame.HiddenReturnBufferOffset, _owner._target.PointerSize, false);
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
            EmitEpilogue();
            EmitReturnInstruction();
        }

        private void EmitReturnInstruction()
            => Emit(ArmInstruction.Unary(
                _owner._machineTarget.Is64Bit ? ArmInstrKind.Ret : ArmInstrKind.Bx,
                Reg(_owner._machineTarget.Is64Bit ? ArmRegister.X30 : ArmRegister.Lr, _owner._target.PointerSize)));

        private void EmitEpilogue()
        {
            if (_allocation.Frame.HasDynamicStack)
                MoveStackPointer(StackPointerArm, FrameBaseArm);
            if (!_owner._machineTarget.Is64Bit)
            {
                LoadRegister(Scratch3, _scratchSaveOffset + 12, 4);
                LoadRegister(Scratch2, _scratchSaveOffset + 8, 4);
                LoadRegister(Scratch1, _scratchSaveOffset + 4, 4);
                LoadRegister(Scratch0, _scratchSaveOffset, 4);
            }
            TransferSavedRegisters(store: false);
            if (_allocation.Frame.HasDynamicStack)
            {
                EmitMemoryLoad(ToArmRegister(TargetRegisterInfo.FrameBaseRegister(_owner._target)), StackPointerArm,
                    _allocation.Frame.FrameBaseSaveOffset, _owner._target.PointerSize, false);
            }
            AdjustStack(_totalFrameSize);
        }

        private void TransferSavedRegisters(bool store)
        {
            List<(ArmRegister Register, int Offset, int Size)> saves = _allocation.Frame.SavedRegisterOffsets
                .Select(pair => (Register: ToArmRegister(pair.Key), Offset: pair.Value, Size: RegisterSaveSize(pair.Key)))
                .ToList();
            if (_hasCalls)
                saves.Add((_owner._machineTarget.Is64Bit ? ArmRegister.X30 : ArmRegister.Lr, _lrSaveOffset, _owner._target.PointerSize));
            saves.Sort(static (left, right) => left.Offset.CompareTo(right.Offset));

            for (var i = 0; i < saves.Count; i++)
            {
                (ArmRegister register, int offset, int size) = saves[i];
                if (_owner._machineTarget.Is64Bit && i + 1 < saves.Count && size is 8 or 16 &&
                    saves[i + 1].Size == size && saves[i + 1].Offset == offset + size &&
                    ArmRegisters.IsVector(saves[i + 1].Register) == ArmRegisters.IsVector(register) &&
                    offset % size == 0 && offset / size is >= -64 and <= 63)
                {
                    Emit(ArmInstruction.Ternary(
                        store ? ArmInstrKind.Stp : ArmInstrKind.Ldp,
                        Reg(register, size),
                        Reg(saves[i + 1].Register, size),
                        ArmOperand.Memory(FrameBaseArm, offset, size)));
                    i++;
                    continue;
                }

                if (store)
                    StoreArmRegister(register, offset, size);
                else
                    LoadArmRegister(register, offset, size);
            }

            if (!store)
                return;
            foreach ((ArmRegister register, int offset, _) in saves)
                RecordUnwindStep(UnwindStepKind.Save, FromArm(register), offset);
        }

        private void EmitParallelCopy(LirInstruction instruction)
        {
            var copies = instruction.ParallelCopies.Where(_allocation.RequiresPhysicalParallelCopy).ToArray();
            if (_wideTempOffset >= 0)
                copies = EmitWideParallelCopies(copies, instruction);
            if (copies.Length == 0)
                return;
            foreach (var copy in copies)
            {
                RequireScalar(copy.Destination.Type, instruction);
                RequireScalar(copy.Source.Type, instruction);
            }

            if (copies.Length == 1)
            {
                EmitDirectParallelCopy(copies[0], instruction);
                return;
            }

            if (_allocation.TryOrderParallelCopies(copies, out var ordered))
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
                        MoveRegister(to, from, RegisterSize(copies[copy].Destination.Type));
                }
                return;
            }

            var cursor = 0;
            foreach (var copy in copies)
            {
                var size = RegisterSize(copy.Destination.Type);
                var source = LoadOperandAs(
                    copy.Source,
                    copy.Destination.Type,
                    PreferredScratch(copy.Destination.Type, Scratch0, FpScratch0),
                    instruction);
                StoreToMemory(source, _backendTempOffset + cursor, size);
                cursor += AlignUp(size, _owner._allocationOptions.SpillSlotAlignment);
            }

            cursor = 0;
            foreach (var copy in copies)
            {
                var size = RegisterSize(copy.Destination.Type);
                var destination = GetWritableRegister(
                    copy.Destination,
                    PreferredScratch(copy.Destination.Type, Scratch0, FpScratch0));
                LoadFromMemory(destination, _backendTempOffset + cursor, size, IsSignedIntegerType(copy.Destination.Type));
                if (!IsFloatType(copy.Destination.Type))
                    NormalizeIntegerRegister(destination, copy.Destination.Type);
                StoreWritableRegisterIfSpilled(copy.Destination, destination);
                cursor += AlignUp(size, _owner._allocationOptions.SpillSlotAlignment);
            }
        }

        private void EmitDirectParallelCopy(LirParallelCopy copy, LirInstruction instruction)
        {
            var destination = GetWritableRegister(
                copy.Destination,
                PreferredScratch(copy.Destination.Type, Scratch0, FpScratch0));
            LoadOperandIntoAs(copy.Source, destination, copy.Destination.Type, instruction);
            StoreWritableRegisterIfSpilled(copy.Destination, destination);
        }

        private MachineRegister LoadOperandAs(LirOperand operand, QualifiedType targetType, MachineRegister scratch, LirInstruction instruction)
        {
            RequireScalar(operand.Type, instruction);
            RequireScalar(targetType, instruction);

            if (UsesFloatingRegisters(targetType))
            {
                if (!IsVectorRegister(scratch))
                    throw Unsupported(instruction, "Floating-point conversion requires a vector scratch register.");
                if (UsesFloatingRegisters(operand.Type))
                {
                    if (RegisterSize(operand.Type) == RegisterSize(targetType))
                        return LoadOperand(operand, scratch);

                    var narrowed = LoadOperand(operand, FpScratch1);
                    Emit(ArmInstruction.Binary(
                        ArmInstrKind.Fcvt,
                        Reg(ToArmRegister(scratch), RegisterSize(targetType)),
                        Reg(ToArmRegister(narrowed), RegisterSize(operand.Type))));
                    return scratch;
                }

                var integerSource = LoadOperand(operand, Scratch1);
                Emit(ArmInstruction.Binary(
                    IsUnsignedIntegerType(operand.Type) || IsPointerLike(operand.Type) ? ArmInstrKind.Ucvtf : ArmInstrKind.Scvtf,
                    Reg(ToArmRegister(scratch), RegisterSize(targetType)),
                    Reg(ToArm(integerSource), RegisterSize(operand.Type))));
                return scratch;
            }

            if (UsesFloatingRegisters(operand.Type))
            {
                if (IsVectorRegister(scratch))
                    throw Unsupported(instruction, "Floating-to-integer conversion requires a general scratch register.");
                var floatingSource = LoadOperand(operand, FpScratch1);
                Emit(ArmInstruction.Binary(
                    IsUnsignedIntegerType(targetType) || IsPointerLike(targetType) ? ArmInstrKind.Fcvtzu : ArmInstrKind.Fcvtzs,
                    Reg(ToArm(scratch), RegisterSize(targetType)),
                    Reg(ToArmRegister(floatingSource), RegisterSize(operand.Type))));
                NormalizeIntegerRegister(scratch, targetType);
                return scratch;
            }

            var source = LoadOperand(operand, scratch);
            var required = ConversionRepresentation(operand.Type, targetType);
            if (!required.IsKnown || IntegerRepresentationSatisfies(KnownIntegerRepresentation(source, operand.Type), required))
                return source;
            if (source != scratch)
                MoveRegister(scratch, source, RegisterSize(targetType));
            ExtendIntegerRegister(scratch, required);
            return scratch;
        }

        private void LoadOperandIntoAs(LirOperand operand, MachineRegister destination, QualifiedType targetType, LirInstruction instruction)
        {
            // The destination is being defined here, so it doubles as the staging register
            var source = LoadOperandAs(operand, targetType, destination, instruction);
            MoveRegister(destination, source, RegisterSize(targetType));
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
                    if (UsesFloatingRegisters(operand.Type))
                    {
                        LoadFloatingImmediate(preferred, operand.Immediate, operand.Type);
                        return preferred;
                    }
                    if (IsFloat32(operand.Type))
                    {
                        LoadImmediate(preferred, BitConverter.SingleToInt32Bits(Convert.ToSingle(operand.Immediate, CultureInfo.InvariantCulture)), 4);
                        return preferred;
                    }
                    LoadImmediate(preferred, ConvertIntegerConstant(operand.Immediate), RegisterSize(operand.Type));
                    NormalizeIntegerRegister(preferred, operand.Type);
                    return preferred;
                case LirOperandKind.StackSlot:
                    if (operand.StackSlot is null)
                        throw new InvalidOperationException("Stack-slot operand has no stack slot.");
                    if (!_allocation.Frame.StackSlotOffsets.TryGetValue(operand.StackSlot, out var offset))
                        throw new InvalidOperationException($"Missing stack slot offset for {operand.StackSlot.Name}.");
                    LoadFromMemory(preferred, offset, SizeOf(operand.Type), IsSignedIntegerType(operand.Type));
                    if (!IsFloatType(operand.Type))
                        NormalizeIntegerRegister(preferred, operand.Type);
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
                    if (UsesFloatingRegisters(operand.Type))
                        LoadFloatingImmediate(preferred, 0.0, operand.Type);
                    else
                        LoadImmediate(preferred, 0, RegisterSize(operand.Type));
                    return preferred;
                default:
                    throw new NotSupportedException($"Cannot load LIR operand kind {operand.Kind} into a register.");
            }
        }

        private MachineRegister LoadVirtualRegister(LirVirtualRegister register, MachineRegister preferred)
        {
            RequireScalar(register.Type, null);
            var allocation = _allocation[register];
            if (!allocation.IsSpilled)
            {
                if (_useCallPreservationSources &&
                    _allocation.TryGetCallPreservation(_currentInstructionPosition, register, out var preservation))
                {
                    if (preservation.UsesRegister)
                        return preservation.PreservationRegister;
                    LoadFromMemory(preferred, preservation.StackOffset, SizeOf(register.Type), IsSignedIntegerType(register.Type));
                    if (!IsFloatType(register.Type))
                        NormalizeIntegerRegister(preferred, register.Type);
                    return preferred;
                }
                return allocation.PhysicalRegister;
            }
            LoadFromMemory(preferred, allocation.StackOffset, SizeOf(register.Type), IsSignedIntegerType(register.Type));
            if (!IsFloatType(register.Type))
                NormalizeIntegerRegister(preferred, register.Type);
            return preferred;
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

            var allocation = _allocation[register];
            if (!allocation.IsSpilled)
                throw new NotSupportedException($"Virtual register {register.Name} must be stack-backed.");
            return allocation.StackOffset;
        }

        private MachineRegister MaterializeOperandStorageAddress(LirOperand operand, MachineRegister destination, LirInstruction instruction)
        {
            switch (operand.Kind)
            {
                case LirOperandKind.Register:
                    if (operand.Register is null)
                        throw Unsupported(instruction, "Register operand has no register.");
                    return MaterializeVirtualRegisterStorageAddress(operand.Register, destination);
                case LirOperandKind.StackSlot:
                    if (operand.StackSlot is null || !_allocation.Frame.StackSlotOffsets.TryGetValue(operand.StackSlot, out var slotOffset))
                        throw Unsupported(instruction, "Stack-slot operand has no offset.");
                    AddImmediate(destination, FrameBase, slotOffset);
                    return destination;
                case LirOperandKind.Address:
                    if (operand.Address is null)
                        throw Unsupported(instruction, "Address operand has no address.");
                    MaterializeAddress(operand.Address, destination);
                    return destination;
                case LirOperandKind.Immediate when IsWideScalar(operand.Type):
                    {
                        var value = IsArm32Double(operand.Type)
                            ? BitConverter.DoubleToInt64Bits(Convert.ToDouble(operand.Immediate, CultureInfo.InvariantCulture))
                            : ConvertIntegerConstant(operand.Immediate);
                        LoadImmediate(Scratch4, unchecked((uint)value), 4);
                        StoreToMemory(Scratch4, _wideTempOffset + WideConstantOffset, 4);
                        LoadImmediate(Scratch4, unchecked((uint)(value >> 32)), 4);
                        StoreToMemory(Scratch4, _wideTempOffset + WideConstantOffset + 4, 4);
                        AddImmediate(destination, FrameBase, _wideTempOffset + WideConstantOffset);
                        return destination;
                    }
                default:
                    throw Unsupported(instruction, $"Cannot take the storage address of LIR operand kind {operand.Kind}.");
            }
        }

        private static int RawStorageSize(int size)
            => size <= 1 ? 1 : size <= 2 ? 2 : size <= 4 ? 4 : 8;

        /// <summary>Gets where an argument the ABI passed by reference actually lives</summary>
        private MachineRegister IncomingIndirectArgumentAddress(AbiLocation location, MachineRegister scratch, LirInstruction instruction)
        {
            if (location.Kind == AbiLocationKind.Register)
                return location.Register;
            if (location.Kind != AbiLocationKind.Stack)
                throw Unsupported(instruction, "Invalid indirect argument ABI location.");

            LoadFromMemory(scratch, IncomingStackOffset(location.StackByteOffset(_owner._allocationOptions.StackArgumentSlotSize)), _owner._target.PointerSize, false);
            return scratch;
        }

        private void EmitAggregateCopy(LirVirtualRegister destination, LirOperand source, LirInstruction instruction)
        {
            var destinationAddress = MaterializeVirtualRegisterStorageAddress(destination, Scratch0);
            var sourceAddress = MaterializeOperandStorageAddress(source, Scratch1, instruction);
            CopyMemory(destinationAddress, sourceAddress, SizeOf(destination.Type));
        }

        private MachineRegister GetWritableRegister(LirVirtualRegister register, MachineRegister scratch)
        {
            RequireScalar(register.Type, null);
            var allocation = _allocation[register];
            return allocation.IsSpilled ? scratch : allocation.PhysicalRegister;
        }

        private void StoreWritableRegisterIfSpilled(LirVirtualRegister register, MachineRegister source)
        {
            var allocation = _allocation[register];
            if (allocation.IsSpilled)
                StoreToMemory(source, allocation.StackOffset, Math.Min(RegisterSize(register.Type), SizeOf(register.Type)));
        }

        private void LoadFloatingImmediate(MachineRegister destination, object? value, QualifiedType type)
        {
            RequireScalar(type, null);
            if (!IsVectorRegister(destination))
                throw new NotSupportedException("Floating-point values require an AArch64 vector register.");

            if (IsFloat32(type))
            {
                var raw = BitConverter.SingleToInt32Bits(Convert.ToSingle(value, CultureInfo.InvariantCulture));
                LoadImmediate(Scratch0, raw, 4);
                MoveRegister(destination, Scratch0, 4);
                return;
            }

            var raw64 = BitConverter.DoubleToInt64Bits(Convert.ToDouble(value, CultureInfo.InvariantCulture));
            LoadImmediate(Scratch0, raw64, 8);
            MoveRegister(destination, Scratch0, 8);
        }

        private void MaterializeAddress(LirAddress address, MachineRegister destination)
        {
            var parts = BuildAddress(address, destination, destination == Scratch2 ? Scratch3 : Scratch2);
            if (parts.BaseRegister != destination || parts.Offset != 0)
                AddImmediate(destination, parts.BaseRegister, parts.Offset);
        }

        private AddressParts BuildAddress(LirAddress address, MachineRegister scratchBase, MachineRegister scratchIndex)
        {
            switch (address.Kind)
            {
                case LirAddressKind.StackSlot:
                    if (address.StackSlot is null || !_allocation.Frame.StackSlotOffsets.TryGetValue(address.StackSlot, out var stackOffset))
                        throw new InvalidOperationException("Missing stack slot offset.");
                    return new AddressParts(FrameBase, stackOffset);
                case LirAddressKind.Symbol:
                    if (address.Symbol is null)
                        throw new InvalidOperationException("Symbol address has no symbol.");
                    MaterializeSymbolAddress(_owner.GetSymbolLabel(address.Symbol), scratchBase);
                    return new AddressParts(scratchBase, 0);
                case LirAddressKind.Indirect:
                    if (address.BaseOperand is null)
                        throw new InvalidOperationException("Indirect address has no base operand.");
                    return new AddressParts(LoadOperand(address.BaseOperand, scratchBase), 0);
                case LirAddressKind.Field:
                    if (address.BaseAddress is null)
                        throw new InvalidOperationException("Field address has no base address.");
                    var fieldBase = BuildAddress(address.BaseAddress, scratchBase, scratchIndex);
                    return new AddressParts(fieldBase.BaseRegister, checked(fieldBase.Offset + address.Displacement));
                case LirAddressKind.Element:
                    if (address.BaseAddress is null)
                        throw new InvalidOperationException("Element address has no base address.");
                    var elementBase = BuildAddress(address.BaseAddress, scratchBase, scratchIndex);
                    if (address.Index is null)
                        return elementBase;
                    var scale = Math.Max(1, address.Scale);
                    if (IsIntegerImmediate(address.Index) &&
                        TryGetConstantElementOffset(address.Index, scale, elementBase.Offset, out var constantOffset))
                    {
                        return new AddressParts(elementBase.BaseRegister, constantOffset);
                    }

                    var index = ExtendOperandToWidth(
                        LoadOperand(address.Index, scratchIndex),
                        address.Index.Type,
                        _owner._target.PointerSize * 8,
                        scratchIndex);
                    var indexShift = 0;
                    if (scale != 1)
                    {
                        // A power of two rides along in the shifted register operand of the add below
                        if (_owner._machineTarget.Is64Bit && IsPowerOfTwo(scale))
                        {
                            indexShift = Log2(scale);
                        }
                        else
                        {
                            if (index != scratchIndex)
                            {
                                MoveRegister(scratchIndex, index, _owner._target.RegisterSize);
                                index = scratchIndex;
                            }
                            ScaleIndex(index, scale, SelectAddressScratch(ToArm(index), ToArm(scratchBase)));
                        }
                    }
                    if (elementBase.Offset != 0)
                    {
                        AddImmediate(scratchBase, elementBase.BaseRegister, elementBase.Offset);
                        elementBase = new AddressParts(scratchBase, 0);
                    }
                    InvalidateIntegerRepresentation(scratchBase);
                    Emit(ArmInstruction.Ternary(
                        ArmInstrKind.Add,
                        Reg(ToArm(scratchBase), _owner._target.PointerSize),
                        Reg(ToArm(elementBase.BaseRegister), _owner._target.PointerSize),
                        indexShift == 0
                            ? Reg(ToArm(index), _owner._target.PointerSize)
                            : ArmOperand.ShiftedRegister(ToArm(index), ArmShiftKind.Lsl, indexShift, _owner._target.PointerSize)));
                    return new AddressParts(scratchBase, 0);
                default:
                    throw new NotSupportedException($"Unsupported LIR address kind {address.Kind}.");
            }
        }

        // A constant index is displacement, not arithmetic, as long as it still fits the offset field
        private static bool TryGetConstantElementOffset(LirOperand index, int scale, int baseOffset, out int offset)
        {
            offset = 0;
            var scaled = ImmediateToInt64(index) * scale + baseOffset;
            if (scaled < int.MinValue || scaled > int.MaxValue)
                return false;
            offset = (int)scaled;
            return true;
        }

        private void ScaleIndex(MachineRegister index, int scale, MachineRegister scratch)
        {
            if (scale == 1)
                return;
            if (IsPowerOfTwo(scale))
            {
                InvalidateIntegerRepresentation(index);
                Emit(ArmInstruction.Ternary(
                    ArmInstrKind.Lsl,
                    Reg(ToArm(index),
                    _owner._target.PointerSize),
                    Reg(ToArm(index),
                    _owner._target.PointerSize),
                    ArmOperand.ImmediateOperand(Log2(scale))));
                return;
            }
            LoadImmediate(scratch, scale, _owner._target.PointerSize);
            InvalidateIntegerRepresentation(index);
            Emit(ArmInstruction.Ternary(
                ArmInstrKind.Mul,
                Reg(ToArm(index),
                _owner._target.PointerSize),
                Reg(ToArm(index),
                _owner._target.PointerSize),
                Reg(ToArm(scratch),
                _owner._target.PointerSize)));
        }

        private void CopyMemory(MachineRegister destination, MachineRegister source, int size)
        {
            if (size <= 0 || destination == source)
                return;

            const int inlineThreshold = 64;
            if (size <= inlineThreshold)
            {
                EmitInlineMemoryCopy(destination, source, size);
                return;
            }

            PrepareBlockCopyPointers(destination, source);
            LoadImmediate(Scratch1, size, _owner._target.RegisterSize);
            LoadImmediate(Scratch0, _owner._target.RegisterSize - 1, _owner._target.RegisterSize);

            var byteLoop = _owner.CreateLocalLabel(_functionLabel + "_memcpy_byte_loop");
            var alignLoop = _owner.CreateLocalLabel(_functionLabel + "_memcpy_align_loop");
            var wordLoop = _owner.CreateLocalLabel(_functionLabel + "_memcpy_word_loop");
            var done = _owner.CreateLocalLabel(_functionLabel + "_memcpy_done");
            var registerSize = _owner._target.RegisterSize;

            Emit(ArmInstruction.Ternary(
                ArmInstrKind.Eor,
                Reg(ToArm(Scratch2), registerSize),
                Reg(ToArm(Scratch3), registerSize),
                Reg(ToArm(Scratch4), registerSize)));
            Emit(ArmInstruction.Ternary(
                ArmInstrKind.And,
                Reg(ToArm(Scratch2), registerSize),
                Reg(ToArm(Scratch2), registerSize),
                Reg(ToArm(Scratch0), registerSize)));
            Emit(ArmInstruction.Binary(ArmInstrKind.Cmp, Reg(ToArm(Scratch2), registerSize), ArmOperand.ImmediateOperand(0)));
            EmitConditionalJump(ArmCondition.Ne, byteLoop);

            _owner._text.DefineLabel(alignLoop);
            Emit(ArmInstruction.Ternary(
                ArmInstrKind.And,
                Reg(ToArm(Scratch2), registerSize),
                Reg(ToArm(Scratch3), registerSize),
                Reg(ToArm(Scratch0), registerSize)));
            Emit(ArmInstruction.Binary(ArmInstrKind.Cmp, Reg(ToArm(Scratch2), registerSize), ArmOperand.ImmediateOperand(0)));
            EmitConditionalJump(ArmCondition.Eq, wordLoop);
            LoadFromMemory(Scratch2, Scratch4, 0, 1, false);
            StoreToMemory(Scratch2, Scratch3, 0, 1);
            AddImmediate(Scratch4, Scratch4, 1);
            AddImmediate(Scratch3, Scratch3, 1);
            AddImmediate(Scratch1, Scratch1, -1);
            Emit(ArmInstruction.Binary(ArmInstrKind.Cmp, Reg(ToArm(Scratch1), registerSize), ArmOperand.ImmediateOperand(0)));
            EmitConditionalJump(ArmCondition.Ne, alignLoop);
            EmitJump(done);

            _owner._text.DefineLabel(wordLoop);
            Emit(ArmInstruction.Binary(ArmInstrKind.Cmp, Reg(ToArm(Scratch1), registerSize), ArmOperand.ImmediateOperand(registerSize)));
            EmitConditionalJump(ArmCondition.Lo, byteLoop);
            LoadFromMemory(Scratch2, Scratch4, 0, registerSize, false);
            StoreToMemory(Scratch2, Scratch3, 0, registerSize);
            AddImmediate(Scratch4, Scratch4, registerSize);
            AddImmediate(Scratch3, Scratch3, registerSize);
            AddImmediate(Scratch1, Scratch1, -registerSize);
            EmitJump(wordLoop);

            _owner._text.DefineLabel(byteLoop);
            Emit(ArmInstruction.Binary(ArmInstrKind.Cmp, Reg(ToArm(Scratch1), registerSize), ArmOperand.ImmediateOperand(0)));
            EmitConditionalJump(ArmCondition.Eq, done);
            LoadFromMemory(Scratch2, Scratch4, 0, 1, false);
            StoreToMemory(Scratch2, Scratch3, 0, 1);
            AddImmediate(Scratch4, Scratch4, 1);
            AddImmediate(Scratch3, Scratch3, 1);
            AddImmediate(Scratch1, Scratch1, -1);
            Emit(ArmInstruction.Binary(ArmInstrKind.Cmp, Reg(ToArm(Scratch1), registerSize), ArmOperand.ImmediateOperand(0)));
            EmitConditionalJump(ArmCondition.Ne, byteLoop);

            _owner._text.DefineLabel(done);
        }

        private void PrepareBlockCopyPointers(MachineRegister destination, MachineRegister source)
        {
            if (destination == Scratch4 && source == Scratch3)
            {
                MoveRegister(Scratch2, Scratch3, _owner._target.RegisterSize);
                MoveRegister(Scratch3, Scratch4, _owner._target.RegisterSize);
                MoveRegister(Scratch4, Scratch2, _owner._target.RegisterSize);
                return;
            }

            if (source == Scratch3)
            {
                MoveRegister(Scratch4, source, _owner._target.RegisterSize);
                MoveRegister(Scratch3, destination, _owner._target.RegisterSize);
                return;
            }

            MoveRegister(Scratch3, destination, _owner._target.RegisterSize);
            MoveRegister(Scratch4, source, _owner._target.RegisterSize);
        }

        private void EmitInlineMemoryCopy(MachineRegister destination, MachineRegister source, int size)
        {
            var offset = 0;
            while (size - offset >= _owner._target.RegisterSize)
            {
                LoadFromMemory(Scratch2, source, offset, _owner._target.RegisterSize, false);
                StoreToMemory(Scratch2, destination, offset, _owner._target.RegisterSize);
                offset += _owner._target.RegisterSize;
            }
            while (size - offset >= 4)
            {
                LoadFromMemory(Scratch2, source, offset, 4, false);
                StoreToMemory(Scratch2, destination, offset, 4);
                offset += 4;
            }
            while (size - offset >= 2)
            {
                LoadFromMemory(Scratch2, source, offset, 2, false);
                StoreToMemory(Scratch2, destination, offset, 2);
                offset += 2;
            }
            while (offset < size)
            {
                LoadFromMemory(Scratch2, source, offset, 1, false);
                StoreToMemory(Scratch2, destination, offset, 1);
                offset++;
            }
        }

        private void ZeroMemory(MachineRegister destination, int size)
        {
            if (size <= 0)
                return;

            const int inlineThreshold = 64;
            if (size <= inlineThreshold)
            {
                EmitInlineZeroMemory(destination, size);
                return;
            }

            var pointer = destination == Scratch3 ? Scratch4 : Scratch3;
            MoveRegister(pointer, destination, _owner._target.RegisterSize);
            LoadImmediate(Scratch1, size, _owner._target.RegisterSize);
            LoadImmediate(Scratch0, _owner._target.RegisterSize - 1, _owner._target.RegisterSize);
            var registerSize = _owner._target.RegisterSize;

            var alignLoop = _owner.CreateLocalLabel(_functionLabel + "_memzero_align_loop");
            var wordLoop = _owner.CreateLocalLabel(_functionLabel + "_memzero_word_loop");
            var byteLoop = _owner.CreateLocalLabel(_functionLabel + "_memzero_byte_loop");
            var done = _owner.CreateLocalLabel(_functionLabel + "_memzero_done");

            _owner._text.DefineLabel(alignLoop);
            Emit(ArmInstruction.Ternary(
                ArmInstrKind.And,
                Reg(ToArm(Scratch2), registerSize),
                Reg(ToArm(pointer), registerSize),
                Reg(ToArm(Scratch0), registerSize)));
            Emit(ArmInstruction.Binary(ArmInstrKind.Cmp, Reg(ToArm(Scratch2), registerSize), ArmOperand.ImmediateOperand(0)));
            EmitConditionalJump(ArmCondition.Eq, wordLoop);
            LoadImmediate(Scratch2, 0, registerSize);
            StoreToMemory(Scratch2, pointer, 0, 1);
            AddImmediate(pointer, pointer, 1);
            AddImmediate(Scratch1, Scratch1, -1);
            Emit(ArmInstruction.Binary(ArmInstrKind.Cmp, Reg(ToArm(Scratch1), registerSize), ArmOperand.ImmediateOperand(0)));
            EmitConditionalJump(ArmCondition.Ne, alignLoop);
            EmitJump(done);

            _owner._text.DefineLabel(wordLoop);
            LoadImmediate(Scratch0, 0, registerSize);
            Emit(ArmInstruction.Binary(ArmInstrKind.Cmp, Reg(ToArm(Scratch1), registerSize), ArmOperand.ImmediateOperand(registerSize)));
            EmitConditionalJump(ArmCondition.Lo, byteLoop);
            StoreToMemory(Scratch0, pointer, 0, registerSize);
            AddImmediate(pointer, pointer, registerSize);
            AddImmediate(Scratch1, Scratch1, -registerSize);
            EmitJump(wordLoop);

            _owner._text.DefineLabel(byteLoop);
            Emit(ArmInstruction.Binary(ArmInstrKind.Cmp, Reg(ToArm(Scratch1), registerSize), ArmOperand.ImmediateOperand(0)));
            EmitConditionalJump(ArmCondition.Eq, done);
            StoreToMemory(Scratch0, pointer, 0, 1);
            AddImmediate(pointer, pointer, 1);
            AddImmediate(Scratch1, Scratch1, -1);
            Emit(ArmInstruction.Binary(ArmInstrKind.Cmp, Reg(ToArm(Scratch1), registerSize), ArmOperand.ImmediateOperand(0)));
            EmitConditionalJump(ArmCondition.Ne, byteLoop);

            _owner._text.DefineLabel(done);
        }

        private void EmitInlineZeroMemory(MachineRegister destination, int size)
        {
            if (_owner._machineTarget.Is64Bit)
            {
                EmitInlineZeroMemoryFrom(ArmRegister.Xzr, ToArmRegister(destination), size);
                return;
            }

            LoadImmediate(Scratch1, 0, _owner._target.RegisterSize);
            var offset = 0;
            while (size - offset >= _owner._target.RegisterSize)
            {
                StoreToMemory(Scratch1, destination, offset, _owner._target.RegisterSize);
                offset += _owner._target.RegisterSize;
            }
            while (size - offset >= 4)
            {
                StoreToMemory(Scratch1, destination, offset, 4);
                offset += 4;
            }
            while (size - offset >= 2)
            {
                StoreToMemory(Scratch1, destination, offset, 2);
                offset += 2;
            }
            while (offset < size)
            {
                StoreToMemory(Scratch1, destination, offset, 1);
                offset++;
            }
        }

        private void EmitInlineZeroMemoryFrom(ArmRegister zero, ArmRegister destination, int size)
        {
            var offset = 0;
            for (var width = _owner._target.RegisterSize; width >= 1; width >>= 1)
            {
                while (size - offset >= width)
                {
                    EmitMemoryStore(zero, destination, offset, width);
                    offset += width;
                }
            }
        }

        private void StoreRegister(MachineRegister source, int offset, int size)
            => StoreArmRegister(ToArmRegister(source), offset, size);

        private void LoadRegister(MachineRegister destination, int offset, int size)
            => LoadArmRegister(ToArmRegister(destination), offset, size);

        private void StoreArmRegister(ArmRegister source, int offset, int size)
            => EmitMemoryStore(source, FrameBaseArm, offset, size);

        private void LoadArmRegister(ArmRegister destination, int offset, int size)
            => EmitMemoryLoad(destination, FrameBaseArm, offset, size, false);

        private void LoadFromMemory(MachineRegister destination, int offset, int size, bool signed)
        {
            EmitMemoryLoad(ToArmRegister(destination), FrameBaseArm, offset, size, signed);
            if (!IsVectorRegister(destination))
                SetIntegerRepresentation(destination, RepresentationForLoad(size, signed));
        }

        private void LoadFromMemory(MachineRegister destination, MachineRegister baseRegister, int offset, int size, bool signed, int registerByteOffset = 0)
        {
            EmitMemoryLoad(ToArmDataRegister(destination, size, registerByteOffset), ToArmRegister(baseRegister), offset, size, signed);
            if (!IsVectorRegister(destination))
                SetIntegerRepresentation(destination, RepresentationForLoad(size, signed));
        }

        private void StoreToMemory(MachineRegister source, int offset, int size)
            => EmitMemoryStore(ToArmRegister(source), FrameBaseArm, offset, size);

        private void StoreToMemory(MachineRegister source, MachineRegister baseRegister, int offset, int size, int registerByteOffset = 0)
            => EmitMemoryStore(ToArmDataRegister(source, size, registerByteOffset), ToArmRegister(baseRegister), offset, size);

        private ArmRegister ToArmDataRegister(MachineRegister register, int size, int registerByteOffset)
            => IsArm32VfpRegister(register) ? ToArm32Vfp(register, size, registerByteOffset) : ToArmRegister(register);

        private bool IsArm32VfpRegister(MachineRegister register)
            => !_owner._machineTarget.Is64Bit && register >= MachineRegister.F0 && register <= MachineRegister.F31;

        // A floating register names a d register, and a single occupies one of its halves
        private static ArmRegister ToArm32Vfp(MachineRegister register, int size, int registerByteOffset)
        {
            var index = (int)register - (int)MachineRegister.F0;
            return (ArmRegister)((int)ArmRegister.V0 + (size == 8 ? index : index * 2 + registerByteOffset / 4));
        }

        // Floating values live in core registers and stack pairs, a hard-float call passes them in VFP registers
        private void LoadVfpSlot(MachineRegister slot, int registerByteOffset, LirOperand operand, LirInstruction instruction)
        {
            if (IsArm32Double(operand.Type))
            {
                LoadFromMemory(slot, MaterializeOperandStorageAddress(operand, Scratch0, instruction), 0, 8, false);
                return;
            }

            var source = LoadOperand(operand, Scratch0);
            Emit(ArmInstruction.Binary(ArmInstrKind.Fmov, Reg(ToArm32Vfp(slot, 4, registerByteOffset), 4), Reg(ToArm(source), 4)));
        }

        private void StoreVfpSlot(MachineRegister slot, int registerByteOffset, LirVirtualRegister result)
        {
            if (IsArm32Double(result.Type))
            {
                StoreToMemory(slot, MaterializeVirtualRegisterStorageAddress(result, Scratch0), 0, 8);
                return;
            }

            var destination = GetWritableRegister(result, Scratch0);
            Emit(ArmInstruction.Binary(ArmInstrKind.Fmov, Reg(ToArm(destination), 4), Reg(ToArm32Vfp(slot, 4, registerByteOffset), 4)));
            InvalidateIntegerRepresentation(destination);
            StoreWritableRegisterIfSpilled(result, destination);
        }

        private void EmitMemoryLoad(ArmRegister destination, ArmRegister baseRegister, int offset, int size, bool signed)
        {
            var vector = ArmRegisters.IsVector(destination);
            var extend = signed && !vector;
            var target = Reg(destination, vector ? size : RegisterOperandSize(size, extend));
            if (vector && !_owner._machineTarget.Is64Bit ? CanEncodeVfpOffset(offset) : CanEncodeMemoryOffset(offset, size, extend))
            {
                Emit(ArmInstruction.Binary(LoadOpcode(size, extend), target, Mem(baseRegister, offset, size)));
                return;
            }

            var addressScratch = SelectAddressScratch(baseRegister, ArmRegister.Invalid);
            AddImmediate(addressScratch, FromArm(baseRegister), offset);
            Emit(ArmInstruction.Binary(LoadOpcode(size, extend), target, Mem(ToArm(addressScratch), 0, size)));
        }

        private void EmitMemoryStore(ArmRegister source, ArmRegister baseRegister, int offset, int size)
        {
            ArmOperand data = Reg(source, size is 1 or 2 ? 4 : size);
            if (ArmRegisters.IsVector(source) && !_owner._machineTarget.Is64Bit ? CanEncodeVfpOffset(offset) : CanEncodeMemoryOffset(offset, size))
            {
                Emit(ArmInstruction.Binary(StoreOpcode(size), data, Mem(baseRegister, offset, size)));
                return;
            }

            var addressScratch = SelectAddressScratch(baseRegister, source);
            AddImmediate(addressScratch, FromArm(baseRegister), offset);
            Emit(ArmInstruction.Binary(StoreOpcode(size), data, Mem(ToArm(addressScratch), 0, size)));
        }

        private MachineRegister SelectAddressScratch(ArmRegister firstAvoid, ArmRegister secondAvoid)
        {
            var candidates = new[] { Scratch4, Scratch3, Scratch2, Scratch1, Scratch0 };
            foreach (var candidate in candidates)
            {
                var arm = ToArm(candidate);
                if (arm != firstAvoid && arm != secondAvoid)
                    return candidate;
            }
            throw new InvalidOperationException("No ARM address scratch register is available.");
        }

        private static bool CanEncodeVfpOffset(int offset)
            => offset % 4 == 0 && offset >= -1020 && offset <= 1020;

        private bool CanEncodeMemoryOffset(int offset, int size, bool signed = false)
        {
            if (_owner._machineTarget.Is64Bit)
                return offset >= -256 && offset <= 255 || offset >= 0 && offset % size == 0 && offset / size <= 4095;
            return size switch
            {
                1 when signed => offset >= -255 && offset <= 255,
                1 or 4 => offset >= -4095 && offset <= 4095,
                2 => offset >= -255 && offset <= 255,
                _ => false,
            };
        }

        private ArmInstrKind LoadOpcode(int size, bool signed)
        {
            return size switch
            {
                1 => signed ? ArmInstrKind.Ldrsb : ArmInstrKind.Ldrb,
                2 => signed ? ArmInstrKind.Ldrsh : ArmInstrKind.Ldrh,
                // A word loaded into an x register is zero-extended, so a signed one widens as it loads
                4 => signed && _owner._machineTarget.Is64Bit ? ArmInstrKind.Ldrsw : ArmInstrKind.Ldr,
                8 or 16 => ArmInstrKind.Ldr,
                _ => throw new NotSupportedException($"Unsupported scalar load size {size}."),
            };
        }

        private static ArmInstrKind StoreOpcode(int size)
        {
            return size switch
            {
                1 => ArmInstrKind.Strb,
                2 => ArmInstrKind.Strh,
                4 or 8 or 16 => ArmInstrKind.Str,
                _ => throw new NotSupportedException($"Unsupported scalar store size {size}."),
            };
        }

        private int RegisterOperandSize(int memorySize, bool signed)
        {
            if (_owner._machineTarget.Is64Bit && signed && memorySize <= 4)
                return _owner._target.RegisterSize;
            return memorySize == 8 ? 8 : 4;
        }

        private void LoadImmediate(MachineRegister destination, long value, int size)
        {
            _owner.EmitLoadImmediate(ToArm(destination), value, size);
            SetIntegerRepresentation(destination, RepresentationForImmediate(value, size));
        }

        private void MaterializeSymbolAddress(string symbol, MachineRegister destination)
        {
            _owner.MaterializeSymbolAddress(symbol, ToArm(destination));
            InvalidateIntegerRepresentation(destination);
        }

        private void AddImmediate(MachineRegister destination, MachineRegister source, int immediate)
        {
            var sourceRepresentation = GetIntegerRepresentation(source);
            if (_owner._machineTarget.Is64Bit)
            {
                _owner.EmitAddImmediate(ToArm(destination), ToArm(source), immediate, _owner._target.PointerSize);
                SetIntegerRepresentation(destination, immediate == 0 ? sourceRepresentation : IntegerRepresentationFact.Unknown);
                return;
            }

            InvalidateIntegerRepresentation(destination);
            var magnitude = Math.Abs((long)immediate);
            if (magnitude <= 255)
            {
                _owner.EmitAddImmediate(ToArm(destination), ToArm(source), immediate, _owner._target.PointerSize);
                return;
            }

            var temporary = destination != source ? destination : SelectAddressScratch(ToArm(destination), ToArm(source));
            LoadImmediate(temporary, magnitude, _owner._target.PointerSize);
            Emit(ArmInstruction.Ternary(
                immediate < 0 ? ArmInstrKind.Sub : ArmInstrKind.Add,
                Reg(ToArm(destination), _owner._target.PointerSize),
                Reg(ToArm(source), _owner._target.PointerSize),
                Reg(ToArm(temporary), _owner._target.PointerSize)));
            InvalidateIntegerRepresentation(destination);
        }

        private void AdjustStack(int delta)
        {
            if (delta == 0)
                return;
            _owner.EmitAddImmediate(StackPointerArm, StackPointerArm, delta, _owner._target.PointerSize);
        }

        private void MoveRegister(MachineRegister destination, MachineRegister source, int size)
        {
            if (destination == source)
                return;
            if (IsVectorRegister(destination) || IsVectorRegister(source))
            {
                if (size == 16 && IsVectorRegister(destination) && IsVectorRegister(source))
                {
                    Emit(ArmInstruction.Ternary(ArmInstrKind.Orr, ArmOperand.Vector(ToArmRegister(destination), 1, 16),
                        ArmOperand.Vector(ToArmRegister(source), 1, 16), ArmOperand.Vector(ToArmRegister(source), 1, 16)));
                    return;
                }

                if (!_owner._machineTarget.Is64Bit)
                    throw new NotSupportedException("AArch32 scalar vector moves are not implemented.");
                Emit(ArmInstruction.Binary(
                    ArmInstrKind.Fmov,
                    Reg(ToArmRegister(destination), size),
                    Reg(ToArmRegister(source), size)));
                if (!IsVectorRegister(destination))
                    InvalidateIntegerRepresentation(destination);
                return;
            }
            var moveSize = _owner._machineTarget.Is64Bit ? _owner._target.RegisterSize : size;
            Emit(ArmInstruction.Binary(ArmInstrKind.Mov, Reg(ToArm(destination), moveSize), Reg(ToArm(source), moveSize)));
            SetIntegerRepresentation(destination, GetIntegerRepresentation(source));
        }

        private void NormalizeIntegerRegister(MachineRegister register, QualifiedType type)
        {
            if (type.Type is VectorType)
                return;
            var required = CanonicalIntegerRepresentation(type);
            if (!required.IsKnown || IntegerRepresentationSatisfies(GetIntegerRepresentation(register), required))
                return;

            ExtendIntegerRegister(register, required);
        }

        private void ExtendIntegerRegister(MachineRegister register, IntegerRepresentationFact required)
        {
            if (TryEmitExtend(register, required))
            {
                SetIntegerRepresentation(register, required);
                return;
            }

            var registerBits = _owner._target.RegisterSize * 8;
            var shift = registerBits - required.Bits;
            Emit(ArmInstruction.Ternary(
                ArmInstrKind.Lsl,
                Reg(ToArm(register),
                _owner._target.RegisterSize),
                Reg(ToArm(register),
                _owner._target.RegisterSize),
                ArmOperand.ImmediateOperand(shift)));
            Emit(ArmInstruction.Ternary(
                required.Kind == IntegerRepresentationKind.ZeroExtended ? ArmInstrKind.Lsr : ArmInstrKind.Asr,
                Reg(ToArm(register),
                _owner._target.RegisterSize),
                Reg(ToArm(register),
                _owner._target.RegisterSize),
                ArmOperand.ImmediateOperand(shift)));
            SetIntegerRepresentation(register, required);
        }

        // AArch64 reaches every canonical width with one bitfield move, where a shift pair takes two
        private bool TryEmitExtend(MachineRegister register, IntegerRepresentationFact required)
            => TryEmitExtend(register, register, required);

        private bool TryEmitExtend(MachineRegister destination, MachineRegister source, IntegerRepresentationFact required)
        {
            if (!_owner._machineTarget.Is64Bit)
                return false;

            var signed = required.Kind == IntegerRepresentationKind.SignExtended;
            var opcode = required.Bits switch
            {
                8 => signed ? ArmInstrKind.Sxtb : ArmInstrKind.Uxtb,
                16 => signed ? ArmInstrKind.Sxth : ArmInstrKind.Uxth,
                // Writing a w register clears the upper half, which is the zero extension itself
                32 => signed ? ArmInstrKind.Sxtw : ArmInstrKind.Mov,
                _ => ArmInstrKind.Invalid,
            };
            if (opcode == ArmInstrKind.Invalid)
                return false;

            Emit(ArmInstruction.Binary(opcode, Reg(ToArm(destination), signed ? 8 : 4), Reg(ToArm(source), 4)));
            return true;
        }

        private void EmitDirectCall(string label)
            => _owner.EmitDirectCall(label);

        private void EmitJump(string label)
        {
            var offset = _owner._text.ByteLength;
            Emit(ArmInstruction.Branch(ArmInstrKind.B, label));
            _owner._text.AddRelocation(
                offset,
                label,
                0,
                _owner._machineTarget.Is64Bit ? ArmObjectRelocationKind.AArch64Branch26 : ArmObjectRelocationKind.ArmBranch24);
        }

        private void EmitZeroTestJump(MachineRegister register, int size, bool nonZero, string label)
        {
            int offset = _owner._text.ByteLength;
            Emit(new ArmInstruction(
                nonZero ? ArmInstrKind.Cbnz : ArmInstrKind.Cbz,
                Reg(ToArm(register), size),
                ArmOperand.SymbolOperand(label, ArmRelocationKind.CompareBranch)));
            _owner._text.AddRelocation(offset, label, 0, ArmObjectRelocationKind.AArch64CompareBranch19);
        }

        private void EmitConditionalJump(ArmCondition condition, string label)
        {
            var offset = _owner._text.ByteLength;
            Emit(ArmInstruction.Branch(ArmInstrKind.B, label, condition));
            _owner._text.AddRelocation(
                offset,
                label,
                0,
                _owner._machineTarget.Is64Bit ? ArmObjectRelocationKind.AArch64ConditionalBranch19 : ArmObjectRelocationKind.ArmBranch24);
        }

        private void Emit(ArmInstruction instruction)
            => _owner._text.Emit(instruction);

        private string LabelOf(LirBlock? block)
        {
            if (block is null || !_labels.TryGetValue(block, out var label))
                throw new InvalidOperationException("Missing label for LIR block.");
            return label;
        }

        private bool IsFallthroughTarget(LirBlock? target)
            => target is not null && ReferenceEquals(_jumpOnlyBlocks.TryGetValue(target, out var jumpTarget) ? jumpTarget : target, _fallthroughBlock);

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

        private int IncomingStackOffset(int abiStackOffset)
            => checked(_totalFrameSize + abiStackOffset);

        private int SizeOf(QualifiedType type)
            => Math.Max(1, _owner._target.SizeOf(type));

        private int RegisterSize(QualifiedType type)
        {
            if (type.Type is VectorType vector)
                return vector.FixedSize;
            var size = SizeOf(type);
            if (size > _owner._target.RegisterSize)
                throw new NotSupportedException("Scalar value is wider than an ARM machine register.");
            if (IsFloatType(type))
                return size;
            return _owner._machineTarget.Is64Bit && size > 4 ? 8 : 4;
        }

        private bool IsSupportedFloatingScalar(QualifiedType type)
            => _owner._machineTarget.Is64Bit && (IsFloat32(type) || IsFloat64(type));

        // A format computed by library routines is only bits, kept and passed like an integer of its size
        private bool UsesFloatingRegisters(QualifiedType type)
            => type.Type is VectorType || IsFloatType(type) && !SoftFloat.IsSoftware(_owner._target, type);

        private MachineRegister PreferredScratch(QualifiedType type, MachineRegister general, MachineRegister floating)
            => UsesFloatingRegisters(type) ? floating : general;

        private int PointerScale(QualifiedType type)
        {
            if (type.Type is PointerType pointer)
                return Math.Max(1, _owner._target.SizeOf(pointer.PointeeType));
            if (type.Type is ArrayType array)
                return Math.Max(1, _owner._target.SizeOf(array.ElementType));
            return 1;
        }

        private int RegisterSaveSize(MachineRegister register)
            => TargetRegisterInfo.RegisterSaveSize(_owner._target, register, _owner._allocationOptions.SpillSlotSize);

        private void RequireScalar(QualifiedType type, LirInstruction? instruction)
        {
            if (type.Type is VectorType vector && vector.FixedSize == 16 && _owner._machineTarget.Is64Bit)
                return;
            var supportedFloat = IsSupportedFloatingScalar(type);
            if ((UsesFloatingRegisters(type) && !supportedFloat) || IsAggregateType(type) || SizeOf(type) > _owner._target.RegisterSize)
            {
                if (instruction is null)
                    throw new NotSupportedException("The ARM backend supports integer and pointer scalars no wider than one machine register and AArch64 float/double scalars.");
                throw Unsupported(instruction, "The ARM backend supports integer and pointer scalars no wider than one machine register and AArch64 float/double scalars.");
            }
        }

        // ARM32 64-bit scalars live in frame slots and are computed in Scratch0:1 and Scratch2:3, with Scratch4 addressing memory
        private const int WideDivisorOffset = 0;
        private const int WideCountOffset = 8;
        private const int WideQuotientSignOffset = 12;
        private const int WideRemainderSignOffset = 16;
        private const int WideConstantOffset = 24;
        private const int WideStashOffset = 32;

        private bool IsWideInteger(QualifiedType type)
            => !_owner._machineTarget.Is64Bit && IsIntegerLike(type) && SizeOf(type) == 8;

        private bool IsArm32Double(QualifiedType type)
            => !_owner._machineTarget.Is64Bit && IsFloat64(type);

        private bool IsWideScalar(QualifiedType type)
            => IsWideInteger(type) || IsArm32Double(type);

        private bool InvolvesWideScalar(LirInstruction instruction)
            => instruction.Result is LirVirtualRegister result && IsWideScalar(result.Type) ||
               instruction.Operands.Any(operand => IsWideScalar(operand.Type)) ||
               instruction.Address is LirAddress address && IsWideScalar(address.ElementType) ||
               instruction.ParallelCopies.Any(copy => IsWideScalar(copy.Destination.Type));

        private bool TryEmitWideScalar(LirInstruction instruction)
        {
            if (_wideTempOffset < 0 || !InvolvesWideScalar(instruction))
                return false;

            switch (instruction.Kind)
            {
                case LirInstructionKind.Copy:
                case LirInstructionKind.Constant:
                case LirInstructionKind.Cast:
                case LirInstructionKind.Convert:
                    EmitWideConvert(instruction);
                    return true;
                case LirInstructionKind.Zero:
                    LoadImmediate(Scratch0, 0, 4);
                    StoreWideResult(instruction.Result!, Scratch0, Scratch0);
                    return true;
                case LirInstructionKind.Unary:
                    EmitWideUnary(instruction);
                    return true;
                case LirInstructionKind.Binary:
                    if (instruction.Operands.Any(operand => IsFloatType(operand.Type)))
                        throw Unsupported(instruction, "Floating-point binary operations are not supported on ARM32.");
                    EmitWideBinary(instruction);
                    return true;
                case LirInstructionKind.Load when IsWideScalar(instruction.Result!.Type):
                    MaterializeAddress(instruction.Address!, Scratch4);
                    LoadFromMemory(Scratch0, Scratch4, 0, 4, false);
                    LoadFromMemory(Scratch1, Scratch4, 4, 4, false);
                    StoreWideResult(instruction.Result, Scratch0, Scratch1);
                    return true;
                case LirInstructionKind.Store when IsWideScalar(instruction.Address!.ElementType):
                    LoadWide(instruction.Operands[0], Scratch0, Scratch1, instruction);
                    MaterializeAddress(instruction.Address, Scratch4);
                    StoreToMemory(Scratch0, Scratch4, 0, 4);
                    StoreToMemory(Scratch1, Scratch4, 4, 4);
                    return true;
                case LirInstructionKind.Branch when instruction.Operands.Length == 2 && IsComparisonOperator(instruction.Operator):
                    if (instruction.Operands.Any(operand => IsFloatType(operand.Type)))
                        throw Unsupported(instruction, "Floating-point comparisons are not supported on ARM32.");
                    EmitWideRelation(instruction.Operator, instruction.Operands[0], instruction.Operands[1], Scratch0, instruction);
                    EmitWideTruthBranch(instruction);
                    return true;
                case LirInstructionKind.Branch when instruction.Operands.Length == 1:
                    if (IsFloatType(instruction.Operands[0].Type))
                        throw Unsupported(instruction, "Floating-point comparisons are not supported on ARM32.");
                    LoadWide(instruction.Operands[0], Scratch0, Scratch1, instruction);
                    Emit(ArmInstruction.Ternary(ArmInstrKind.Orr, Reg(ToArm(Scratch0), 4), Reg(ToArm(Scratch0), 4), Reg(ToArm(Scratch1), 4)));
                    EmitWideTruthBranch(instruction);
                    return true;
                case LirInstructionKind.Switch:
                    throw Unsupported(instruction, "A switch on a 64-bit value is not supported on ARM32.");
                default:
                    return false;
            }
        }

        private void EmitWideTruthBranch(LirInstruction instruction)
        {
            Emit(ArmInstruction.Binary(ArmInstrKind.Cmp, Reg(ToArm(Scratch0), 4), ArmOperand.ImmediateOperand(0)));
            if (IsFallthroughTarget(instruction.TrueTarget))
            {
                EmitConditionalJump(ArmCondition.Eq, LabelOf(instruction.FalseTarget));
                return;
            }
            EmitConditionalJump(ArmCondition.Ne, LabelOf(instruction.TrueTarget));
            if (!IsFallthroughTarget(instruction.FalseTarget))
                EmitJump(LabelOf(instruction.FalseTarget));
        }

        private void LoadWide(LirOperand operand, MachineRegister low, MachineRegister high, LirInstruction instruction)
        {
            if (operand.Kind == LirOperandKind.Immediate)
            {
                var value = IsArm32Double(operand.Type)
                    ? BitConverter.DoubleToInt64Bits(Convert.ToDouble(operand.Immediate, CultureInfo.InvariantCulture))
                    : ConvertIntegerConstant(operand.Immediate);
                if (!IsWideScalar(operand.Type) && IsSignedIntegerType(operand.Type))
                    value = (int)value;
                LoadImmediate(low, unchecked((uint)value), 4);
                LoadImmediate(high, IsWideScalar(operand.Type) || IsSignedIntegerType(operand.Type) ? unchecked((uint)(value >> 32)) : 0, 4);
                return;
            }

            if (!IsWideScalar(operand.Type))
            {
                var narrow = LoadOperand(operand, low);
                if (narrow != low)
                    MoveRegister(low, narrow, 4);
                if (!IsPointerLike(operand.Type))
                    NormalizeIntegerRegister(low, operand.Type);
                if (IsSignedIntegerType(operand.Type) && !IsPointerLike(operand.Type))
                    Emit(ArmInstruction.Ternary(ArmInstrKind.Asr, Reg(ToArm(high), 4), Reg(ToArm(low), 4), ArmOperand.ImmediateOperand(31)));
                else
                    LoadImmediate(high, 0, 4);
                return;
            }

            if (operand.Kind == LirOperandKind.Register && operand.Register is not null)
            {
                var home = VirtualRegisterHomeOffset(operand.Register);
                LoadFromMemory(low, FrameBase, home, 4, false);
                LoadFromMemory(high, FrameBase, home + 4, 4, false);
                return;
            }

            var address = MaterializeOperandStorageAddress(operand, Scratch4, instruction);
            LoadFromMemory(low, address, 0, 4, false);
            LoadFromMemory(high, address, 4, 4, false);
        }

        private void StoreWideResult(LirVirtualRegister result, MachineRegister low, MachineRegister high)
        {
            var home = VirtualRegisterHomeOffset(result);
            StoreToMemory(low, FrameBase, home, 4);
            StoreToMemory(high, FrameBase, home + 4, 4);
        }

        private void StoreNarrowResult(LirVirtualRegister result, MachineRegister value)
        {
            var destination = GetWritableRegister(result, value);
            if (destination != value)
                MoveRegister(destination, value, 4);
            if (!IsPointerLike(result.Type))
                NormalizeIntegerRegister(destination, result.Type);
            StoreWritableRegisterIfSpilled(result, destination);
        }

        private void EmitWideAlu(ArmInstrKind kind, MachineRegister destination, MachineRegister left, MachineRegister right)
            => Emit(ArmInstruction.Ternary(kind, Reg(ToArm(destination), 4), Reg(ToArm(left), 4), Reg(ToArm(right), 4)));

        private void EmitWideAluImmediate(ArmInstrKind kind, MachineRegister destination, MachineRegister left, long immediate)
            => Emit(ArmInstruction.Ternary(kind, Reg(ToArm(destination), 4), Reg(ToArm(left), 4), ArmOperand.ImmediateOperand(immediate)));

        private void EmitWideConvert(LirInstruction instruction)
        {
            var result = instruction.Result!;
            var source = instruction.Operands[0];
            if ((IsFloatType(result.Type) || IsFloatType(source.Type)) && !(IsWideScalar(result.Type) && IsWideScalar(source.Type) &&
                (instruction.Kind == LirInstructionKind.Cast || IsArm32Double(result.Type) == IsArm32Double(source.Type))))
                throw Unsupported(instruction, "This floating-point conversion is not supported on ARM32.");

            LoadWide(source, Scratch0, Scratch1, instruction);
            if (IsWideScalar(result.Type))
            {
                StoreWideResult(result, Scratch0, Scratch1);
                return;
            }

            if (result.Type.Type is BuiltinType builtin && builtin.BuiltinKind == BuiltinTypeKind.Bool)
            {
                EmitWideAlu(ArmInstrKind.Orr, Scratch0, Scratch0, Scratch1);
                EmitBooleanFromRegister(Scratch0, Scratch0, 4);
            }
            StoreNarrowResult(result, Scratch0);
        }

        private void EmitWideNegate(MachineRegister low, MachineRegister high)
        {
            Emit(ArmInstruction.Binary(ArmInstrKind.Mvn, Reg(ToArm(low), 4), Reg(ToArm(low), 4)));
            Emit(ArmInstruction.Binary(ArmInstrKind.Mvn, Reg(ToArm(high), 4), Reg(ToArm(high), 4)));
            EmitWideAluImmediate(ArmInstrKind.Adds, low, low, 1);
            EmitWideAluImmediate(ArmInstrKind.Adc, high, high, 0);
        }

        private void EmitWideUnary(LirInstruction instruction)
        {
            var result = instruction.Result!;
            if (IsFloatType(instruction.Operands[0].Type))
                throw Unsupported(instruction, "Floating-point unary operations are not supported on ARM32.");
            LoadWide(instruction.Operands[0], Scratch0, Scratch1, instruction);
            switch (instruction.Operator)
            {
                case "-":
                    EmitWideNegate(Scratch0, Scratch1);
                    break;
                case "~":
                    Emit(ArmInstruction.Binary(ArmInstrKind.Mvn, Reg(ToArm(Scratch0), 4), Reg(ToArm(Scratch0), 4)));
                    Emit(ArmInstruction.Binary(ArmInstrKind.Mvn, Reg(ToArm(Scratch1), 4), Reg(ToArm(Scratch1), 4)));
                    break;
                case "!":
                    EmitWideAlu(ArmInstrKind.Orr, Scratch0, Scratch0, Scratch1);
                    EmitComparisonResult(Scratch0, Scratch0, Scratch4, ArmCondition.Eq, 4, rightIsZero: true);
                    StoreNarrowResult(result, Scratch0);
                    return;
                case "+":
                    break;
                default:
                    throw Unsupported(instruction, $"Unsupported 64-bit unary operator '{instruction.Operator}' on ARM32.");
            }

            if (IsWideInteger(result.Type))
                StoreWideResult(result, Scratch0, Scratch1);
            else
                StoreNarrowResult(result, Scratch0);
        }

        private void EmitWideBinary(LirInstruction instruction)
        {
            var result = instruction.Result!;
            var op = instruction.Operator;
            if (IsComparisonOperator(op))
            {
                EmitWideRelation(op, instruction.Operands[0], instruction.Operands[1], Scratch0, instruction);
                StoreNarrowResult(result, Scratch0);
                return;
            }

            if (IsPointerLike(result.Type))
            {
                var pointerIsLeft = IsPointerLike(instruction.Operands[0].Type);
                var pointer = LoadOperand(instruction.Operands[pointerIsLeft ? 0 : 1], Scratch0);
                if (pointer != Scratch0)
                    MoveRegister(Scratch0, pointer, 4);
                LoadWide(instruction.Operands[pointerIsLeft ? 1 : 0], Scratch2, Scratch3, instruction);
                LoadImmediate(Scratch4, PointerScale(result.Type), 4);
                EmitWideAlu(ArmInstrKind.Mul, Scratch2, Scratch2, Scratch4);
                EmitWideAlu(op == "-" ? ArmInstrKind.Sub : ArmInstrKind.Add, Scratch0, Scratch0, Scratch2);
                StoreNarrowResult(result, Scratch0);
                return;
            }

            if (op is "<<" or ">>")
            {
                EmitWideShift(instruction);
                return;
            }

            LoadWide(instruction.Operands[0], Scratch0, Scratch1, instruction);
            LoadWide(instruction.Operands[1], Scratch2, Scratch3, instruction);
            switch (op)
            {
                case "+":
                    EmitWideAlu(ArmInstrKind.Adds, Scratch0, Scratch0, Scratch2);
                    EmitWideAlu(ArmInstrKind.Adc, Scratch1, Scratch1, Scratch3);
                    break;
                case "-":
                    EmitWideAlu(ArmInstrKind.Subs, Scratch0, Scratch0, Scratch2);
                    EmitWideAlu(ArmInstrKind.Sbc, Scratch1, Scratch1, Scratch3);
                    break;
                case "&":
                    EmitWideAlu(ArmInstrKind.And, Scratch0, Scratch0, Scratch2);
                    EmitWideAlu(ArmInstrKind.And, Scratch1, Scratch1, Scratch3);
                    break;
                case "|":
                    EmitWideAlu(ArmInstrKind.Orr, Scratch0, Scratch0, Scratch2);
                    EmitWideAlu(ArmInstrKind.Orr, Scratch1, Scratch1, Scratch3);
                    break;
                case "^":
                    EmitWideAlu(ArmInstrKind.Eor, Scratch0, Scratch0, Scratch2);
                    EmitWideAlu(ArmInstrKind.Eor, Scratch1, Scratch1, Scratch3);
                    break;
                case "*":
                    EmitWideAlu(ArmInstrKind.Mul, Scratch4, Scratch0, Scratch3);
                    Emit(ArmInstruction.Quaternary(ArmInstrKind.Mla, Reg(ToArm(Scratch4), 4), Reg(ToArm(Scratch1), 4), Reg(ToArm(Scratch2), 4), Reg(ToArm(Scratch4), 4)));
                    Emit(ArmInstruction.Quaternary(ArmInstrKind.Umull, Reg(ToArm(Scratch3), 4), Reg(ToArm(Scratch1), 4), Reg(ToArm(Scratch0), 4), Reg(ToArm(Scratch2), 4)));
                    EmitWideAlu(ArmInstrKind.Add, Scratch1, Scratch1, Scratch4);
                    MoveRegister(Scratch0, Scratch3, 4);
                    break;
                case "/":
                case "%":
                    EmitWideDivide(instruction, IsSignedIntegerType(instruction.Operands[0].Type), op == "%");
                    break;
                default:
                    throw Unsupported(instruction, $"Unsupported 64-bit binary operator '{op}' on ARM32.");
            }

            if (IsWideInteger(result.Type))
                StoreWideResult(result, Scratch0, Scratch1);
            else
                StoreNarrowResult(result, Scratch0);
        }

        // Register shifts of 32 or more yield zero, so the word shares combine without a branch
        private void EmitWideShift(LirInstruction instruction)
        {
            var result = instruction.Result!;
            if (instruction.Operands[1].Kind == LirOperandKind.Immediate && instruction.Operands[1].Immediate is not string)
            {
                LoadWide(instruction.Operands[0], Scratch0, Scratch1, instruction);
                EmitWideShiftByConstant(instruction, (int)(ConvertIntegerConstant(instruction.Operands[1].Immediate) & 63));
                if (IsWideInteger(result.Type))
                    StoreWideResult(result, Scratch0, Scratch1);
                else
                    StoreNarrowResult(result, Scratch0);
                return;
            }

            LoadWide(instruction.Operands[1], Scratch2, Scratch3, instruction);
            LoadWide(instruction.Operands[0], Scratch0, Scratch1, instruction);
            EmitWideAluImmediate(ArmInstrKind.And, Scratch2, Scratch2, 63);
            EmitWideAluImmediate(ArmInstrKind.Rsb, Scratch3, Scratch2, 32);
            if (instruction.Operator == "<<")
            {
                EmitWideAlu(ArmInstrKind.Lsl, Scratch1, Scratch1, Scratch2);
                EmitWideAlu(ArmInstrKind.Lsr, Scratch4, Scratch0, Scratch3);
                EmitWideAlu(ArmInstrKind.Orr, Scratch1, Scratch1, Scratch4);
                EmitWideAluImmediate(ArmInstrKind.Sub, Scratch3, Scratch2, 32);
                EmitWideAlu(ArmInstrKind.Lsl, Scratch4, Scratch0, Scratch3);
                EmitWideAlu(ArmInstrKind.Orr, Scratch1, Scratch1, Scratch4);
                EmitWideAlu(ArmInstrKind.Lsl, Scratch0, Scratch0, Scratch2);
            }
            else if (!IsSignedIntegerType(instruction.Operands[0].Type))
            {
                EmitWideAlu(ArmInstrKind.Lsr, Scratch0, Scratch0, Scratch2);
                EmitWideAlu(ArmInstrKind.Lsl, Scratch4, Scratch1, Scratch3);
                EmitWideAlu(ArmInstrKind.Orr, Scratch0, Scratch0, Scratch4);
                EmitWideAluImmediate(ArmInstrKind.Sub, Scratch3, Scratch2, 32);
                EmitWideAlu(ArmInstrKind.Lsr, Scratch4, Scratch1, Scratch3);
                EmitWideAlu(ArmInstrKind.Orr, Scratch0, Scratch0, Scratch4);
                EmitWideAlu(ArmInstrKind.Lsr, Scratch1, Scratch1, Scratch2);
            }
            else
            {
                var large = _owner.CreateLocalLabel(_functionLabel + "_i64_sar_large");
                var done = _owner.CreateLocalLabel(_functionLabel + "_i64_sar_done");
                Emit(ArmInstruction.Binary(ArmInstrKind.Cmp, Reg(ToArm(Scratch2), 4), ArmOperand.ImmediateOperand(32)));
                EmitConditionalJump(ArmCondition.Hs, large);
                EmitWideAlu(ArmInstrKind.Lsr, Scratch0, Scratch0, Scratch2);
                EmitWideAlu(ArmInstrKind.Lsl, Scratch4, Scratch1, Scratch3);
                EmitWideAlu(ArmInstrKind.Orr, Scratch0, Scratch0, Scratch4);
                EmitWideAlu(ArmInstrKind.Asr, Scratch1, Scratch1, Scratch2);
                EmitJump(done);
                _owner._text.DefineLabel(large);
                EmitWideAluImmediate(ArmInstrKind.Sub, Scratch3, Scratch2, 32);
                EmitWideAlu(ArmInstrKind.Asr, Scratch0, Scratch1, Scratch3);
                EmitWideAluImmediate(ArmInstrKind.Asr, Scratch1, Scratch1, 31);
                _owner._text.DefineLabel(done);
            }

            if (IsWideInteger(result.Type))
                StoreWideResult(result, Scratch0, Scratch1);
            else
                StoreNarrowResult(result, Scratch0);
        }

        private void EmitWideShiftByConstant(LirInstruction instruction, int count)
        {
            var arithmetic = instruction.Operator != "<<" && IsSignedIntegerType(instruction.Operands[0].Type);
            if (count == 0)
                return;
            if (instruction.Operator == "<<")
            {
                if (count >= 32)
                {
                    if (count == 32)
                        MoveRegister(Scratch1, Scratch0, 4);
                    else
                        EmitWideAluImmediate(ArmInstrKind.Lsl, Scratch1, Scratch0, count - 32);
                    LoadImmediate(Scratch0, 0, 4);
                    return;
                }

                EmitWideAluImmediate(ArmInstrKind.Lsr, Scratch4, Scratch0, 32 - count);
                EmitWideAluImmediate(ArmInstrKind.Lsl, Scratch1, Scratch1, count);
                EmitWideAlu(ArmInstrKind.Orr, Scratch1, Scratch1, Scratch4);
                EmitWideAluImmediate(ArmInstrKind.Lsl, Scratch0, Scratch0, count);
                return;
            }

            var highShift = arithmetic ? ArmInstrKind.Asr : ArmInstrKind.Lsr;
            if (count >= 32)
            {
                if (count == 32)
                    MoveRegister(Scratch0, Scratch1, 4);
                else
                    EmitWideAluImmediate(highShift, Scratch0, Scratch1, count - 32);
                if (arithmetic)
                    EmitWideAluImmediate(ArmInstrKind.Asr, Scratch1, Scratch1, 31);
                else
                    LoadImmediate(Scratch1, 0, 4);
                return;
            }

            EmitWideAluImmediate(ArmInstrKind.Lsl, Scratch4, Scratch1, 32 - count);
            EmitWideAluImmediate(ArmInstrKind.Lsr, Scratch0, Scratch0, count);
            EmitWideAlu(ArmInstrKind.Orr, Scratch0, Scratch0, Scratch4);
            EmitWideAluImmediate(highShift, Scratch1, Scratch1, count);
        }

        private void EmitWideRelation(string op, LirOperand left, LirOperand right, MachineRegister destination, LirInstruction instruction)
        {
            var signed = IsSignedIntegerType(IsWideInteger(left.Type) ? left.Type : right.Type);
            var swap = op is ">" or "<=";
            LoadWide(swap ? right : left, Scratch0, Scratch1, instruction);
            LoadWide(swap ? left : right, Scratch2, Scratch3, instruction);

            if (op is "==" or "!=")
            {
                EmitWideAlu(ArmInstrKind.Eor, Scratch0, Scratch0, Scratch2);
                EmitWideAlu(ArmInstrKind.Eor, Scratch1, Scratch1, Scratch3);
                EmitWideAlu(ArmInstrKind.Orr, Scratch0, Scratch0, Scratch1);
                EmitComparisonResult(destination, Scratch0, Scratch4, op == "==" ? ArmCondition.Eq : ArmCondition.Ne, 4, rightIsZero: true);
                return;
            }

            Emit(ArmInstruction.Binary(ArmInstrKind.Cmp, Reg(ToArm(Scratch0), 4), Reg(ToArm(Scratch2), 4)));
            EmitWideAlu(ArmInstrKind.Sbcs, Scratch4, Scratch1, Scratch3);
            var condition = op is "<" or ">"
                ? signed ? ArmCondition.Lt : ArmCondition.Lo
                : signed ? ArmCondition.Ge : ArmCondition.Hs;
            var trueLabel = _owner.CreateLocalLabel(_functionLabel + "_i64_cmp_true");
            var doneLabel = _owner.CreateLocalLabel(_functionLabel + "_i64_cmp_done");
            LoadImmediate(destination, 0, 4);
            EmitConditionalJump(condition, trueLabel);
            EmitJump(doneLabel);
            _owner._text.DefineLabel(trueLabel);
            LoadImmediate(destination, 1, 4);
            _owner._text.DefineLabel(doneLabel);
        }

        private void EmitWideDivide(LirInstruction instruction, bool signed, bool wantRemainder)
        {
            var baseOffset = _wideTempOffset;
            if (signed)
            {
                EmitWideAlu(ArmInstrKind.Eor, Scratch4, Scratch1, Scratch3);
                EmitWideAluImmediate(ArmInstrKind.Asr, Scratch4, Scratch4, 31);
                StoreToMemory(Scratch4, baseOffset + WideQuotientSignOffset, 4);
                EmitWideAluImmediate(ArmInstrKind.Asr, Scratch4, Scratch1, 31);
                StoreToMemory(Scratch4, baseOffset + WideRemainderSignOffset, 4);
                EmitWideNegateIfNegative(Scratch0, Scratch1, "dividend");
                EmitWideNegateIfNegative(Scratch2, Scratch3, "divisor");
            }

            var wideOperands = _owner.CreateLocalLabel(_functionLabel + "_i64_div_wide");
            var signs = _owner.CreateLocalLabel(_functionLabel + "_i64_div_signs");
            EmitWideAlu(ArmInstrKind.Orr, Scratch4, Scratch1, Scratch3);
            Emit(ArmInstruction.Binary(ArmInstrKind.Cmp, Reg(ToArm(Scratch4), 4), ArmOperand.ImmediateOperand(0)));
            EmitConditionalJump(ArmCondition.Ne, wideOperands);
            Emit(ArmInstruction.Ternary(ArmInstrKind.Udiv, Reg(ToArm(Scratch4), 4), Reg(ToArm(Scratch0), 4), Reg(ToArm(Scratch2), 4)));
            if (wantRemainder)
                Emit(ArmInstruction.Quaternary(ArmInstrKind.Mls, Reg(ToArm(Scratch0), 4), Reg(ToArm(Scratch4), 4), Reg(ToArm(Scratch2), 4), Reg(ToArm(Scratch0), 4)));
            else
                MoveRegister(Scratch0, Scratch4, 4);
            EmitJump(signs);

            _owner._text.DefineLabel(wideOperands);
            StoreToMemory(Scratch2, baseOffset + WideDivisorOffset, 4);
            StoreToMemory(Scratch3, baseOffset + WideDivisorOffset + 4, 4);
            LoadImmediate(Scratch4, 64, 4);
            StoreToMemory(Scratch4, baseOffset + WideCountOffset, 4);
            LoadImmediate(Scratch2, 0, 4);
            LoadImmediate(Scratch3, 0, 4);

            var loop = _owner.CreateLocalLabel(_functionLabel + "_i64_div_loop");
            var skip = _owner.CreateLocalLabel(_functionLabel + "_i64_div_skip");
            _owner._text.DefineLabel(loop);
            EmitWideAlu(ArmInstrKind.Adds, Scratch0, Scratch0, Scratch0);
            EmitWideAlu(ArmInstrKind.Adcs, Scratch1, Scratch1, Scratch1);
            EmitWideAlu(ArmInstrKind.Adcs, Scratch2, Scratch2, Scratch2);
            EmitWideAlu(ArmInstrKind.Adc, Scratch3, Scratch3, Scratch3);
            LoadFromMemory(Scratch4, baseOffset + WideDivisorOffset, 4, false);
            Emit(ArmInstruction.Binary(ArmInstrKind.Cmp, Reg(ToArm(Scratch2), 4), Reg(ToArm(Scratch4), 4)));
            LoadFromMemory(Scratch4, baseOffset + WideDivisorOffset + 4, 4, false);
            EmitWideAlu(ArmInstrKind.Sbcs, Scratch4, Scratch3, Scratch4);
            EmitConditionalJump(ArmCondition.Lo, skip);
            LoadFromMemory(Scratch4, baseOffset + WideDivisorOffset, 4, false);
            EmitWideAlu(ArmInstrKind.Subs, Scratch2, Scratch2, Scratch4);
            LoadFromMemory(Scratch4, baseOffset + WideDivisorOffset + 4, 4, false);
            EmitWideAlu(ArmInstrKind.Sbc, Scratch3, Scratch3, Scratch4);
            EmitWideAluImmediate(ArmInstrKind.Orr, Scratch0, Scratch0, 1);
            _owner._text.DefineLabel(skip);
            LoadFromMemory(Scratch4, baseOffset + WideCountOffset, 4, false);
            EmitWideAluImmediate(ArmInstrKind.Subs, Scratch4, Scratch4, 1);
            StoreToMemory(Scratch4, baseOffset + WideCountOffset, 4);
            EmitConditionalJump(ArmCondition.Ne, loop);

            if (wantRemainder)
            {
                MoveRegister(Scratch0, Scratch2, 4);
                MoveRegister(Scratch1, Scratch3, 4);
            }
            _owner._text.DefineLabel(signs);
            if (signed)
            {
                LoadFromMemory(Scratch4, baseOffset + (wantRemainder ? WideRemainderSignOffset : WideQuotientSignOffset), 4, false);
                var positive = _owner.CreateLocalLabel(_functionLabel + "_i64_div_positive");
                Emit(ArmInstruction.Binary(ArmInstrKind.Cmp, Reg(ToArm(Scratch4), 4), ArmOperand.ImmediateOperand(0)));
                EmitConditionalJump(ArmCondition.Eq, positive);
                EmitWideNegate(Scratch0, Scratch1);
                _owner._text.DefineLabel(positive);
            }
        }

        private void EmitWideNegateIfNegative(MachineRegister low, MachineRegister high, string name)
        {
            var positive = _owner.CreateLocalLabel(_functionLabel + "_i64_div_" + name + "_positive");
            Emit(ArmInstruction.Binary(ArmInstrKind.Cmp, Reg(ToArm(high), 4), ArmOperand.ImmediateOperand(0)));
            EmitConditionalJump(ArmCondition.Ge, positive);
            EmitWideNegate(low, high);
            _owner._text.DefineLabel(positive);
        }

        private LirParallelCopy[] EmitWideParallelCopies(LirParallelCopy[] copies, LirInstruction instruction)
        {
            var wide = copies.Where(copy => IsWideScalar(copy.Destination.Type)).ToArray();
            if (wide.Length == 0)
                return copies;

            for (var i = 0; i < wide.Length; i++)
            {
                LoadWide(wide[i].Source, Scratch0, Scratch1, instruction);
                StoreToMemory(Scratch0, _wideTempOffset + WideStashOffset + i * 8, 4);
                StoreToMemory(Scratch1, _wideTempOffset + WideStashOffset + i * 8 + 4, 4);
            }
            for (var i = 0; i < wide.Length; i++)
            {
                LoadFromMemory(Scratch0, _wideTempOffset + WideStashOffset + i * 8, 4, false);
                LoadFromMemory(Scratch1, _wideTempOffset + WideStashOffset + i * 8 + 4, 4, false);
                StoreWideResult(wide[i].Destination, Scratch0, Scratch1);
            }
            return copies.Where(copy => !IsWideScalar(copy.Destination.Type)).ToArray();
        }

        private void RecordIntegerRegisterWrite(MachineRegister register, int size)
        {
            if (GetIntegerRepresentation(register).IsKnown)
                return;
            if (_owner._machineTarget.Is64Bit && size <= 4)
                SetIntegerRepresentation(register, IntegerRepresentationFact.ZeroExtended(32));
        }

        // Arithmetic on a value this narrow reads and writes a w register, so the canonical form only has
        // to reach the width the operations use. Anything wider takes its extension at the use that wants it
        private IntegerRepresentationFact CanonicalIntegerRepresentation(QualifiedType type)
        {
            if (!IsIntegerLike(type) || IsPointerLike(type))
                return IntegerRepresentationFact.Unknown;
            var operationBits = RegisterSize(type) * 8;
            var bits = Math.Min(operationBits, SizeOf(type) * 8);
            if (bits >= operationBits)
                return IntegerRepresentationFact.Unknown;
            return IsUnsignedIntegerType(type)
                ? IntegerRepresentationFact.ZeroExtended(bits)
                : IntegerRepresentationFact.SignExtended(bits);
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

        /// <summary>Reports what materializing a value of the source type as the destination type requires</summary>
        private IntegerRepresentationFact ConversionRepresentation(QualifiedType source, QualifiedType destination)
        {
            if ((!IsIntegerLike(source) && !IsPointerLike(source)) ||
                (!IsIntegerLike(destination) && !IsPointerLike(destination)))
                return IntegerRepresentationFact.Unknown;

            if (IsPointerLike(destination))
                return WideningRepresentation(source, _owner._target.PointerSize * 8);

            var required = CanonicalIntegerRepresentation(destination);
            return required.IsKnown
                ? required
                : WideningRepresentation(source, RegisterSize(destination) * 8);
        }

        // A register with no tracked fact still holds whatever the canonical form of its type guarantees
        private IntegerRepresentationFact KnownIntegerRepresentation(MachineRegister register, QualifiedType type)
        {
            var fact = GetIntegerRepresentation(register);
            return fact.IsKnown ? fact : CanonicalIntegerRepresentation(type);
        }

        private bool IntegerRepresentationSatisfies(IntegerRepresentationFact actual, QualifiedType type)
        {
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
        {
            var index = (int)register - (int)MachineRegister.X0;
            return index >= 0 && index < _integerRepresentationFacts.Length
                ? _integerRepresentationFacts[index]
                : IntegerRepresentationFact.Unknown;
        }

        private void SetIntegerRepresentation(MachineRegister register, IntegerRepresentationFact fact)
        {
            var index = (int)register - (int)MachineRegister.X0;
            if (index >= 0 && index < _integerRepresentationFacts.Length)
                _integerRepresentationFacts[index] = fact;
        }

        private void InvalidateIntegerRepresentation(MachineRegister register)
            => SetIntegerRepresentation(register, IntegerRepresentationFact.Unknown);

        private void ClearIntegerRepresentationFacts()
            => Array.Clear(_integerRepresentationFacts, 0, _integerRepresentationFacts.Length);

        private void ClearCallerClobberedIntegerRepresentationFacts()
        {
            if (_owner._machineTarget.Is64Bit)
            {
                for (var i = 0; i <= 18; i++)
                    _integerRepresentationFacts[i] = IntegerRepresentationFact.Unknown;
                return;
            }

            for (var i = 0; i <= 3; i++)
                _integerRepresentationFacts[i] = IntegerRepresentationFact.Unknown;
            _integerRepresentationFacts[12] = IntegerRepresentationFact.Unknown;
        }

        private IntegerRepresentationFact RepresentationForLoad(int size, bool signed)
        {
            var registerBits = _owner._target.RegisterSize * 8;
            var bits = Math.Min(registerBits, Math.Max(1, size) * 8);
            if (bits >= registerBits)
                return IntegerRepresentationFact.Unknown;
            if (_owner._machineTarget.Is64Bit && size == 4)
                return signed ? IntegerRepresentationFact.SignExtended(32) : IntegerRepresentationFact.ZeroExtended(32);
            return signed ? IntegerRepresentationFact.SignExtended(bits) : IntegerRepresentationFact.ZeroExtended(bits);
        }

        private IntegerRepresentationFact RepresentationForImmediate(long value, int size)
        {
            if (_owner._machineTarget.Is64Bit && size <= 4)
                return RepresentationForUnsignedConstant(unchecked((uint)value));
            if (!_owner._machineTarget.Is64Bit)
                value = unchecked((int)(uint)value);
            return RepresentationForConstant(value);
        }

        private static IntegerRepresentationFact RepresentationForUnsignedConstant(uint value)
        {
            if (value <= 1)
                return IntegerRepresentationFact.ZeroExtended(1);
            if (value <= byte.MaxValue)
                return IntegerRepresentationFact.ZeroExtended(8);
            if (value <= ushort.MaxValue)
                return IntegerRepresentationFact.ZeroExtended(16);
            return IntegerRepresentationFact.ZeroExtended(32);
        }

        private static IntegerRepresentationFact RepresentationForConstant(long value)
        {
            if (value >= 0)
            {
                if (value <= 1)
                    return IntegerRepresentationFact.ZeroExtended(1);
                if (value <= byte.MaxValue)
                    return IntegerRepresentationFact.ZeroExtended(8);
                if (value <= ushort.MaxValue)
                    return IntegerRepresentationFact.ZeroExtended(16);
                if ((ulong)value <= uint.MaxValue)
                    return IntegerRepresentationFact.ZeroExtended(32);
                return IntegerRepresentationFact.Unknown;
            }

            if (value >= sbyte.MinValue)
                return IntegerRepresentationFact.SignExtended(8);
            if (value >= short.MinValue)
                return IntegerRepresentationFact.SignExtended(16);
            if (value >= int.MinValue)
                return IntegerRepresentationFact.SignExtended(32);
            return IntegerRepresentationFact.Unknown;
        }

        /// <summary>Widens a value that is about to be read at more bits than its own type carries</summary>
        private MachineRegister ExtendOperandToWidth(MachineRegister register, QualifiedType type, int destinationBits, MachineRegister scratch)
        {
            var required = WideningRepresentation(type, destinationBits);
            if (!required.IsKnown || IntegerRepresentationSatisfies(KnownIntegerRepresentation(register, type), required))
                return register;

            // One bitfield move reads the value where it sits and leaves the widened copy in the scratch
            if (TryEmitExtend(scratch, register, required))
            {
                SetIntegerRepresentation(scratch, required);
                return scratch;
            }

            if (register != scratch)
            {
                MoveRegister(scratch, register, _owner._target.RegisterSize);
                register = scratch;
            }

            ExtendIntegerRegister(register, required);
            return register;
        }

        private MachineRegister LoadOperandAtWidth(LirOperand operand, MachineRegister scratch, int size)
            => ExtendOperandToWidth(LoadOperand(operand, scratch), operand.Type, size * 8, scratch);

        private static bool IsPowerOfTwo(int value)
            => value > 0 && (value & (value - 1)) == 0;

        private static int Log2(int value)
        {
            var result = 0;
            while (value > 1)
            {
                value >>= 1;
                result++;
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

        private MachineRegister StackPointer => _owner._machineTarget.Is64Bit ? MachineRegister.X31 : MachineRegister.X13;

        private MachineRegister FrameBase => _allocation.Frame.HasDynamicStack ? TargetRegisterInfo.FrameBaseRegister(_owner._target) : StackPointer;

        private ArmRegister FrameBaseArm => _allocation.Frame.HasDynamicStack ? ToArmRegister(TargetRegisterInfo.FrameBaseRegister(_owner._target)) : StackPointerArm;

        // A move to or from the stack pointer has to be an addition, since the logical move would read the zero register
        private void MoveStackPointer(ArmRegister destination, ArmRegister source)
            => Emit(ArmInstruction.Ternary(ArmInstrKind.Add, Reg(destination, _owner._target.PointerSize), Reg(source, _owner._target.PointerSize),
                ArmOperand.ImmediateOperand(0)));

        private ArmRegister StackPointerArm => _owner._machineTarget.Is64Bit ? ArmRegister.Sp : ArmRegister.Sp32;

        private static bool IsVectorRegister(MachineRegister register)
            => register >= MachineRegister.V0 && register <= MachineRegister.V31;

        private ArmRegister ToArmRegister(MachineRegister register)
        {
            if (!_owner._machineTarget.Is64Bit && register >= MachineRegister.F0 && register <= MachineRegister.F31)
                return (ArmRegister)((int)ArmRegister.V0 + ((int)register - (int)MachineRegister.F0));
            if (IsVectorRegister(register))
            {
                if (!_owner._machineTarget.Is64Bit)
                    throw new NotSupportedException("AArch32 vector register mapping is not implemented.");
                return (ArmRegister)((int)ArmRegister.V0 + ((int)register - (int)MachineRegister.V0));
            }
            return ToArm(register);
        }

        private ArmRegister ToArm(MachineRegister register)
        {
            if (register < MachineRegister.X0 || register > MachineRegister.X31)
                throw new NotSupportedException("Expected a general-purpose machine register.");
            var index = (int)register - (int)MachineRegister.X0;
            if (_owner._machineTarget.Is64Bit)
                return index == 31 ? ArmRegister.Sp : (ArmRegister)((int)ArmRegister.X0 + index);
            if (index > 15)
                throw new NotSupportedException("AArch32 register index is out of range.");
            return (ArmRegister)((int)ArmRegister.R0 + index);
        }

        private MachineRegister FromArm(ArmRegister register)
        {
            if (ArmRegisters.IsVector(register))
                return (_owner._machineTarget.Is64Bit ? MachineRegister.V0 : MachineRegister.F0) + (register - ArmRegister.V0);
            if (_owner._machineTarget.Is64Bit)
            {
                if (register == ArmRegister.Sp)
                    return MachineRegister.X31;
                if (register >= ArmRegister.X0 && register <= ArmRegister.X30)
                    return (MachineRegister)((int)MachineRegister.X0 + ((int)register - (int)ArmRegister.X0));
            }
            else if (register >= ArmRegister.R0 && register <= ArmRegister.R15)
            {
                return (MachineRegister)((int)MachineRegister.X0 + ((int)register - (int)ArmRegister.R0));
            }
            throw new NotSupportedException("Unsupported ARM register mapping.");
        }

        private bool IsSignedIntegerType(QualifiedType type)
            => GimpleTypes.IsIntegerLike(type) && GimpleTypes.IsSigned(type, _owner._target);

        private bool IsUnsignedIntegerType(QualifiedType type)
            => GimpleTypes.IsIntegerLike(type) && !GimpleTypes.IsSigned(type, _owner._target);

        private NotSupportedException Unsupported(LirInstruction instruction, string message)
            => new NotSupportedException($"{message} Function '{_function.Symbol?.Name ?? _functionLabel}', LIR instruction #{instruction.Ordinal} [{instruction.Kind}/{instruction.TreeCode}].");

        private readonly struct AddressParts
        {
            public MachineRegister BaseRegister { get; }
            public int Offset { get; }

            public AddressParts(MachineRegister baseRegister, int offset)
            {
                BaseRegister = baseRegister;
                Offset = offset;
            }
        }
    }

    private sealed class TextSectionBuilder
    {
        private readonly List<ArmInstruction> _instructions = new List<ArmInstruction>();
        private readonly Dictionary<string, int> _labels = new Dictionary<string, int>(StringComparer.Ordinal);
        private readonly List<ArmObjectRelocation> _relocations = new List<ArmObjectRelocation>();
        private readonly HashSet<string> _referenced = new HashSet<string>(StringComparer.Ordinal);
        private int _lastLabelOffset = -1;

        public string Name { get; }
        public int ByteLength => checked(_instructions.Count * 4);

        public TextSectionBuilder(string name)
        {
            Name = name;
        }

        /// <summary>Gives the place of a label in the finished code</summary>
        public int GetOffset(string label) => _labels[label];

        public void DefineLabel(string label)
        {
            if (!_labels.ContainsKey(label))
            {
                _labels.Add(label, ByteLength);
                _lastLabelOffset = ByteLength;
            }
        }

        public bool EndsWithoutFallthrough
        {
            get
            {
                if (_instructions.Count == 0 || _lastLabelOffset == ByteLength)
                    return false;
                ArmInstruction last = _instructions[^1];
                return last.Condition == ArmCondition.Al &&
                    last.Opcode is ArmInstrKind.B or ArmInstrKind.Br or ArmInstrKind.Ret or ArmInstrKind.Bx or ArmInstrKind.Brk or ArmInstrKind.Bkpt;
            }
        }

        public void Emit(ArmInstruction instruction)
        {
            Reference(instruction.Operand0);
            Reference(instruction.Operand1);
            Reference(instruction.Operand2);
            Reference(instruction.Operand3);
            _instructions.Add(instruction);
        }

        public void Reference(string symbol)
            => _referenced.Add(symbol);

        private void Reference(ArmOperand operand)
        {
            if (operand.HasSymbol)
                _referenced.Add(operand.Symbol!);
        }

        public void EmitAssembly(string text, string labelPrefix, ArmTarget target)
        {
            var program = ArmAssembler.Assemble(text ?? string.Empty, target);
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
                Emit(RewriteInlineLabelReferences(instruction, renamedLabels));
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

        private static ArmInstruction RewriteInlineLabelReferences(
            ArmInstruction instruction,
            IReadOnlyDictionary<string, string> renamedLabels)
            => instruction
                .WithOperand0(RewriteInlineLabelOperand(instruction.Operand0, renamedLabels))
                .WithOperand1(RewriteInlineLabelOperand(instruction.Operand1, renamedLabels))
                .WithOperand2(RewriteInlineLabelOperand(instruction.Operand2, renamedLabels))
                .WithOperand3(RewriteInlineLabelOperand(instruction.Operand3, renamedLabels));

        private static ArmOperand RewriteInlineLabelOperand(
            ArmOperand operand,
            IReadOnlyDictionary<string, string> renamedLabels)
            => operand.Symbol is not null && renamedLabels.TryGetValue(operand.Symbol, out var replacement)
                ? operand.WithSymbol(replacement, operand.RelocationKind, operand.Addend)
                : operand;

        public void AddRelocation(int offset, string symbol, long addend, ArmObjectRelocationKind kind)
        {
            _relocations.Add(new ArmObjectRelocation(Name, offset, symbol, addend, kind));
            _referenced.Add(symbol);
        }

        public void RelaxBranches(List<ArmObjectSymbol> symbols, ArmTarget target)
        {
            while (true)
            {
                var relaxations = new BranchRelaxationKind[_instructions.Count];
                var extraInstructions = new int[_instructions.Count];
                var relaxationCount = 0;
                for (var i = 0; i < _instructions.Count; i++)
                {
                    var instruction = _instructions[i];
                    if (!TryGetBranchTarget(instruction, target, out var branchTarget))
                        continue;
                    if (!_labels.TryGetValue(branchTarget.Symbol!, out var targetOffset))
                        continue;

                    var pc = checked((long)i * 4);
                    var address = checked((long)targetOffset + branchTarget.Addend);
                    var relaxation = SelectRelaxation(instruction, target, checked(address - pc));
                    if (relaxation == BranchRelaxationKind.None)
                        continue;

                    relaxations[i] = relaxation;
                    extraInstructions[i] = relaxation == BranchRelaxationKind.ConditionalViaBranch ? 1 : 2;
                    relaxationCount++;
                }

                if (relaxationCount == 0)
                    return;

                var prefix = new int[_instructions.Count + 1];
                for (var i = 0; i < _instructions.Count; i++)
                    prefix[i + 1] = checked(prefix[i] + extraInstructions[i]);

                int RemapOffset(int offset)
                {
                    if ((offset & 3) != 0)
                        throw new InvalidOperationException("ARM text offset is not instruction-aligned.");
                    var instructionIndex = offset / 4;
                    if ((uint)instructionIndex > (uint)_instructions.Count)
                        throw new InvalidOperationException("ARM text offset is outside the instruction stream.");
                    return checked(offset + prefix[instructionIndex] * 4);
                }

                var rewritten = new List<ArmInstruction>(checked(_instructions.Count + prefix[_instructions.Count]));
                var generatedLabels = new List<KeyValuePair<string, int>>();
                var generatedRelocations = new List<ArmObjectRelocation>();
                for (var i = 0; i < _instructions.Count; i++)
                {
                    var instruction = _instructions[i];
                    var relaxation = relaxations[i];
                    if (relaxation == BranchRelaxationKind.None)
                    {
                        rewritten.Add(instruction);
                        continue;
                    }

                    if (!TryGetBranchTarget(instruction, target, out var branchTarget))
                        throw new InvalidOperationException("Missing ARM branch target during relaxation.");

                    var rewrittenOffset = checked(rewritten.Count * 4);
                    switch (relaxation)
                    {
                        case BranchRelaxationKind.ConditionalViaBranch:
                            {
                                var skipLabel = CreateRelaxationLabel();
                                rewritten.Add(InvertConditionalBranch(instruction, skipLabel));
                                rewritten.Add(CreateUnconditionalBranch(branchTarget));
                                generatedLabels.Add(new KeyValuePair<string, int>(skipLabel, checked(rewrittenOffset + 8)));
                                generatedRelocations.Add(new ArmObjectRelocation(
                                    Name,
                                    checked(rewrittenOffset + 4),
                                    branchTarget.Symbol!,
                                    branchTarget.Addend,
                                    target.Is64Bit ? ArmObjectRelocationKind.AArch64Branch26 : ArmObjectRelocationKind.ArmBranch24));
                                break;
                            }
                        case BranchRelaxationKind.LongBranch:
                            EmitLongBranch(rewritten, generatedRelocations, rewrittenOffset, branchTarget, target, false);
                            break;
                        case BranchRelaxationKind.LongCall:
                            EmitLongBranch(rewritten, generatedRelocations, rewrittenOffset, branchTarget, target, true);
                            break;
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
                    var instructionIndex = relocation.Offset / 4;
                    if ((uint)instructionIndex < (uint)relaxations.Length &&
                        relaxations[instructionIndex] != BranchRelaxationKind.None &&
                        IsRelaxedBranchRelocation(relocation.Kind))
                    {
                        continue;
                    }

                    _relocations.Add(new ArmObjectRelocation(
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
                    symbols[i] = new ArmObjectSymbol(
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

        private static BranchRelaxationKind SelectRelaxation(ArmInstruction instruction, ArmTarget target, long displacement)
        {
            if (target.Is64Bit)
            {
                if (instruction.Opcode == ArmInstrKind.B && instruction.Condition != ArmCondition.Al)
                    return FitsSignedScaled(displacement, 19) ? BranchRelaxationKind.None : BranchRelaxationKind.ConditionalViaBranch;
                if (instruction.Opcode is ArmInstrKind.Cbz or ArmInstrKind.Cbnz)
                    return FitsSignedScaled(displacement, 19) ? BranchRelaxationKind.None : BranchRelaxationKind.ConditionalViaBranch;
                if (instruction.Opcode is ArmInstrKind.Tbz or ArmInstrKind.Tbnz)
                    return FitsSignedScaled(displacement, 14) ? BranchRelaxationKind.None : BranchRelaxationKind.ConditionalViaBranch;
                if (instruction.Opcode == ArmInstrKind.B)
                    return FitsSignedScaled(displacement, 26) ? BranchRelaxationKind.None : BranchRelaxationKind.LongBranch;
                if (instruction.Opcode == ArmInstrKind.Bl)
                    return FitsSignedScaled(displacement, 26) ? BranchRelaxationKind.None : BranchRelaxationKind.LongCall;
                return BranchRelaxationKind.None;
            }

            if (instruction.Opcode is not (ArmInstrKind.B or ArmInstrKind.Bl))
                return BranchRelaxationKind.None;
            var encodedDisplacement = checked(displacement - 8);
            if (FitsSignedScaled(encodedDisplacement, 24))
                return BranchRelaxationKind.None;
            if (instruction.Opcode == ArmInstrKind.Bl)
                return BranchRelaxationKind.LongCall;
            return instruction.Condition == ArmCondition.Al
                ? BranchRelaxationKind.LongBranch
                : BranchRelaxationKind.ConditionalViaBranch;
        }

        private static bool TryGetBranchTarget(ArmInstruction instruction, ArmTarget target, out ArmOperand targetOperand)
        {
            targetOperand = default;
            if (target.Is64Bit)
            {
                if (instruction.Opcode is ArmInstrKind.B or ArmInstrKind.Bl)
                    targetOperand = instruction.Operand0;
                else if (instruction.Opcode is ArmInstrKind.Cbz or ArmInstrKind.Cbnz)
                    targetOperand = instruction.Operand1;
                else if (instruction.Opcode is ArmInstrKind.Tbz or ArmInstrKind.Tbnz)
                    targetOperand = instruction.Operand2;
                else
                    return false;
            }
            else
            {
                if (instruction.Opcode is not (ArmInstrKind.B or ArmInstrKind.Bl))
                    return false;
                targetOperand = instruction.Operand0;
            }

            return targetOperand.Symbol is not null;
        }

        private static ArmInstruction InvertConditionalBranch(ArmInstruction instruction, string skipLabel)
        {
            if (instruction.Opcode == ArmInstrKind.B)
                return new ArmInstruction(
                    ArmInstrKind.B,
                    ArmOperand.SymbolOperand(skipLabel, ArmRelocationKind.ConditionalBranch),
                    condition: InvertCondition(instruction.Condition));

            if (instruction.Opcode is ArmInstrKind.Cbz or ArmInstrKind.Cbnz)
                return new ArmInstruction(
                    instruction.Opcode == ArmInstrKind.Cbz ? ArmInstrKind.Cbnz : ArmInstrKind.Cbz,
                    instruction.Operand0,
                    ArmOperand.SymbolOperand(skipLabel, ArmRelocationKind.CompareBranch));

            if (instruction.Opcode is ArmInstrKind.Tbz or ArmInstrKind.Tbnz)
                return new ArmInstruction(
                    instruction.Opcode == ArmInstrKind.Tbz ? ArmInstrKind.Tbnz : ArmInstrKind.Tbz,
                    instruction.Operand0,
                    instruction.Operand1,
                    ArmOperand.SymbolOperand(skipLabel, ArmRelocationKind.TestBranch));

            throw new InvalidOperationException("ARM branch is not conditional.");
        }

        private static ArmInstruction CreateUnconditionalBranch(ArmOperand targetOperand)
            => new ArmInstruction(
                ArmInstrKind.B,
                ArmOperand.SymbolOperand(targetOperand.Symbol!, ArmRelocationKind.Branch, targetOperand.Addend));

        private void EmitLongBranch(
            List<ArmInstruction> instructions,
            List<ArmObjectRelocation> relocations,
            int offset,
            ArmOperand targetOperand,
            ArmTarget target,
            bool call)
        {
            if (target.Is64Bit)
            {
                var scratch = ArmOperand.RegisterOperand(ArmRegister.X12, 8);
                instructions.Add(ArmInstruction.Binary(
                    ArmInstrKind.Adrp,
                    scratch,
                    ArmOperand.SymbolOperand(targetOperand.Symbol!, ArmRelocationKind.Adrp, targetOperand.Addend)));
                instructions.Add(ArmInstruction.Ternary(
                    ArmInstrKind.Add,
                    scratch,
                    scratch,
                    ArmOperand.ImmediateOperand(0)));
                instructions.Add(ArmInstruction.Unary(call ? ArmInstrKind.Blr : ArmInstrKind.Br, scratch));
                relocations.Add(new ArmObjectRelocation(
                    Name,
                    offset,
                    targetOperand.Symbol!,
                    targetOperand.Addend,
                    ArmObjectRelocationKind.AArch64Adrp21));
                relocations.Add(new ArmObjectRelocation(
                    Name,
                    checked(offset + 4),
                    targetOperand.Symbol!,
                    targetOperand.Addend,
                    ArmObjectRelocationKind.AArch64AddLow12));
                return;
            }

            var armScratch = ArmOperand.RegisterOperand(ArmRegister.R12, 4);
            instructions.Add(ArmInstruction.Binary(ArmInstrKind.Movw, armScratch, ArmOperand.ImmediateOperand(0)));
            instructions.Add(ArmInstruction.Binary(ArmInstrKind.Movt, armScratch, ArmOperand.ImmediateOperand(0)));
            instructions.Add(ArmInstruction.Unary(call ? ArmInstrKind.Blx : ArmInstrKind.Bx, armScratch));
            relocations.Add(new ArmObjectRelocation(
                Name,
                offset,
                targetOperand.Symbol!,
                targetOperand.Addend,
                ArmObjectRelocationKind.ArmMovw16));
            relocations.Add(new ArmObjectRelocation(
                Name,
                checked(offset + 4),
                targetOperand.Symbol!,
                targetOperand.Addend,
                ArmObjectRelocationKind.ArmMovt16));
        }

        private string CreateRelaxationLabel()
        {
            while (true)
            {
                var label = $"__arm_relax_skip_{_nextRelaxationLabelId++}";
                if (!_labels.ContainsKey(label))
                    return label;
            }
        }

        private static bool FitsSignedScaled(long displacement, int bits)
        {
            if ((displacement & 3) != 0)
                return false;
            var scaled = displacement >> 2;
            var minimum = -(1L << (bits - 1));
            var maximum = (1L << (bits - 1)) - 1;
            return scaled >= minimum && scaled <= maximum;
        }

        private static ArmCondition InvertCondition(ArmCondition condition)
            => condition switch
            {
                ArmCondition.Eq => ArmCondition.Ne,
                ArmCondition.Ne => ArmCondition.Eq,
                ArmCondition.Cs => ArmCondition.Cc,
                ArmCondition.Cc => ArmCondition.Cs,
                ArmCondition.Mi => ArmCondition.Pl,
                ArmCondition.Pl => ArmCondition.Mi,
                ArmCondition.Vs => ArmCondition.Vc,
                ArmCondition.Vc => ArmCondition.Vs,
                ArmCondition.Hi => ArmCondition.Ls,
                ArmCondition.Ls => ArmCondition.Hi,
                ArmCondition.Ge => ArmCondition.Lt,
                ArmCondition.Lt => ArmCondition.Ge,
                ArmCondition.Gt => ArmCondition.Le,
                ArmCondition.Le => ArmCondition.Gt,
                ArmCondition.Al => ArmCondition.Nv,
                ArmCondition.Nv => ArmCondition.Al,
                _ => throw new ArgumentOutOfRangeException(nameof(condition)),
            };

        private static bool IsRelaxedBranchRelocation(ArmObjectRelocationKind kind)
            => kind is ArmObjectRelocationKind.ArmBranch24 or
                ArmObjectRelocationKind.ArmCall24 or
                ArmObjectRelocationKind.AArch64Branch26 or
                ArmObjectRelocationKind.AArch64Call26 or
                ArmObjectRelocationKind.AArch64ConditionalBranch19 or
                ArmObjectRelocationKind.AArch64CompareBranch19 or
                ArmObjectRelocationKind.AArch64TestBranch14;

        private enum BranchRelaxationKind : byte
        {
            None,
            ConditionalViaBranch,
            LongBranch,
            LongCall,
        }

        private int _nextRelaxationLabelId;

        public ArmTextSection ToSection()
        {
            foreach (var label in _labels.Keys.Where(IsUnreferenced).ToList())
                _labels.Remove(label);
            return new ArmTextSection(_instructions, _labels, _relocations.ToImmutableArray());
        }

        private bool IsUnreferenced(string label)
            => label.StartsWith(".L", StringComparison.Ordinal) && !_referenced.Contains(label);
    }

    private sealed class DataSectionBuilder
    {
        private readonly List<byte> _data = new List<byte>();
        private readonly List<ArmObjectRelocation> _relocations = new List<ArmObjectRelocation>();

        public string Name { get; }
        public ArmObjectSectionKind Kind { get; }
        public int ByteLength => _data.Count;
        public int Alignment { get; private set; } = 1;

        public DataSectionBuilder(string name, ArmObjectSectionKind kind)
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
            return aligned;
        }

        public void DefineSymbol(string name, int offset, int size, ArmObjectSymbolBinding binding, List<ArmObjectSymbol> symbols)
            => symbols.Add(new ArmObjectSymbol(name, Name, offset, size, binding, ArmObjectSymbolKind.Object));

        public void AddRelocation(int offset, string symbol, long addend, ArmObjectRelocationKind kind)
            => _relocations.Add(new ArmObjectRelocation(Name, offset, symbol, addend, kind));

        public void EmitByte(byte value)
            => _data.Add(value);

        public void EmitBytes(byte[] bytes, int count)
        {
            count = Math.Min(count, bytes.Length);
            for (var i = 0; i < count; i++)
                _data.Add(bytes[i]);
        }

        public void EmitZero(int count)
        {
            for (var i = 0; i < count; i++)
                _data.Add(0);
        }

        public void EmitInteger(long value, int size, TargetEndianness endianness)
        {
            var raw = unchecked((ulong)value);
            if (endianness == TargetEndianness.Little)
            {
                for (var i = 0; i < size; i++)
                    _data.Add((byte)(raw >> (i * 8)));
            }
            else
            {
                for (var i = size - 1; i >= 0; i--)
                    _data.Add((byte)(raw >> (i * 8)));
            }
        }

        public ArmDataSection ToSection()
            => new ArmDataSection(Name, Kind, Alignment, _data.ToImmutableArray(), 0, _relocations.ToImmutableArray());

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
            ArmObjectSymbolBinding binding,
            List<ArmObjectSymbol> symbols,
            bool isTentative = false)
            => symbols.Add(new ArmObjectSymbol(name, Name, offset, size, binding, ArmObjectSymbolKind.Object, isTentative));

        public ArmDataSection ToSection()
            => new ArmDataSection(Name, ArmObjectSectionKind.Bss, Alignment, ImmutableArray<byte>.Empty, ByteLength, ImmutableArray<ArmObjectRelocation>.Empty);

        private static int AlignUp(int value, int alignment)
        {
            if (alignment <= 1)
                return value;
            var remainder = value % alignment;
            return remainder == 0 ? value : checked(value + alignment - remainder);
        }
    }
}
