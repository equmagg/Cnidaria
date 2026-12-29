using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;

namespace Cnidaria.Cpp;

internal sealed partial class Gimplifier
{
    // A base class subobject can be shorter than an object of its own, since what follows moves into its padding
    private sealed class ClassInfo(C.TagSymbol tag, C.TagSymbol baseTag)
    {
        public C.QualifiedType Type { get; } = new(new C.TagType(tag));
        public C.QualifiedType BaseType { get; } = new(new C.TagType(baseTag));
        public bool HasReusablePadding => !ReferenceEquals(tag, baseTag);
    }

    // A null symbol stands for the table pointer
    private readonly record struct MemberKey(C.TagSymbol Tag, Symbol? Member);

    private enum SlotKind : byte
    {
        Call,
        Destroy,
        Delete,
    }

    private readonly record struct Slot(FunctionSymbol Function, SlotKind Kind);

    // One table of a class, which serves a subobject and those that share its table pointer
    private readonly record struct TablePart(Subobject Subobject, int AddressPoint);

    private sealed record Table(C.VariableSymbol Symbol, ImmutableArray<TablePart> Parts)
    {
        public int GetAddressPoint(Subobject part)
        {
            while (part.Sharer is Subobject sharer)
                part = sharer;
            return Parts.First(item => ReferenceEquals(item.Subobject, part)).AddressPoint;
        }
    }

    // The table pointers a class with virtual bases gives the constructors of its bases, as each object of a class can have them elsewhere
    private sealed record TableList(ImmutableArray<(Subobject Whole, Subobject Part)> Items, Dictionary<Subobject, int> Starts, int SecondaryStart);

    // An object of a class with virtual bases is made as a whole, or as a part that leaves them to what contains it
    private enum FunctionVariant : byte
    {
        Complete,
        Base,
        Deleting,
    }

    private readonly Dictionary<ClassSymbol, ClassInfo> _classes = [];
    private readonly Dictionary<MemberKey, C.FieldSymbol> _fields = [];
    private readonly Dictionary<C.FieldSymbol, Symbol?> _origins = [];
    private readonly Dictionary<ClassSymbol, ImmutableArray<Slot>> _slots = [];
    private readonly Dictionary<(ClassSymbol Class, bool IsVirtual), ImmutableArray<Symbol>> _tableOffsets = [];
    private readonly Dictionary<ClassSymbol, Table> _tables = [];
    private readonly Dictionary<ClassSymbol, TableList> _tableLists = [];
    private readonly Dictionary<ClassSymbol, C.VariableSymbol> _tableListSymbols = [];
    private readonly Dictionary<string, C.FunctionSymbol> _thunks = new(StringComparer.Ordinal);

    private C.QualifiedType TablePointerType => PointerTo(VoidPointerType);

    // Representation

    private ClassInfo GetClass(ClassSymbol @class)
    {
        if (_classes.TryGetValue(@class, out ClassInfo? info))
            return info;

        C.TagKind kind = @class.IsUnion ? C.TagKind.Union : C.TagKind.Struct;
        string name = @class.DeclaringSyntax is ClassSpecifierSyntax syntax && syntax.Name is null ? "<anonymous " + @class.Name + ">" : @class.QualifiedName;
        var tag = new C.TagSymbol(name, kind, null);
        bool hasBaseTag = @class.Layout is ClassLayout layout && !layout.IsEmpty && layout.NonVirtualSize < layout.Size;
        C.TagSymbol baseTag = hasBaseTag ? new C.TagSymbol(name + " <base>", kind, null) : tag;
        info = new ClassInfo(tag, baseTag);
        _classes.Add(@class, info);
        if (@class.Layout is null)
            return info;

        DefineFields(@class, tag, @class.Layout.Size);
        if (hasBaseTag)
            DefineFields(@class, baseTag, @class.Layout.NonVirtualSize);
        return info;
    }

    private void DefineFields(ClassSymbol @class, C.TagSymbol tag, long size)
    {
        ClassLayout layout = @class.Layout!;
        var entries = new List<(Symbol? Member, string Name, C.QualifiedType Type, C.FieldPlacement Placement)>();
        if (layout.HasOwnTablePointer)
            entries.Add((null, "<table>", TablePointerType, C.FieldPlacement.ForMember(0)));
        foreach (BaseClass @base in @class.Bases)
        {
            if (!@base.Type.IsEmpty && !@base.IsVirtual)
                entries.Add((@base.Type, @base.Type.Name, GetClass(@base.Type).BaseType, C.FieldPlacement.ForMember(checked((int)layout.GetBaseOffset(@base.Type)))));
        }

        foreach (FieldSymbol field in @class.Fields)
        {
            if (!field.IsWithoutStorage)
                entries.Add((field, field.Name, Translate(field.Type), layout.GetPlacement(field)));
        }

        // An empty class still has a byte
        if (entries.Count == 0)
            entries.Add((null, "<empty>", ByteType, C.FieldPlacement.ForMember(0)));

        var fields = ImmutableArray.CreateBuilder<C.FieldSymbol>(entries.Count);
        var placements = new Dictionary<C.FieldSymbol, C.FieldPlacement>();
        foreach ((Symbol? member, string name, C.QualifiedType type, C.FieldPlacement placement) in entries.OrderBy(static entry => entry.Placement.ByteOffset * 8L + entry.Placement.BitOffset))
        {
            var field = new C.FieldSymbol(name, type, tag, fields.Count, null, placement.IsBitField ? placement.BitWidth : null);
            fields.Add(field);
            placements.Add(field, placement);
            _fields.TryAdd(new MemberKey(tag, member), field);
            _origins.Add(field, member);
        }

        tag.TryDefineFields(fields.MoveToImmutable(), new C.TagLayout(checked((int)size), layout.Alignment, placements));
    }

    private C.GimplePlace Member(C.GimplePlace place, Symbol? member)
    {
        if (member is FieldSymbol empty && empty.IsWithoutStorage)
            return EmptyMember(place, empty.ContainingClass!.Layout!.GetPlacement(empty).ByteOffset, GetClass((ClassSymbol)empty.Type.Type).Type);

        C.FieldSymbol field = _fields[new MemberKey(((C.TagType)place.Type.Type).Symbol, member)];
        return CreateMember(place, field, new C.QualifiedType(field.Type.Type, field.Type.Qualifiers | (place.Type.Qualifiers & C.TypeQualifiers.Volatile)));
    }

    /// <summary>Gets a direct base of an object that is not virtual</summary>
    private C.GimplePlace BaseMember(C.GimplePlace place, ClassSymbol @class, ClassSymbol @base)
    {
        return @base.IsEmpty ? EmptyMember(place, @class.Layout!.GetBaseOffset(@base), GetClass(@base).Type) : Member(place, @base);
    }

    // The classes of the backend do not know about parts without storage
    private C.GimplePlace EmptyMember(C.GimplePlace place, long offset, C.QualifiedType type)
        => offset == 0 ? Dereference(AddressOf(place, PointerTo(type)), type) : Offset(place, CreateInteger(offset, DifferenceType), type);

    private static bool IsWithoutStorage(Symbol? member)
        => (member is ClassSymbol @class && @class.IsEmpty) || (member is FieldSymbol field && field.IsWithoutStorage);

    /// <summary>Finds the last virtual base on the way to a base class, and the distance from there or from the derived class</summary>
    private static (ClassSymbol? VirtualBase, long Offset) FindBase(ClassSymbol derived, ClassSymbol @base)
    {
        ClassSymbol? virtualBase = null;
        long offset = 0;
        while (!ReferenceEquals(derived, @base))
        {
            BaseClass next = derived.FindNextBase(@base)!;
            (virtualBase, offset) = next.IsVirtual ? (next.Type, 0) : (virtualBase, offset + derived.Layout!.GetBaseOffset(next.Type));
            derived = next.Type;
        }

        return (virtualBase, offset);
    }

    private C.GimplePlace ConvertToBase(C.GimplePlace place, ClassSymbol derived, ClassSymbol @base)
    {
        if (FindBase(derived, @base).VirtualBase is ClassSymbol virtualBase)
        {
            place = VirtualBase(place, derived, virtualBase);
            derived = virtualBase;
        }

        while (!ReferenceEquals(derived, @base))
        {
            ClassSymbol next = derived.FindNextBase(@base)!.Type;
            place = BaseMember(place, derived, next);
            derived = next;
        }

        return place;
    }

    private C.GimplePlace VirtualBase(C.GimplePlace place, ClassSymbol derived, ClassSymbol @base)
    {
        C.QualifiedType type = GetClass(@base).BaseType;
        C.GimpleValue? table = null;
        if (_state.Function is FunctionSymbol function && ReferenceEquals(function.ContainingClass, derived)
            && place is C.GimpleIndirectExpression indirect && ReferenceEquals(indirect.Address, _state.This))
        {
            if (_state.Tables is null && (function.IsConstructor || function.IsDestructor))
                return EmptyMember(place, derived.Object.GetVirtualBase(@base).Offset, type);

            // Until the bases are done the object has no table pointer
            if (_state.HasNoTable)
                table = Load(Dereference(_state.Tables!, BytePointerType));
        }

        return Dereference(AddTableEntry(AddressOf(place, BytePointerType), GetVirtualBaseEntry(derived, @base), table), type);
    }

    /// <summary>Moves a pointer to an object by what its table has at an offset</summary>
    private C.GimpleValue AddTableEntry(C.GimpleValue pointer, long entry, C.GimpleValue? table = null)
    {
        table ??= Load(Dereference(pointer, BytePointerType));
        C.GimpleValue distance = Load(Dereference(AddOffset(table, entry), DifferenceType));
        return EmitBinary(C.GimpleTreeCode.PointerPlusExpr, pointer, distance, BytePointerType);
    }

    private C.GimpleValue AddOffset(C.GimpleValue pointer, long offset)
        => offset == 0 ? pointer : EmitBinary(C.GimpleTreeCode.PointerPlusExpr, pointer, CreateInteger(offset, DifferenceType), BytePointerType);

    private C.GimpleValue ConvertPointer(C.GimpleValue pointer, long offset, C.QualifiedType type, bool isNullChecked)
        => offset == 0 ? Convert(pointer, type) : MovePointer(pointer, type, isNullChecked, () => AddOffset(Convert(pointer, BytePointerType), offset));

    private C.GimpleValue ConvertPointerToBase(C.GimpleValue pointer, ClassSymbol derived, ClassSymbol @base, C.QualifiedType type, bool isNullChecked)
    {
        (ClassSymbol? virtualBase, long offset) = FindBase(derived, @base);
        return virtualBase is null
            ? ConvertPointer(pointer, offset, type, isNullChecked)
            : MovePointer(pointer, type, isNullChecked, () => AddressOf(ConvertToBase(Dereference(pointer, GetClass(derived).Type), derived, @base), type));
    }

    private C.GimpleValue MovePointer(C.GimpleValue pointer, C.QualifiedType type, bool isNullChecked, Func<C.GimpleValue> move)
    {
        if (!isNullChecked)
            return Convert(move(), type);

        C.GimpleTemporaryValue result = CreateTemporary(type);
        C.GimpleLabel moving = CreateLabel("move"), end = CreateLabel("moved");
        Store(result, CreateZero(type));
        Emit(new C.GimpleCondStatement(C.GimpleTreeCode.NeExpr, pointer, CreateZero(pointer.Type), moving, end));
        StartBlock(moving);
        Store(result, Convert(move(), type));
        StartBlock(end);
        return result;
    }

    // Objects

    private C.GimplePlace ThisObject(ClassSymbol @class) => Dereference(_state.This!, GetClass(@class).Type);

    private C.GimpleValue GetReceiver(C.GimplePlace place, FunctionSymbol function) => AddressOf(place, PointerTo(GetClass(function.ContainingClass!).Type));

    /// <summary>Copies the bytes of an object, sparing the padding of the target when something else can live there</summary>
    private void Copy(C.GimplePlace target, C.GimplePlace source, ClassSymbol @class, bool isAssignment)
    {
        if (@class.IsEmpty)
            return;

        ClassInfo info = GetClass(@class);
        C.QualifiedType type = isAssignment && info.HasReusablePadding ? info.BaseType : WithoutQualifiers(target.Type);
        Emit(C.GimpleAssignStatement.Single(Reinterpret(target, type), Reinterpret(source, type)));
    }

    private void Destroy(C.GimplePlace place, TypeSymbol type, C.GimpleValue? tables = null)
    {
        if (!NeedsDestruction(type))
            return;

        if (type is ArrayTypeSymbol array)
        {
            (QualifiedType element, long count) = Flatten(array);
            C.QualifiedType elementType = Translate(element);
            DestroyElements(AddressOf(place, PointerTo(elementType)), CreateInteger(count, SizeType), element.Type);
            return;
        }

        FunctionSymbol destructor = ((ClassSymbol)type).Destructor!;
        if (tables is null)
            EmitCall(destructor, GetReceiver(place, destructor));
        else
            EmitCall(destructor, FunctionVariant.Base, GetReceiver(place, destructor), tables);
    }

    private void DestroyElements(C.GimpleValue start, C.GimpleValue count, TypeSymbol element)
        => ForEachElement(start, CreateInteger(0, SizeType), count, Translate(new QualifiedType(element)), isReversed: true, (place, _) => Destroy(place, element));

    // Constructors and destructors

    private void LowerInitializers(BoundFunctionDefinition definition)
    {
        ClassSymbol @class = definition.Function.ContainingClass!;
        bool hasTables = false;
        _state.HasNoTable = true;
        foreach (BoundMemberInitializer initializer in definition.Initializers)
        {
            if (ReferenceEquals(initializer.Member, @class))
            {
                C.QualifiedType type = _state.Tables is null ? GetClass(@class).Type : GetClass(@class).BaseType;
                LowerFullExpression(() => InitializePart(Dereference(_state.This!, type), initializer.Value, _state.Tables));
                AddSubobject(@class, () => ThisObject(@class), CleanupKind.Exception, () => _state.Tables);
                _state.HasNoTable = false;
                return;
            }

            if (initializer.Member is ClassSymbol @base)
            {
                if (initializer.IsVirtualBase && _state.Tables is not null)
                    continue;

                Subobject part = initializer.IsVirtualBase ? @class.Object.GetVirtualBase(@base) : GetDirectBase(@class, @base);
                LowerFullExpression(() => InitializePart(GetPlace(part), initializer.Value, GetTables(part)));
                AddBase(part, CleanupKind.Exception);
                continue;
            }

            if (!hasTables)
                StoreTablePointers(@class);
            hasTables = true;
            var field = (FieldSymbol)initializer.Member;
            LowerFullExpression(() => InitializeObject(Member(GetHolder(field, @class), field), field.Type, initializer.Value));

            // Nothing tells which member of a union is alive
            if (!field.ContainingClass!.IsUnion)
                AddSubobject(field.Type.Type, () => Member(GetHolder(field, @class), field), CleanupKind.Exception);
        }

        if (!hasTables)
            StoreTablePointers(@class);
    }

    // An initializer can name a member of an anonymous union or struct inside the class
    private C.GimplePlace GetHolder(FieldSymbol field, ClassSymbol @class)
        => ReferenceEquals(field.ContainingClass, @class) ? ThisObject(@class) : Member(GetHolder(field.ContainingClass!.AnonymousField!, @class), field.ContainingClass.AnonymousField);

    // The place is only worked out where the object is destroyed
    private void AddSubobject(TypeSymbol type, Func<C.GimplePlace> getPlace, CleanupKind kind, Func<C.GimpleValue?>? getTables = null)
    {
        if (NeedsDestruction(type))
            _state.Cleanups.Add(new Cleanup(kind, () => Destroy(getPlace(), type, getTables?.Invoke())));
    }

    private void AddBase(Subobject part, CleanupKind kind) => AddSubobject(part.Class, () => GetPlace(part), kind, () => GetTables(part));

    private static Subobject GetDirectBase(ClassSymbol @class, ClassSymbol @base) => @class.Object.Bases.First(item => ReferenceEquals(item.Class, @base) && !item.IsVirtual);

    private void InitializePart(C.GimplePlace place, BoundExpression value, C.GimpleValue? tables)
    {
        if (tables is null)
            Initialize(place, value);
        else
            Construct(place, (BoundConstruction)value, tables);
    }

    /// <summary>Gets a part of the object under construction or destruction</summary>
    private C.GimplePlace GetPlace(Subobject part)
    {
        ClassSymbol @class = _state.Function!.ContainingClass!;
        if (part.IsVirtual)
            return VirtualBase(ThisObject(@class), @class, part.Class);
        return part.Owner is Subobject owner ? BaseMember(GetPlace(owner), owner.Class, part.Class) : ThisObject(@class);
    }

    /// <summary>Gets what the constructor and destructor of a base class take their table pointers from, or null if they know them</summary>
    private C.GimpleValue? GetTables(Subobject part)
    {
        if (part.Class.VirtualBases.IsEmpty)
            return null;

        ClassSymbol @class = _state.Function!.ContainingClass!;
        int start = GetTableList(@class).Starts[part];
        return AddressOf(new C.GimpleElementAccessExpression(_state.Tables ?? CreateSymbolValue(GetTableListSymbol(@class)), CreateInteger(start, IntType), VoidPointerType), TablePointerType);
    }

    /// <summary>Lowers a destructor, whose members and bases are destroyed after the body even if it throws</summary>
    private void LowerDestructor(BoundFunctionDefinition definition)
    {
        ClassSymbol @class = definition.Function.ContainingClass!;
        int depth = _state.Cleanups.Count;
        if (!@class.IsUnion)
        {
            if (_state.Tables is null)
            {
                foreach (ClassSymbol @base in @class.VirtualBases)
                    AddBase(@class.Object.GetVirtualBase(@base), CleanupKind.Scope);
            }

            foreach (BaseClass @base in @class.Bases)
            {
                if (!@base.IsVirtual)
                    AddBase(GetDirectBase(@class, @base.Type), CleanupKind.Scope);
            }

            foreach (FieldSymbol field in @class.Fields)
                AddSubobject(field.Type.Type, () => Member(ThisObject(@class), field), CleanupKind.Scope);
        }

        C.GimpleLabel epilogue = CreateLabel("epilogue");
        (_state.Epilogue, _state.EpilogueDepth) = (epilogue, _state.Cleanups.Count);
        if (!definition.Body.Statements.IsEmpty)
            StoreTablePointers(@class);
        LowerStatement(definition.Body);
        _state.Epilogue = null;
        StartBlock(epilogue);
        CloseCleanups(depth);
    }

    private void LowerDeletingDestructor(FunctionSymbol destructor)
    {
        BindParameters(destructor);
        StartBlock(CreateLabel("entry"));
        ClassSymbol @class = destructor.ContainingClass!;
        FunctionSymbol deallocator = Binder.FindDeallocator(_tree.GlobalNamespace, @class, isArray: false, isGlobal: false, _facts.IsOverAligned(@class))
            ?? throw new LoweringException($"'{@class}' has no function that frees its memory.", destructor.DeclaringSyntax);
        if (destructor.FunctionType.IsNoexcept)
            _state.Cleanups.Add(new Cleanup(CleanupKind.Terminate));
        int depth = _state.Cleanups.Count;
        _state.Cleanups.Add(new Cleanup(CleanupKind.Scope, () => Deallocate(deallocator, _state.This!, CreateInteger(@class.Layout!.Size, SizeType), @class)));
        EmitCall(destructor, _state.This!);
        CloseCleanups(depth);
    }

    private void Deallocate(FunctionSymbol deallocator, C.GimpleValue pointer, C.GimpleValue size, TypeSymbol type)
    {
        ImmutableArray<C.ParameterSymbol> parameters = GetFunction(deallocator).FunctionType!.Parameters;
        pointer = Convert(pointer, parameters[0].Type);
        if (!deallocator.TakesSize)
            size = CreateInteger(_facts.AlignOf(type), SizeType);
        EmitCall(deallocator, parameters.Length == 1 ? [pointer] : [pointer, Convert(size, parameters[1].Type)]);
    }

    // Tables

    // A function that returns a more derived class may have to move the pointer its base would return
    private CallOffset GetResultOffset(FunctionSymbol function, FunctionSymbol overridden)
    {
        if (GetClassReferred(function) is not ClassSymbol derived || GetClassReferred(overridden) is not ClassSymbol @base || ReferenceEquals(derived, @base))
            return default;

        (ClassSymbol? virtualBase, long offset) = FindBase(derived, @base);
        return new CallOffset(offset, virtualBase is null ? 0 : GetVirtualBaseEntry(derived, virtualBase));

        static TypeSymbol? GetClassReferred(FunctionSymbol function) => function.FunctionType.ReturnType.Type switch
        {
            PointerTypeSymbol pointer => pointer.PointeeType.Type,
            ReferenceTypeSymbol reference => reference.ReferredType.Type,
            _ => null,
        };
    }

    private ImmutableArray<Slot> GetSlots(ClassSymbol @class)
    {
        if (_slots.TryGetValue(@class, out ImmutableArray<Slot> known))
            return known;

        var slots = ImmutableArray.CreateBuilder<Slot>();
        if (@class.Layout!.PrimaryBase is ClassSymbol primary)
            slots.AddRange(GetSlots(primary));
        foreach (FunctionSymbol function in @class.VirtualFunctions)
        {
            if (FindSlot(slots, function) >= 0)
                continue;

            if (function.IsDestructor)
            {
                slots.Add(new Slot(function, SlotKind.Destroy));
                slots.Add(new Slot(function, SlotKind.Delete));
            }
            else
            {
                slots.Add(new Slot(function, SlotKind.Call));
            }
        }

        known = slots.ToImmutable();
        _slots.Add(@class, known);
        return known;
    }

    private int FindSlot(IReadOnlyList<Slot> slots, FunctionSymbol function)
    {
        for (int i = 0; i < slots.Count; i++)
        {
            if (function.IsDestructor ? slots[i].Function.IsDestructor : function.Overrides(slots[i].Function) && GetResultOffset(function, slots[i].Function).IsZero)
                return i;
        }

        return -1;
    }

    /// <summary>Gets what lies in front of the table of a class from its start back: the virtual bases and, if the class is one itself, the functions, each with a distance</summary>
    private ImmutableArray<Symbol> GetTableOffsets(ClassSymbol @class, bool isVirtual)
    {
        if (_tableOffsets.TryGetValue((@class, isVirtual), out ImmutableArray<Symbol> known))
            return known;

        var offsets = ImmutableArray.CreateBuilder<Symbol>();
        if (@class.Layout!.PrimaryBase is ClassSymbol primary)
            offsets.AddRange(GetTableOffsets(primary, @class.Layout.IsPrimaryVirtual));
        foreach (Subobject @base in @class.Object.VirtualBases)
        {
            if (!offsets.Contains(@base.Class))
                offsets.Add(@base.Class);
        }

        if (isVirtual)
            AddFunctions(@class);
        known = offsets.ToImmutable();
        _tableOffsets.Add((@class, isVirtual), known);
        return known;

        // Another virtual base has its own distances
        void AddFunctions(ClassSymbol current)
        {
            ClassSymbol? first = current.Layout!.IsPrimaryVirtual ? null : current.Layout.PrimaryBase;
            if (first is not null)
                AddFunctions(first);
            foreach (FunctionSymbol function in current.VirtualFunctions)
            {
                if (FindFunction(offsets, function) < 0)
                    offsets.Add(function);
            }

            foreach (BaseClass @base in current.Bases)
            {
                if (!@base.IsVirtual && !ReferenceEquals(@base.Type, first))
                    AddFunctions(@base.Type);
            }
        }
    }

    private static int FindFunction(IReadOnlyList<Symbol> offsets, FunctionSymbol function)
    {
        for (int i = 0; i < offsets.Count; i++)
        {
            if (offsets[i] is FunctionSymbol other && (function.IsDestructor ? other.IsDestructor : !other.IsDestructor && other.Name == function.Name && Binder.IsSameFunction(other, function)))
                return i;
        }

        return -1;
    }

    // The distance to the whole object and the type information come first
    private long GetEntryOffset(int index) => -(index + 3L) * _target.PointerSize;

    private long GetVirtualBaseEntry(ClassSymbol derived, ClassSymbol @base) => GetEntryOffset(GetTableOffsets(derived, isVirtual: false).IndexOf(@base));

    /// <summary>Finds the virtual function whose unit alone has the table and the type information of a class, unless every unit makes its own</summary>
    private static FunctionSymbol? FindKeyFunction(ClassSymbol @class)
        => IsInternal(@class) ? null : @class.VirtualFunctions.FirstOrDefault(static function => !function.IsPureVirtual && !IsMergeable(function));

    private Table GetTable(ClassSymbol @class)
    {
        if (_tables.TryGetValue(@class, out Table? table))
            return table;

        table = CreateTable(@class.Object, @class, _mangler.GetTableName(@class));
        _tables.Add(@class, table);
        return table;
    }

    /// <summary>Creates the tables of an object of a class, or of a part of one that a constructor or destructor sees as a whole</summary>
    private Table CreateTable(Subobject whole, ClassSymbol owner, string name)
    {
        var parts = ImmutableArray.CreateBuilder<TablePart>();
        int length = 0;
        AddParts(whole);
        foreach (Subobject @base in whole.VirtualBases)
            AddParts(@base);

        C.VariableSymbol symbol = CreateTableSymbol(name, owner, length, out bool isExternal);
        var table = new Table(symbol, parts.ToImmutable());
        if (isExternal)
            return table;

        // Every table has the distance to the whole object and the type information in front
        var items = new List<C.GimpleValue>(length);
        foreach (TablePart part in table.Parts)
        {
            Subobject item = part.Subobject;
            foreach (Symbol target in GetTableOffsets(item.Class, item.IsVirtual).Reverse())
                items.Add(CreateInteger(FindTarget(target, item).Offset - item.Offset, VoidPointerType));
            items.Add(CreateInteger(whole.Offset - item.Offset, VoidPointerType));
            items.Add(GetAddress(GetTypeInfo(whole.Class)));
            foreach (Slot slot in GetSlots(item.Class))
                items.Add(GetImplementation(whole, item, slot, IsInternal(owner)) is C.FunctionSymbol function ? new C.GimpleAddressOfExpression(CreateSymbolValue(function), VoidPointerType) : CreateZero(VoidPointerType));
        }

        AddTable(symbol, items);
        return table;

        void AddParts(Subobject part)
        {
            // What does not depend on the whole object keeps the table it has in every other one
            if (part.Class.HasTable && part.Sharer is null && (ReferenceEquals(whole.Class, owner) || !part.Class.VirtualBases.IsEmpty || part.IsBehindVirtual))
            {
                parts.Add(new TablePart(part, length + GetTableOffsets(part.Class, part.IsVirtual).Length + 2));
                length = parts[^1].AddressPoint + GetSlots(part.Class).Length;
            }

            foreach (Subobject @base in part.Bases)
            {
                if (!@base.IsVirtual)
                    AddParts(@base);
            }
        }

        Subobject FindTarget(Symbol target, Subobject part)
        {
            if (target is not FunctionSymbol function)
                return whole.GetVirtualBase((ClassSymbol)target);

            // The function belongs to a virtual base that extends or is extended by the table
            Subobject? declaring = null;
            for (Subobject current = part; declaring is null; current = whole.GetPrimaryBase(current, current.Class.Layout)!)
            {
                if (current.IsVirtual)
                    declaring = whole.All.FirstOrDefault(item => ReferenceEquals(item.Class, function.ContainingClass) && ReferenceEquals(item.Root, current));
            }

            return whole.FindOverrider(function, declaring)!.Value.Subobject;
        }
    }

    private C.VariableSymbol CreateTableSymbol(string name, ClassSymbol owner, int length, out bool isExternal)
    {
        bool isInternal = IsInternal(owner);
        FunctionSymbol? key = FindKeyFunction(owner);
        isExternal = key is not null && !_definitions.ContainsKey(key);
        C.QualifiedType type = new(_types.ArrayOf(new C.QualifiedType(VoidPointerType.Type, C.TypeQualifiers.Const), length), C.TypeQualifiers.Const);
        C.StorageClass storage = isInternal ? C.StorageClass.Static : isExternal ? C.StorageClass.Extern : C.StorageClass.None;
        var symbol = new C.VariableSymbol(name, type, storage, null) { IsMergeable = !isInternal && key is null };
        symbol.MarkAddressTaken();
        return symbol;
    }

    private void AddTable(C.VariableSymbol symbol, IEnumerable<C.GimpleValue> items)
        => AddGlobal(symbol, new C.GimpleInitializerList(null, symbol.Type, [.. items.Select((item, index) =>
            new C.GimpleInitializerListItem(null, default, new C.GimpleExpressionInitializer(null, VoidPointerType, item), index))]));

    // Tables of a class with virtual bases for the constructors and destructors of its bases

    private TableList GetTableList(ClassSymbol @class)
    {
        if (_tableLists.TryGetValue(@class, out TableList? list))
            return list;

        Subobject whole = @class.Object;
        var items = ImmutableArray.CreateBuilder<(Subobject Whole, Subobject Part)>();
        var starts = new Dictionary<Subobject, int>();
        int secondaryStart = Add(whole);
        foreach (Subobject @base in whole.VirtualBases)
            Add(@base);

        list = new TableList(items.ToImmutable(), starts, secondaryStart);
        _tableLists.Add(@class, list);
        return list;

        int Add(Subobject part)
        {
            if (part.Class.VirtualBases.IsEmpty)
                return 0;

            starts.Add(part, items.Count);
            Subobject view = ReferenceEquals(part, whole) ? whole : part.CreateView(whole);
            items.Add((view, view));
            foreach (Subobject @base in part.Bases)
            {
                if (!@base.IsVirtual)
                    Add(@base);
            }

            int start = items.Count;
            foreach (Subobject @base in GetSecondaryParts(view))
                items.Add((view, @base));
            return start;
        }
    }

    // The table of anything else is the same in every object
    private static IEnumerable<Subobject> GetSecondaryParts(Subobject whole)
        => whole.All.Skip(1).Where(static part => part.Class.HasTable && (part.IsBehindVirtual || !part.Class.VirtualBases.IsEmpty) && (part.IsVirtual || part.Sharer is null));

    private C.VariableSymbol GetTableListSymbol(ClassSymbol @class)
    {
        if (_tableListSymbols.TryGetValue(@class, out C.VariableSymbol? symbol))
            return symbol;

        ImmutableArray<(Subobject Whole, Subobject Part)> items = GetTableList(@class).Items;
        symbol = CreateTableSymbol(_mangler.GetTableListName(@class), @class, items.Length, out bool isExternal);
        _tableListSymbols.Add(@class, symbol);
        if (isExternal)
            return symbol;

        var tables = new Dictionary<Subobject, Table>();
        foreach ((Subobject whole, _) in items)
        {
            if (!tables.ContainsKey(whole))
                tables.Add(whole, ReferenceEquals(whole, @class.Object) ? GetTable(@class) : CreateTable(whole, @class, _mangler.GetConstructionTableName(@class, whole)));
        }

        AddTable(symbol, items.Select(item => GetTableAddress(tables[item.Whole], item.Part, VoidPointerType)));
        return symbol;
    }

    private C.GimpleAddressOfExpression GetTableAddress(Table table, Subobject part, C.QualifiedType type)
        => new(new C.GimpleElementAccessExpression(CreateSymbolValue(table.Symbol), CreateInteger(table.GetAddressPoint(part), IntType), VoidPointerType), type);

    /// <summary>Gets what a slot of the table of a part calls, or null if the table of another part is used for that</summary>
    private C.FunctionSymbol? GetImplementation(Subobject whole, Subobject part, Slot slot, bool isInternal)
    {
        // The object is seen as the first class with an override along the bases that share the table pointer
        Subobject declaring = part;
        FunctionSymbol? declared;
        while ((declared = declaring.Class.VirtualFunctions.FirstOrDefault(candidate => candidate.Overrides(slot.Function))) is null)
        {
            Subobject primary = whole.GetPrimaryBase(declaring, declaring.Class.Layout)!;
            if (!ReferenceEquals(primary.Sharer, declaring))
                return null;
            declaring = primary;
        }

        (FunctionSymbol function, Subobject target) = whole.FindOverrider(declared, declaring)!.Value;
        if (function.IsPureVirtual || function.IsDeleted)
            return GetRuntimeFunction("__cxa_pure_virtual", VoidType);

        // Past a virtual base the distance is not the same in all objects, so its table has it
        Subobject start = declaring;
        while (!ReferenceEquals(start, target) && !start.IsVirtual)
            start = start.Owner!;
        CallOffset offset = ReferenceEquals(start, target)
            ? new CallOffset(target.Offset - part.Offset, 0)
            : new CallOffset(start.Offset - part.Offset, GetEntryOffset(FindFunction(GetTableOffsets(start.Class, isVirtual: true), declared)));
        return GetThunk(function, slot, offset, isInternal);
    }

    private C.FunctionSymbol GetThunk(FunctionSymbol function, Slot slot, CallOffset thisOffset, bool isInternal)
    {
        C.FunctionSymbol target = GetFunction(function, slot.Kind == SlotKind.Delete ? FunctionVariant.Deleting : FunctionVariant.Complete);
        CallOffset resultOffset = slot.Kind == SlotKind.Call ? GetResultOffset(function, slot.Function) : default;
        if (thisOffset.IsZero && resultOffset.IsZero)
            return target;

        string name = _mangler.GetThunkName(function, slot.Kind == SlotKind.Delete ? "D0" : null, thisOffset, resultOffset);
        if (_thunks.TryGetValue(name, out C.FunctionSymbol? thunk))
            return thunk;
        if (function.FunctionType.IsVariadic)
            throw new LoweringException($"'{function.ToDisplayString()}' takes variable arguments and overrides a function of a base class that is not the first.", function.DeclaringSyntax);

        C.FunctionType type = target.FunctionType!;
        type = _types.FunctionReturning(type.ReturnType, [.. type.Parameters.Select(static parameter => new C.ParameterSymbol(parameter.Name, parameter.Type, null))], hasPrototype: true, isVariadic: false);
        thunk = new C.FunctionSymbol(name, new C.QualifiedType(type), isInternal ? C.StorageClass.Static : C.StorageClass.None, C.FunctionSpecifiers.None, isDefinition: true, null) { IsMergeable = !isInternal };
        _thunks.Add(name, thunk);
        LowerSyntheticFunction(thunk, () =>
        {
            int receiver = PassesByAddress(function.FunctionType.ReturnType.Type) ? 1 : 0;
            ImmutableArray<C.GimpleValue> arguments = [.. type.Parameters.Select((parameter, index) => index == receiver ? MoveReceiver(parameter) : CreateSymbolValue(parameter))];
            C.GimpleValue? result = EmitCall(CreateSymbolValue(target), type, arguments, function.IsNoReturn, function.FunctionType.IsNoexcept);
            if (!resultOffset.IsZero)
                result = MovePointer(result!, type.ReturnType, isNullChecked: function.FunctionType.ReturnType.Type is PointerTypeSymbol, () => MoveResult(result!));
            if (!IsTerminated)
                Emit(new C.GimpleReturnStatement(thunk, result));
        });
        return thunk;

        C.GimpleValue MoveReceiver(C.ParameterSymbol parameter)
        {
            C.GimpleValue pointer = AddOffset(Convert(CreateSymbolValue(parameter), BytePointerType), thisOffset.Fixed);
            return Convert(thisOffset.Entry == 0 ? pointer : AddTableEntry(pointer, thisOffset.Entry), parameter.Type);
        }

        C.GimpleValue MoveResult(C.GimpleValue result)
        {
            C.GimpleValue pointer = Convert(result, BytePointerType);
            return AddOffset(resultOffset.Entry == 0 ? pointer : AddTableEntry(pointer, resultOffset.Entry), resultOffset.Fixed);
        }
    }

    /// <summary>Gets the table pointer of an object, which it shares with its primary base</summary>
    private C.GimplePlace TablePointer(C.GimplePlace place, ClassSymbol @class)
    {
        while (!@class.Layout!.HasOwnTablePointer)
        {
            ClassSymbol primary = @class.Layout.PrimaryBase!;
            place = Member(place, primary);
            @class = primary;
        }

        return Member(place, null);
    }

    private void StoreTablePointers(ClassSymbol @class)
    {
        if (!@class.HasTable)
            return;

        Table table = GetTable(@class);
        Subobject whole = @class.Object;
        if (_state.Tables is not C.GimpleValue tables)
        {
            _state.HasNoTable = false;
            foreach (TablePart part in table.Parts)
                StorePointer(part.Subobject, GetTableAddress(table, part.Subobject, TablePointerType));
            return;
        }

        // The first pointer leads to the virtual bases
        TableList list = GetTableList(@class);
        StorePointer(whole, LoadPointer(0));
        _state.HasNoTable = false;
        int next = list.SecondaryStart;
        foreach (Subobject part in GetSecondaryParts(whole))
            StorePointer(part, LoadPointer(next++));
        foreach (TablePart part in table.Parts)
        {
            if (part.Subobject.Class.VirtualBases.IsEmpty && !part.Subobject.IsBehindVirtual)
                StorePointer(part.Subobject, GetTableAddress(table, part.Subobject, TablePointerType));
        }

        void StorePointer(Subobject part, C.GimpleValue pointer) => Store(TablePointer(GetPlace(part), part.Class), pointer);

        C.GimpleValue LoadPointer(int index) => Convert(Load(new C.GimpleElementAccessExpression(tables, CreateInteger(index, IntType), VoidPointerType)), TablePointerType);
    }

    private C.GimplePlace? EmitVirtualCall(FunctionSymbol function, C.GimplePlace receiver, bool isDeleting, ImmutableArray<C.GimpleValue> arguments)
    {
        ClassSymbol @class = function.ContainingClass!;
        int slot = FindSlot(GetSlots(@class), function) + (isDeleting ? 1 : 0);
        C.FunctionType signature = GetSignature(function.FunctionType, @class, []);
        C.GimpleValue table = Load(TablePointer(Reinterpret(receiver, GetClass(@class).Type), @class));
        C.GimpleValue code = Load(new C.GimpleElementAccessExpression(table, CreateInteger(slot, IntType), VoidPointerType));
        return EmitCall(Convert(code, PointerTo(new C.QualifiedType(signature))), signature, arguments, function.IsNoReturn, function.FunctionType.IsNoexcept, new C.GimpleVirtualTarget(GetClass(@class).Type, slot));
    }
}
