using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;

namespace Cnidaria.Cpp;

///<summary>Gives the size of a class and where its bases and members sit, as the Itanium C++ ABI lays them out</summary>
public sealed class ClassLayout
{
    private readonly Dictionary<FieldSymbol, C.FieldPlacement> _fields = [];
    private readonly Dictionary<ClassSymbol, long> _bases = [];

    // The offsets of all empty subobjects, since two of one type must not share an address
    private readonly HashSet<(ClassSymbol Type, long Offset)> _emptySubobjects = [];

    private ClassLayout()
    {
    }

    public long Size { get; private set; }
    public int Alignment { get; private set; } = 1;

    /// <summary>Gets the size without tail padding, which the members of a derived class can move into</summary>
    public long DataSize { get; private set; }

    /// <summary>Gets what a base class subobject takes up at least</summary>
    public long NonVirtualSize { get; private set; }
    public bool IsEmpty { get; private set; }

    /// <summary>Tells that the class starts with a table pointer of its own instead of sharing that of its primary base</summary>
    public bool HasOwnTablePointer { get; private set; }

    /// <summary>Gets the base at offset zero whose table pointer the class shares</summary>
    public ClassSymbol? PrimaryBase { get; private set; }

    public C.FieldPlacement GetPlacement(FieldSymbol field) => _fields[field];

    /// <summary>Gets the offset of a direct base</summary>
    public long GetBaseOffset(ClassSymbol @base) => _bases[@base];

    internal static ClassLayout Compute(ClassSymbol @class, TypeFacts facts)
    {
        var layout = new ClassLayout();
        layout.PlaceBases(@class, facts);
        layout.PlaceFields(@class, facts);

        layout.IsEmpty = !@class.IsPolymorphic
            && !@class.IsUnion
            && @class.Bases.All(static @base => @base.Type.IsEmpty)
            && @class.Fields.All(static field => field.IsUnnamedBitField && field.BitWidth == 0);

        layout.Alignment = Math.Max(layout.Alignment, @class.RequestedAlignment);
        layout.Size = AlignTo(Math.Max(Math.Max(layout.Size, layout.DataSize), 1), layout.Alignment);
        layout.NonVirtualSize = layout.IsEmpty ? 0 : layout.DataSize;

        // Nothing moves into the padding of a class that C could have declared
        if (IsPodForLayout(@class))
            layout.DataSize = layout.NonVirtualSize = layout.Size;
        return layout;
    }

    private void PlaceBases(ClassSymbol @class, TypeFacts facts)
    {
        if (@class.IsPolymorphic)
        {
            PrimaryBase = @class.Bases.FirstOrDefault(static @base => @base.Type.IsPolymorphic)?.Type;
            Alignment = Math.Max(Alignment, facts.Target.PointerAlignment);
            if (PrimaryBase is not null)
            {
                PlaceBase(PrimaryBase);
            }
            else
            {
                HasOwnTablePointer = true;
                Size = DataSize = facts.Target.PointerSize;
            }
        }

        foreach (BaseClass @base in @class.Bases)
        {
            if (!ReferenceEquals(@base.Type, PrimaryBase))
                PlaceBase(@base.Type);
        }
    }

    private void PlaceBase(ClassSymbol @base)
    {
        // A base that failed to bind is left at the start
        if (@base.Layout is not ClassLayout layout)
        {
            _bases[@base] = 0;
            return;
        }

        long offset = layout.IsEmpty ? 0 : AlignTo(DataSize, layout.Alignment);
        if (layout.IsEmpty && HasConflict(layout, @base, 0))
            offset = AlignTo(DataSize, layout.Alignment);
        while (HasConflict(layout, @base, offset))
            offset += layout.Alignment;

        _bases[@base] = offset;
        AddEmptySubobjects(layout, @base, offset);
        Alignment = Math.Max(Alignment, layout.Alignment);
        if (layout.IsEmpty)
        {
            Size = Math.Max(Size, offset + layout.Size);
            return;
        }

        DataSize = offset + layout.NonVirtualSize;
        Size = Math.Max(Size, DataSize);
    }

    private void PlaceFields(ClassSymbol @class, TypeFacts facts)
    {
        long bitCursor = checked(DataSize * 8);
        long unionSize = 0;
        foreach (FieldSymbol field in @class.Fields)
        {
            TypeSymbol type = field.Type.Type;
            long size = facts.SizeOf(type);
            int alignment = Math.Max(facts.AlignOf(type), field.Alignment);
            if (@class.IsUnion)
                bitCursor = 0;

            if (field.BitWidth is not int width)
            {
                long offset = AlignTo(BytesFor(bitCursor), alignment);
                ClassSymbol? element = GetElementClass(type);
                if (element?.Layout is ClassLayout elementLayout)
                {
                    while (HasConflict(elementLayout, element, offset))
                        offset += alignment;
                    AddEmptySubobjects(elementLayout, element, offset);
                }

                _fields[field] = C.FieldPlacement.ForMember(checked((int)offset));
                Alignment = Math.Max(Alignment, alignment);
                bitCursor = checked((offset + size) * 8);
            }
            else if (width == 0)
            {
                bitCursor = AlignTo(bitCursor, size * 8);
                _fields[field] = C.FieldPlacement.ForBitField(checked((int)BytesFor(bitCursor)), 0, 0);
            }
            else
            {
                // A bit-field does not straddle a boundary of its type, and bits past the width of the type are padding
                long unit = checked(size * 8);
                int usedWidth = (int)Math.Min(width, unit);
                if (width > unit || bitCursor % unit + usedWidth > unit || field.Alignment != 0)
                    bitCursor = AlignTo(bitCursor, Math.Max(unit, field.Alignment * 8L));

                long offset = bitCursor / unit * size;
                _fields[field] = C.FieldPlacement.ForBitField(checked((int)offset), (int)(bitCursor - offset * 8), usedWidth);
                if (field.Name.Length != 0)
                    Alignment = Math.Max(Alignment, alignment);
                bitCursor = checked(bitCursor + width);
            }

            unionSize = Math.Max(unionSize, BytesFor(bitCursor));
        }

        DataSize = Math.Max(DataSize, @class.IsUnion ? unionSize : BytesFor(bitCursor));
    }

    private static ClassSymbol? GetElementClass(TypeSymbol type)
    {
        while (type is ArrayTypeSymbol array)
            type = array.ElementType.Type;
        return type as ClassSymbol;
    }

    private bool HasConflict(ClassLayout layout, ClassSymbol type, long offset)
        => _emptySubobjects.Count != 0
            && ((layout.IsEmpty && _emptySubobjects.Contains((type, offset)))
                || layout._emptySubobjects.Any(item => _emptySubobjects.Contains((item.Type, item.Offset + offset))));

    private void AddEmptySubobjects(ClassLayout layout, ClassSymbol type, long offset)
    {
        if (layout.IsEmpty)
            _emptySubobjects.Add((type, offset));
        foreach ((ClassSymbol item, long itemOffset) in layout._emptySubobjects)
            _emptySubobjects.Add((item, itemOffset + offset));
    }

    // What the ABI means by a POD is the definition of C++98, where a private member already rules it out
    private static bool IsPodForLayout(ClassSymbol @class)
        => @class.Bases.IsEmpty
            && !@class.IsPolymorphic
            && @class.Constructors.All(static function => !function.IsUserProvided)
            && (@class.Destructor is null || !@class.Destructor.IsUserProvided)
            && @class.Scope.LookupLocal("operator=").OfType<FunctionSymbol>().All(static function => function.SpecialMember != SpecialMember.CopyAssignment || !function.IsUserProvided)
            && @class.Fields.All(static field => field.Accessibility == Accessibility.Public
                && !field.Type.Type.IsReference
                && (GetElementClass(field.Type.Type) is not ClassSymbol element || IsPodForLayout(element)));

    private static long BytesFor(long bits) => (bits + 7) / 8;

    private static long AlignTo(long value, long alignment) => checked((value + alignment - 1) / alignment * alignment);
}
