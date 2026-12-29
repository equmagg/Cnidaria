using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;

namespace Cnidaria.C;

internal readonly record struct NativeUnwindInfo(
    string Symbol,
    int FrameSize,
    int ReturnAddressOffset,
    int FramePointerOffset,
    ImmutableArray<(MachineRegister Register, int Offset, int Size)> SavedRegisters);

internal enum UnwindStepKind : byte
{
    Push,
    Allocate,

    /// <summary>Stores a register at an offset from the stack pointer</summary>
    Save,

    /// <summary>Makes a register a copy of the stack pointer</summary>
    SetFrame,
}

/// <summary>What one instruction of a prologue does, with its end as an offset from the start of the function</summary>
internal readonly record struct UnwindStep(UnwindStepKind Kind, int CodeOffset, MachineRegister Register, int Value);

/// <summary>A call whose exceptions do not simply go to the caller</summary>
/// <param name="FollowsPlainCall">Tells that exceptions of a call since the previous site do go to the caller</param>
internal readonly record struct UnwindSite(string ReturnLabel, string? LandingPad, GimpleLandingPadStatement? Receiver, bool FollowsPlainCall);

internal sealed class UnwindFunction(string label, string endLabel, int start, string? personality)
{
    private readonly int _start = start;
    private bool _hasPlainCall;

    public string Label { get; } = label;
    public string EndLabel { get; } = endLabel;

    /// <summary>Gets the routine that reads the sites</summary>
    public string? Personality { get; } = personality;
    public List<UnwindStep> Steps { get; } = new();
    public List<UnwindSite> Sites { get; } = new();

    /// <summary>Gets or sets whether nothing called this function</summary>
    public bool IsOutermost { get; set; }

    public void AddStep(UnwindStepKind kind, int codePosition, MachineRegister register, int value)
        => Steps.Add(new UnwindStep(kind, codePosition - _start, register, value));

    public void AddPlainCall() => _hasPlainCall = true;

    public void AddSite(string returnLabel, string? landingPad, LirInstruction? receiver)
    {
        Sites.Add(new UnwindSite(returnLabel, landingPad, receiver?.SourceStatement as GimpleLandingPadStatement, _hasPlainCall));
        _hasPlainCall = false;
    }
}

internal enum UnwindReferenceKind : byte
{
    /// <summary>The distance from the field itself</summary>
    PcRelative,

    /// <summary>The distance from the start of the image</summary>
    ImageRelative,

    /// <summary>The distance from another label</summary>
    Distance,
}

internal readonly record struct UnwindReference(int Offset, UnwindReferenceKind Kind, string Label, int Addend = 0, string? Origin = null);

/// <summary>The bytes of a section and the 32-bit fields in it that a linker has to fill in</summary>
internal sealed class UnwindSection(string name, TargetEndianness endianness)
{
    private const int PaddedLength = 4;

    private readonly List<byte> _bytes = new();

    public string Name { get; } = name;

    /// <summary>Gets or sets a label for the start of the section</summary>
    public string? Label { get; set; }
    public int Length => _bytes.Count;
    public IReadOnlyList<byte> Bytes => _bytes;
    public List<UnwindReference> References { get; } = new();

    public void AddByte(int value) => _bytes.Add(checked((byte)value));

    public void AddHalf(int value)
    {
        Span<byte> bytes = stackalloc byte[2];
        if (endianness == TargetEndianness.Little)
            BinaryPrimitives.WriteUInt16LittleEndian(bytes, checked((ushort)value));
        else
            BinaryPrimitives.WriteUInt16BigEndian(bytes, checked((ushort)value));
        _bytes.AddRange(bytes);
    }

    public int AddWord(int value)
    {
        int offset = Length;
        Span<byte> bytes = stackalloc byte[4];
        Write(bytes, value);
        _bytes.AddRange(bytes);
        return offset;
    }

    public void SetWord(int offset, int value)
    {
        Span<byte> bytes = stackalloc byte[4];
        Write(bytes, value);
        for (int i = 0; i < bytes.Length; i++)
            _bytes[offset + i] = bytes[i];
    }

    public void AddReference(UnwindReferenceKind kind, string label, int addend = 0, string? origin = null)
        => References.Add(new UnwindReference(AddWord(0), kind, label, addend, origin));

    public void AddUnsigned(int value)
    {
        for (; value >= 0x80; value >>= 7)
            _bytes.Add((byte)(value | 0x80));
        _bytes.Add((byte)value);
    }

    public void AddSigned(int value)
    {
        for (; value is < -64 or > 63; value >>= 7)
            _bytes.Add((byte)(value | 0x80));
        _bytes.Add((byte)(value & 0x7f));
    }

    /// <summary>Reserves an unsigned number that is long enough for any section</summary>
    public int AddPaddedUnsigned()
    {
        int offset = Length;
        for (int i = 0; i < PaddedLength; i++)
            _bytes.Add(0);
        return offset;
    }

    public void SetPaddedUnsigned(int offset, int value)
    {
        for (int i = 0; i < PaddedLength; i++, value >>= 7)
            _bytes[offset + i] = (byte)(value & 0x7f | (i == PaddedLength - 1 ? 0 : 0x80));
        ArgumentOutOfRangeException.ThrowIfNotEqual(value, 0);
    }

    public void AddRange(UnwindSection other)
    {
        foreach (UnwindReference reference in other.References)
            References.Add(reference with { Offset = reference.Offset + Length });
        _bytes.AddRange(other._bytes);
    }

    public void Align(int alignment, byte filler = 0)
    {
        while (Length % alignment != 0)
            _bytes.Add(filler);
    }

    private void Write(Span<byte> bytes, int value)
    {
        if (endianness == TargetEndianness.Little)
            BinaryPrimitives.WriteInt32LittleEndian(bytes, value);
        else
            BinaryPrimitives.WriteInt32BigEndian(bytes, value);
    }
}

/// <summary>The numbers a platform gives to registers in its unwind tables</summary>
internal sealed record UnwindRegisters(int StackPointer, int ReturnAddress, int DataAlignment, Func<MachineRegister, int> GetNumber);

/// <summary>Collects the prologues of one object and the calls whose exceptions stay in it, and lays out the tables of the platform</summary>
/// <remarks>
/// Windows on x64 has .pdata and .xdata, everything else .eh_frame. Both lead to the same description of the handlers, which the
/// personality routines of the Itanium C++ ABI read. The numbers of the caught types are the same in all functions of an object,
/// so they share one table of types
/// </remarks>
internal sealed class UnwindTables
{
    /// <summary>The runtime function that starts the unwinding</summary>
    public const string UnwinderName = "_Unwind_RaiseException";

    /// <summary>The runtime function that goes on with it after a cleanup</summary>
    public const string ResumeName = "_Unwind_Resume";

    /// <summary>Tells whether a function of the runtime walks the frames, which makes a link need the tables</summary>
    public static bool IsUnwinder(string? name) => name is UnwinderName or ResumeName;

    /// <summary>The symbol through which the unwinder finds the frames of its own module</summary>
    public const string HeaderName = "__GNU_EH_FRAME_HDR";
    public const string HeaderSectionName = ElfImageBuilder.UnwindSectionName;
    public const string FrameSectionName = ".eh_frame";

    /// <summary>The length of the empty entry that ends the frames of a link</summary>
    public const int TerminatorLength = 4;

    private const string FrameStartName = "__EH_FRAME_BEGIN__";
    private const string HandlerSectionName = ".gcc_except_table";
    private const string FunctionSectionName = PeTables.UnwindSectionName;
    private const string UnwindInfoSectionName = ".xdata";

    private const byte OmittedPointer = 0xff;
    private const byte UnsignedPointer = 0x03;
    private const byte RelativePointer = 0x1b;
    private const byte HeaderRelativePointer = 0x3b;

    private const byte AdvanceShort = 0x40;
    private const byte OffsetShort = 0x80;
    private const byte Advance1 = 0x02;
    private const byte Advance2 = 0x03;
    private const byte OffsetExtended = 0x05;
    private const byte UndefinedRegister = 0x07;
    private const byte DefineFrame = 0x0c;
    private const byte DefineFrameRegister = 0x0d;
    private const byte DefineFrameOffset = 0x0e;

    private const int ExtendedInitialLength = -1;

    private readonly TargetInfo _target;
    private readonly UnwindRegisters _registers;
    private readonly Func<string, string> _createLabel;
    private readonly Func<string, string> _getFunctionLabel;
    private readonly Func<Symbol, string> _getSymbolLabel;
    private readonly List<UnwindFunction> _functions = new();
    private readonly Dictionary<int, Symbol> _types = new();
    private readonly List<int> _typeTableReferences = new();

    public UnwindTables(TargetInfo target, UnwindRegisters registers, Func<string, string> createLabel, Func<string, string> getFunctionLabel, Func<Symbol, string> getSymbolLabel)
    {
        _target = target;
        _registers = registers;
        _createLabel = createLabel;
        _getFunctionLabel = getFunctionLabel;
        _getSymbolLabel = getSymbolLabel;
    }

    /// <summary>Tells whether the operating system unwinds the stack of a target itself</summary>
    public static bool IsStructured(TargetInfo target)
        => target.OperatingSystem == OperatingSystemKind.Windows && target.Architecture == TargetArchitectureKind.X86_64;

    /// <summary>Tells whether a target has tables. The frames of ARM on Windows do not fit what its unwinder can describe</summary>
    public static bool IsSupported(TargetInfo target)
        => target.OperatingSystem != OperatingSystemKind.Windows || target.Architecture is TargetArchitectureKind.X86_64 or TargetArchitectureKind.I386;

    public UnwindFunction AddFunction(int start, string? personality)
    {
        var function = new UnwindFunction(_createLabel("unwind_start"), _createLabel("unwind_end"), start, personality);
        _functions.Add(function);
        return function;
    }

    /// <summary>Lays out the tables of the finished code</summary>
    /// <param name="getPrologueOffset">Gives the place an offset into a function has now, if instructions changed their size</param>
    public ImmutableArray<UnwindSection> CreateSections(Func<string, int, int>? getPrologueOffset = null)
    {
        getPrologueOffset ??= static (_, offset) => offset;
        return IsStructured(_target) ? CreateStructuredSections() : CreateFrameSections(getPrologueOffset);
    }

    // DWARF call frame information

    private ImmutableArray<UnwindSection> CreateFrameSections(Func<string, int, int> getPrologueOffset)
    {
        var frames = new UnwindSection(FrameSectionName, _target.Endianness);
        var handlers = new UnwindSection(HandlerSectionName, _target.Endianness);
        var commonEntries = new Dictionary<string, int>(StringComparer.Ordinal);
        string? handlerLabel = null;
        foreach (UnwindFunction function in _functions)
        {
            int handlerOffset = -1;
            if (function.Sites.Count != 0)
            {
                handlers.Align(4);
                handlerOffset = handlers.Length;
                AddHandlerData(handlers, function);
                handlerLabel ??= _createLabel("unwind_handlers");
                handlers.Label = handlerLabel;
            }

            string? personality = handlerOffset < 0 ? null : function.Personality!;
            if (!commonEntries.TryGetValue(personality ?? string.Empty, out int commonEntry))
            {
                commonEntry = AddCommonEntry(frames, personality);
                commonEntries.Add(personality ?? string.Empty, commonEntry);
            }

            int start = frames.AddWord(0);
            frames.AddWord(frames.Length - commonEntry);
            frames.AddReference(UnwindReferenceKind.PcRelative, function.Label);
            frames.AddReference(UnwindReferenceKind.Distance, function.EndLabel, 0, function.Label);
            if (handlerOffset < 0)
            {
                frames.AddUnsigned(0);
            }
            else
            {
                frames.AddUnsigned(4);
                frames.AddReference(UnwindReferenceKind.PcRelative, handlerLabel!, handlerOffset);
            }

            AddFrameInstructions(frames, function, getPrologueOffset);
            FinishEntry(frames, start);
        }

        AddTypeTable(handlers);
        return handlers.Length == 0 ? [frames] : [frames, handlers];
    }

    private int InitialFrameOffset => _target.Architecture is TargetArchitectureKind.X86_64 or TargetArchitectureKind.I386 ? _target.PointerSize : 0;

    private int AddCommonEntry(UnwindSection frames, string? personality)
    {
        int start = frames.AddWord(0);
        frames.AddWord(0);
        frames.AddByte(1);
        foreach (char letter in personality is null ? "zR\0" : "zPLR\0")
            frames.AddByte(letter);
        frames.AddUnsigned(1);
        frames.AddSigned(_registers.DataAlignment);
        frames.AddUnsigned(_registers.ReturnAddress);
        if (personality is not null)
        {
            frames.AddUnsigned(7);
            frames.AddByte(RelativePointer);
            frames.AddReference(UnwindReferenceKind.PcRelative, _getFunctionLabel(personality));
            frames.AddByte(RelativePointer);
        }
        else
        {
            frames.AddUnsigned(1);
        }

        frames.AddByte(RelativePointer);
        frames.AddByte(DefineFrame);
        frames.AddUnsigned(_registers.StackPointer);
        frames.AddUnsigned(InitialFrameOffset);
        if (InitialFrameOffset != 0)
            AddSavedRegister(frames, _registers.ReturnAddress, -InitialFrameOffset);
        FinishEntry(frames, start);
        return start;
    }

    // A gap between two entries would end the section, so their padding belongs to them
    private static void FinishEntry(UnwindSection frames, int start)
    {
        frames.Align(4);
        frames.SetWord(start, frames.Length - start - 4);
    }

    private void AddFrameInstructions(UnwindSection frames, UnwindFunction function, Func<string, int, int> getPrologueOffset)
    {
        if (function.IsOutermost)
        {
            frames.AddByte(UndefinedRegister);
            frames.AddUnsigned(_registers.ReturnAddress);
            return;
        }

        int position = 0, frameOffset = InitialFrameOffset;
        bool hasFrameRegister = false;
        foreach (UnwindStep step in function.Steps)
        {
            int codeOffset = getPrologueOffset(function.Label, step.CodeOffset);
            switch (codeOffset - position)
            {
                case 0:
                    break;
                case int distance and < 0x40:
                    frames.AddByte(AdvanceShort | distance);
                    break;
                case int distance and <= byte.MaxValue:
                    frames.AddByte(Advance1);
                    frames.AddByte(distance);
                    break;
                case int distance:
                    frames.AddByte(Advance2);
                    frames.AddHalf(distance);
                    break;
            }

            position = codeOffset;
            switch (step.Kind)
            {
                case UnwindStepKind.Push:
                case UnwindStepKind.Allocate:
                    frameOffset += step.Kind == UnwindStepKind.Push ? _target.PointerSize : step.Value;
                    if (!hasFrameRegister)
                    {
                        frames.AddByte(DefineFrameOffset);
                        frames.AddUnsigned(frameOffset);
                    }

                    if (step.Kind == UnwindStepKind.Push)
                        AddSavedRegister(frames, _registers.GetNumber(step.Register), -frameOffset);
                    break;
                case UnwindStepKind.Save:
                    AddSavedRegister(frames, _registers.GetNumber(step.Register), step.Value - frameOffset);
                    break;
                default:
                    hasFrameRegister = true;
                    frames.AddByte(DefineFrameRegister);
                    frames.AddUnsigned(_registers.GetNumber(step.Register));
                    break;
            }
        }
    }

    private void AddSavedRegister(UnwindSection frames, int register, int offset)
    {
        if (offset % _registers.DataAlignment != 0 || offset > 0)
            throw new InvalidOperationException("A saved register lies where the unwind tables cannot tell.");
        if (register < 0x40)
        {
            frames.AddByte(OffsetShort | register);
        }
        else
        {
            frames.AddByte(OffsetExtended);
            frames.AddUnsigned(register);
        }

        frames.AddUnsigned(offset / _registers.DataAlignment);
    }

    /// <summary>Finds the entries of a finished frame section, each with the field that leads to its function</summary>
    public static IEnumerable<(int Entry, int FunctionField)> FindEntries(ImmutableArray<byte> frames, TargetEndianness endianness)
    {
        for (int offset = 0; offset < frames.Length;)
        {
            int length = ReadWord(offset);
            if (length == ExtendedInitialLength)
                throw new NotSupportedException("The frame section has entries of 64 bits.");
            if (length != 0 && ReadWord(offset + 4) != 0)
                yield return (offset, offset + 8);
            offset += 4 + length;
        }

        int ReadWord(int offset)
        {
            ReadOnlySpan<byte> field = frames.AsSpan(offset, 4);
            return endianness == TargetEndianness.Little ? BinaryPrimitives.ReadInt32LittleEndian(field) : BinaryPrimitives.ReadInt32BigEndian(field);
        }
    }

    /// <summary>Creates the header of the frames of a whole link, whose table is in the order of the code</summary>
    /// <param name="getFunction">Gives the symbol and the offset a field leads to</param>
    public static UnwindSection CreateHeader(ImmutableArray<byte> frames, TargetEndianness endianness, Func<int, (string Label, int Addend)> getFunction)
    {
        var header = new UnwindSection(HeaderSectionName, endianness);
        List<(int Entry, int FunctionField)> entries = [.. FindEntries(frames, endianness)];
        header.AddByte(1);
        header.AddByte(RelativePointer);
        header.AddByte(UnsignedPointer);
        header.AddByte(HeaderRelativePointer);
        header.AddReference(UnwindReferenceKind.PcRelative, FrameStartName);
        header.AddWord(entries.Count);
        foreach ((int entry, int functionField) in entries)
        {
            (string label, int addend) = getFunction(functionField);
            header.AddReference(UnwindReferenceKind.PcRelative, label, checked(addend + header.Length));
            header.AddReference(UnwindReferenceKind.PcRelative, FrameStartName, checked(entry + header.Length));
        }

        return header;
    }

    /// <summary>Gets the symbols that the header needs besides those of the code</summary>
    public static ImmutableArray<(string Name, string Section)> HeaderSymbols { get; } = [(HeaderName, HeaderSectionName), (FrameStartName, FrameSectionName)];

    // Windows x64 unwind information

    private ImmutableArray<UnwindSection> CreateStructuredSections()
    {
        const byte HandlesExceptionsAndUnwinds = 3;
        const int FlagsShift = 3;

        var functions = new UnwindSection(FunctionSectionName, _target.Endianness);
        string informationLabel = _createLabel("unwind_info");
        var information = new UnwindSection(UnwindInfoSectionName, _target.Endianness) { Label = informationLabel };
        var shared = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (UnwindFunction function in _functions)
        {
            var entry = new UnwindSection(UnwindInfoSectionName, _target.Endianness);
            bool hasHandlers = function.Sites.Count != 0;
            int frameRegister = 0;
            var codes = new List<int>();
            for (int i = function.Steps.Count - 1; i >= 0; i--)
            {
                UnwindStep step = function.Steps[i];
                AddUnwindCodes(codes, step);
                if (step.Kind == UnwindStepKind.SetFrame)
                    frameRegister = _registers.GetNumber(step.Register);
            }

            entry.AddByte(1 | (hasHandlers ? HandlesExceptionsAndUnwinds << FlagsShift : 0));
            entry.AddByte(function.Steps.Count == 0 ? 0 : function.Steps[^1].CodeOffset);
            entry.AddByte(codes.Count);
            entry.AddByte(frameRegister);
            foreach (int code in codes)
                entry.AddHalf(code);
            entry.Align(4);

            int offset = information.Length;
            if (hasHandlers)
            {
                information.AddRange(entry);
                information.AddReference(UnwindReferenceKind.ImageRelative, _getFunctionLabel(function.Personality!));
                AddHandlerData(information, function);
                information.Align(4);
            }
            else
            {
                string key = Convert.ToHexString([.. entry.Bytes]);
                if (!shared.TryAdd(key, offset))
                    offset = shared[key];
                else
                    information.AddRange(entry);
            }

            functions.AddReference(UnwindReferenceKind.ImageRelative, function.Label);
            functions.AddReference(UnwindReferenceKind.ImageRelative, function.EndLabel);
            functions.AddReference(UnwindReferenceKind.ImageRelative, informationLabel, offset);
        }

        AddTypeTable(information);
        return [functions, information];
    }

    private void AddUnwindCodes(List<int> codes, UnwindStep step)
    {
        const int PushRegister = 0, AllocateLarge = 1, AllocateSmall = 2, SetFrameRegister = 3, SaveRegister = 4, SaveRegisterFar = 5, SaveVector = 8, SaveVectorFar = 9;
        const int LargestShortSlot = ushort.MaxValue;

        switch (step.Kind)
        {
            case UnwindStepKind.Push:
                Add(PushRegister, _registers.GetNumber(step.Register));
                break;
            case UnwindStepKind.Allocate when step.Value <= 128:
                Add(AllocateSmall, step.Value / 8 - 1);
                break;
            case UnwindStepKind.Allocate when step.Value / 8 <= LargestShortSlot:
                Add(AllocateLarge, 0);
                codes.Add(step.Value / 8);
                break;
            case UnwindStepKind.Allocate:
                Add(AllocateLarge, 1);
                AddLarge(step.Value);
                break;
            case UnwindStepKind.SetFrame:
                Add(SetFrameRegister, 0);
                break;
            default:
                bool isVector = MachineRegisters.GetClass(step.Register) != RegisterClass.General;
                int scale = isVector ? 16 : 8;
                if (step.Value % scale == 0 && step.Value / scale <= LargestShortSlot)
                {
                    Add(isVector ? SaveVector : SaveRegister, _registers.GetNumber(step.Register));
                    codes.Add(step.Value / scale);
                }
                else
                {
                    Add(isVector ? SaveVectorFar : SaveRegisterFar, _registers.GetNumber(step.Register));
                    AddLarge(step.Value);
                }

                break;
        }

        void Add(int operation, int information) => codes.Add(checked((byte)step.CodeOffset) | operation << 8 | information << 12);

        void AddLarge(int value)
        {
            codes.Add(value & ushort.MaxValue);
            codes.Add(value >> 16);
        }
    }

    // Handlers

    private void AddHandlerData(UnwindSection section, UnwindFunction function)
    {
        const int SiteFieldsLength = 12;

        var actions = new UnwindSection(string.Empty, _target.Endianness);
        var sharedActions = new Dictionary<(int Selector, int Next), int>();
        var ranges = new List<(string Start, int StartOffset, string End, int EndOffset, string? LandingPad, int Action)>();
        string previousEnd = function.Label;
        string? previousPad = null;
        foreach (UnwindSite site in function.Sites)
        {
            // Unwinders look a call up by its last byte, and one that no range covers ends the program
            if (site.FollowsPlainCall)
                ranges.Add((previousEnd, 0, site.ReturnLabel, -1, null, 0));
            bool continuesRange = !site.FollowsPlainCall && previousPad == site.LandingPad;
            previousEnd = site.ReturnLabel;
            previousPad = site.LandingPad;
            if (site.LandingPad is null)
                continue;

            int action = site.Receiver is GimpleLandingPadStatement receiver ? AddActions(actions, sharedActions, receiver) : 0;
            if (continuesRange)
                ranges[^1] = ranges[^1] with { End = site.ReturnLabel };
            else
                ranges.Add((site.ReturnLabel, -1, site.ReturnLabel, 0, site.LandingPad, action));
        }

        ranges.Add((previousEnd, 0, function.EndLabel, 0, null, 0));
        section.AddByte(OmittedPointer);
        if (actions.Length == 0)
        {
            section.AddByte(OmittedPointer);
        }
        else
        {
            section.AddByte(RelativePointer);
            _typeTableReferences.Add(section.AddPaddedUnsigned());
        }

        section.AddByte(UnsignedPointer);
        section.AddUnsigned(ranges.Sum(static range => SiteFieldsLength + (range.Action < 0x80 ? 1 : range.Action < 0x4000 ? 2 : 3)));
        foreach ((string start, int startOffset, string end, int endOffset, string? landingPad, int action) in ranges)
        {
            section.AddReference(UnwindReferenceKind.Distance, start, startOffset, function.Label);
            section.AddReference(UnwindReferenceKind.Distance, end, endOffset - startOffset, start);
            if (landingPad is null)
                section.AddWord(0);
            else
                section.AddReference(UnwindReferenceKind.Distance, landingPad, 0, function.Label);
            section.AddUnsigned(action);
        }

        section.AddRange(actions);
    }

    // A record is a selector and the distance to the next one, which has to exist already. The number of a record is one above its place
    private int AddActions(UnwindSection actions, Dictionary<(int Selector, int Next), int> shared, GimpleLandingPadStatement receiver)
    {
        int next = 0;
        if (receiver.Clauses.IsEmpty)
            return next;
        if (receiver.HasCleanup && !receiver.CatchesAll)
            next = AddAction(0, next);
        for (int i = receiver.Clauses.Length - 1; i >= 0; i--)
        {
            GimpleCatchClause clause = receiver.Clauses[i];
            if (clause.Type is not null)
                _types[clause.Selector] = clause.Type;
            next = AddAction(clause.Selector, next);
        }

        return next;

        int AddAction(int selector, int following)
        {
            if (shared.TryGetValue((selector, following), out int number))
                return number;

            number = actions.Length + 1;
            actions.AddSigned(selector);
            actions.AddSigned(following == 0 ? 0 : following - 1 - actions.Length);
            shared.Add((selector, following), number);
            return number;
        }
    }

    // The table grows downwards from its end, and a type without an entry is one that catches everything
    private void AddTypeTable(UnwindSection section)
    {
        if (_typeTableReferences.Count == 0)
            return;

        section.Align(4);
        int highest = _types.Count == 0 ? 0 : _types.Keys.Max();
        for (int selector = Math.Max(highest, 1); selector > 0; selector--)
        {
            if (_types.TryGetValue(selector, out Symbol? type))
                section.AddReference(UnwindReferenceKind.PcRelative, _getSymbolLabel(type));
            else
                section.AddWord(0);
        }

        foreach (int reference in _typeTableReferences)
            section.SetPaddedUnsigned(reference, section.Length - reference - 4);
    }
}
