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

    // One table of a class, which serves the subobject at the end of the path
    private readonly record struct TablePart(ImmutableArray<ClassSymbol> Path, long Offset, int AddressPoint, ImmutableArray<Slot> Slots);

    private sealed record Table(C.VariableSymbol Symbol, ImmutableArray<TablePart> Parts);

    private readonly Dictionary<ClassSymbol, ClassInfo> _classes = [];
    private readonly Dictionary<MemberKey, C.FieldSymbol> _fields = [];
    private readonly Dictionary<C.FieldSymbol, Symbol?> _origins = [];
    private readonly Dictionary<ClassSymbol, ImmutableArray<Slot>> _slots = [];
    private readonly Dictionary<ClassSymbol, Table> _tables = [];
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
            if (!@base.Type.IsEmpty)
                entries.Add((@base.Type, @base.Type.Name, GetClass(@base.Type).BaseType, C.FieldPlacement.ForMember(checked((int)layout.GetBaseOffset(@base.Type)))));
        }

        foreach (FieldSymbol field in @class.Fields)
            entries.Add((field, field.Name, Translate(field.Type), layout.GetPlacement(field)));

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
        C.FieldSymbol field = _fields[new MemberKey(((C.TagType)place.Type.Type).Symbol, member)];
        return CreateMember(place, field, new C.QualifiedType(field.Type.Type, field.Type.Qualifiers | (place.Type.Qualifiers & C.TypeQualifiers.Volatile)));
    }

    /// <summary>Gets a direct base of an object</summary>
    private C.GimplePlace BaseMember(C.GimplePlace place, ClassSymbol @class, ClassSymbol @base)
    {
        if (!@base.IsEmpty)
            return Member(place, @base);

        long offset = @class.Layout!.GetBaseOffset(@base);
        C.QualifiedType type = GetClass(@base).Type;
        return offset == 0 ? Dereference(AddressOf(place, PointerTo(type)), type) : Offset(place, CreateInteger(offset, DifferenceType), type);
    }

    private static ImmutableArray<ClassSymbol> FindBasePath(ClassSymbol derived, ClassSymbol @base)
    {
        var path = ImmutableArray.CreateBuilder<ClassSymbol>();
        ClassSymbol current = derived;
        while (!ReferenceEquals(current, @base))
        {
            current = current.Bases.Select(static item => item.Type).First(item => item.GetDistanceTo(@base) >= 0);
            path.Add(current);
        }

        return path.ToImmutable();
    }

    private static long GetBaseOffset(ClassSymbol derived, ImmutableArray<ClassSymbol> path)
    {
        long offset = 0;
        foreach (ClassSymbol @base in path)
        {
            offset += derived.Layout!.GetBaseOffset(@base);
            derived = @base;
        }

        return offset;
    }

    private C.GimplePlace ConvertToBase(C.GimplePlace place, ClassSymbol derived, ImmutableArray<ClassSymbol> path)
    {
        foreach (ClassSymbol @base in path)
        {
            place = BaseMember(place, derived, @base);
            derived = @base;
        }

        return place;
    }

    private C.GimpleValue ConvertPointer(C.GimpleValue pointer, long offset, C.QualifiedType type, bool isNullChecked)
    {
        if (offset == 0)
            return Convert(pointer, type);
        if (!isNullChecked)
            return Move();

        C.GimpleTemporaryValue result = CreateTemporary(type);
        C.GimpleLabel move = CreateLabel("move"), end = CreateLabel("moved");
        Store(result, CreateZero(type));
        Emit(new C.GimpleCondStatement(C.GimpleTreeCode.NeExpr, pointer, CreateZero(pointer.Type), move, end));
        StartBlock(move);
        Store(result, Move());
        StartBlock(end);
        return result;

        C.GimpleValue Move() => Convert(EmitBinary(C.GimpleTreeCode.PointerPlusExpr, Convert(pointer, BytePointerType), CreateInteger(offset, DifferenceType), BytePointerType), type);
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

    private void Destroy(C.GimplePlace place, TypeSymbol type)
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
        EmitCall(GetFunction(destructor), GetReceiver(place, destructor));
    }

    private void DestroyElements(C.GimpleValue start, C.GimpleValue count, TypeSymbol element)
        => ForEachElement(start, CreateInteger(0, SizeType), count, GetClass((ClassSymbol)element).Type, isReversed: true, (place, _) => Destroy(place, element));

    // Constructors and destructors

    private void LowerInitializers(BoundFunctionDefinition definition)
    {
        ClassSymbol @class = definition.Function.ContainingClass!;
        bool hasTables = false;
        foreach (BoundMemberInitializer initializer in definition.Initializers)
        {
            if (ReferenceEquals(initializer.Member, @class))
            {
                LowerFullExpression(() => Initialize(ThisObject(@class), initializer.Value));
                return;
            }

            if (initializer.Member is ClassSymbol @base)
            {
                LowerFullExpression(() => Initialize(BaseMember(ThisObject(@class), @class, @base), initializer.Value));
                continue;
            }

            if (!hasTables)
                StoreTablePointers(@class);
            hasTables = true;
            var field = (FieldSymbol)initializer.Member;
            LowerFullExpression(() => InitializeObject(Member(GetHolder(field, @class), field), field.Type, initializer.Value));
        }

        if (!hasTables)
            StoreTablePointers(@class);
    }

    // An initializer can name a member of an anonymous union or struct inside the class
    private C.GimplePlace GetHolder(FieldSymbol field, ClassSymbol @class)
        => ReferenceEquals(field.ContainingClass, @class) ? ThisObject(@class) : Member(GetHolder(field.ContainingClass!.AnonymousField!, @class), field.ContainingClass.AnonymousField);

    private void LowerSubobjectDestruction(ClassSymbol @class)
    {
        StartBlock(_state.Epilogue!);
        if (@class.IsUnion)
            return;

        foreach (FieldSymbol field in @class.Fields.Reverse())
        {
            if (NeedsDestruction(field.Type.Type))
                Destroy(Member(ThisObject(@class), field), field.Type.Type);
        }

        foreach (BaseClass @base in @class.Bases.Reverse())
        {
            if (NeedsDestruction(@base.Type))
                Destroy(BaseMember(ThisObject(@class), @class, @base.Type), @base.Type);
        }
    }

    private void LowerDeletingDestructor(FunctionSymbol destructor)
    {
        BindParameters(destructor);
        StartBlock(CreateLabel("entry"));
        ClassSymbol @class = destructor.ContainingClass!;
        EmitCall(GetFunction(destructor), _state.This!);
        FunctionSymbol deallocator = Binder.FindDeallocator(_tree.GlobalNamespace, @class, isArray: false, isGlobal: false)
            ?? throw new LoweringException($"'{@class}' has no function that frees its memory.", destructor.DeclaringSyntax);
        Deallocate(deallocator, _state.This!, CreateInteger(@class.Layout!.Size, SizeType));
    }

    private void Deallocate(FunctionSymbol deallocator, C.GimpleValue pointer, C.GimpleValue size)
    {
        C.FunctionSymbol function = GetFunction(deallocator);
        ImmutableArray<C.ParameterSymbol> parameters = function.FunctionType!.Parameters;
        pointer = Convert(pointer, parameters[0].Type);
        EmitCall(function, parameters.Length == 1 ? [pointer] : [pointer, Convert(size, parameters[1].Type)]);
    }

    // Tables

    internal static bool Overrides(FunctionSymbol function, FunctionSymbol other)
        => ReferenceEquals(function, other) || function.OverriddenFunctions.Any(overridden => Overrides(overridden, other));

    // A function that returns a more derived class may have to move the pointer its base would return
    private static long GetResultOffset(FunctionSymbol function, FunctionSymbol overridden)
    {
        return GetClassReferred(function) is ClassSymbol derived && GetClassReferred(overridden) is ClassSymbol @base && !ReferenceEquals(derived, @base)
            ? GetBaseOffset(derived, FindBasePath(derived, @base))
            : 0;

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

    private static int FindSlot(IReadOnlyList<Slot> slots, FunctionSymbol function)
    {
        for (int i = 0; i < slots.Count; i++)
        {
            if (function.IsDestructor ? slots[i].Function.IsDestructor : Overrides(function, slots[i].Function) && GetResultOffset(function, slots[i].Function) == 0)
                return i;
        }

        return -1;
    }

    private Table GetTable(ClassSymbol @class)
    {
        if (_tables.TryGetValue(@class, out Table? table))
            return table;

        var parts = ImmutableArray.CreateBuilder<TablePart>();
        int length = 0;
        AddTableParts(@class, [], 0, isOwnTable: true, parts, ref length);

        bool isInternal = IsInternal(@class);
        C.QualifiedType type = new(_types.ArrayOf(new C.QualifiedType(VoidPointerType.Type, C.TypeQualifiers.Const), length), C.TypeQualifiers.Const);
        var symbol = new C.VariableSymbol(_mangler.GetTableName(@class), type, isInternal ? C.StorageClass.Static : C.StorageClass.None, null) { IsMergeable = !isInternal };
        symbol.MarkAddressTaken();
        table = new Table(symbol, parts.ToImmutable());
        _tables.Add(@class, table);

        // Every table starts with the distance to the whole object and the type information
        var items = ImmutableArray.CreateBuilder<C.GimpleInitializerListItem>(length);
        foreach (TablePart part in table.Parts)
        {
            Add(CreateInteger(-part.Offset, VoidPointerType));
            Add(CreateZero(VoidPointerType));
            foreach (Slot slot in part.Slots)
                Add(new C.GimpleAddressOfExpression(CreateSymbolValue(GetImplementation(@class, part, slot)), VoidPointerType));
        }

        AddGlobal(symbol, new C.GimpleInitializerList(null, type, items.MoveToImmutable()));
        return table;

        void Add(C.GimpleValue value)
            => items.Add(new C.GimpleInitializerListItem(null, default, new C.GimpleExpressionInitializer(null, VoidPointerType, value), items.Count));
    }

    private void AddTableParts(ClassSymbol @class, ImmutableArray<ClassSymbol> path, long offset, bool isOwnTable, ImmutableArray<TablePart>.Builder parts, ref int length)
    {
        if (isOwnTable)
        {
            ImmutableArray<Slot> slots = GetSlots(@class);
            parts.Add(new TablePart(path, offset, length + 2, slots));
            length += slots.Length + 2;
        }

        foreach (BaseClass @base in @class.Bases)
        {
            if (@base.Type.IsPolymorphic)
                AddTableParts(@base.Type, path.Add(@base.Type), offset + @class.Layout!.GetBaseOffset(@base.Type), !ReferenceEquals(@base.Type, @class.Layout.PrimaryBase), parts, ref length);
        }
    }

    /// <summary>Gets what a slot calls in an object of a class, which is the last override on the way to the function that opened the slot</summary>
    private C.FunctionSymbol GetImplementation(ClassSymbol @class, TablePart part, Slot slot)
    {
        long offset = 0;
        ClassSymbol current = @class;
        int depth = 0;
        while (true)
        {
            FunctionSymbol? function = slot.Kind == SlotKind.Call
                ? current.VirtualFunctions.FirstOrDefault(candidate => Overrides(candidate, slot.Function))
                : current.Destructor;
            if (function is not null)
            {
                return function.IsPureVirtual || function.IsDeleted
                    ? GetRuntimeFunction("__cxa_pure_virtual", VoidType)
                    : GetThunk(function, slot, offset - part.Offset, IsInternal(@class));
            }

            ClassSymbol next = depth < part.Path.Length ? part.Path[depth++] : current.Layout!.PrimaryBase!;
            offset += current.Layout!.GetBaseOffset(next);
            current = next;
        }
    }

    private C.FunctionSymbol GetThunk(FunctionSymbol function, Slot slot, long thisOffset, bool isInternal)
    {
        C.FunctionSymbol target = GetFunction(function, slot.Kind == SlotKind.Delete);
        long resultOffset = slot.Kind == SlotKind.Call ? GetResultOffset(function, slot.Function) : 0;
        if (thisOffset == 0 && resultOffset == 0)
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
            ImmutableArray<C.GimpleValue> arguments = [.. type.Parameters.Select((parameter, index) => index == receiver
                ? ConvertPointer(CreateSymbolValue(parameter), thisOffset, parameter.Type, isNullChecked: false)
                : CreateSymbolValue(parameter))];
            C.GimpleValue? result = EmitCall(target, arguments);
            if (resultOffset != 0)
                result = ConvertPointer(result!, resultOffset, type.ReturnType, isNullChecked: function.FunctionType.ReturnType.Type is PointerTypeSymbol);
            if (!IsTerminated)
                Emit(new C.GimpleReturnStatement(thunk, result));
        });
        return thunk;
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
        if (!@class.IsPolymorphic)
            return;

        Table table = GetTable(@class);
        foreach (TablePart part in table.Parts)
        {
            C.GimplePlace subobject = ConvertToBase(ThisObject(@class), @class, part.Path);
            C.GimplePlace start = new C.GimpleElementAccessExpression(CreateSymbolValue(table.Symbol), CreateInteger(part.AddressPoint, IntType), VoidPointerType);
            Store(TablePointer(subobject, part.Path.IsEmpty ? @class : part.Path[^1]), AddressOf(start, TablePointerType));
        }
    }

    private C.GimplePlace? EmitVirtualCall(FunctionSymbol function, C.GimplePlace receiver, bool isDeleting, ImmutableArray<C.GimpleValue> arguments)
    {
        ClassSymbol @class = function.ContainingClass!;
        int slot = FindSlot(GetSlots(@class), function) + (isDeleting ? 1 : 0);
        C.FunctionType signature = GetSignature(function.FunctionType, @class, []);
        C.GimpleValue table = Load(TablePointer(Reinterpret(receiver, GetClass(@class).Type), @class));
        C.GimpleValue code = Load(new C.GimpleElementAccessExpression(table, CreateInteger(slot, IntType), VoidPointerType));
        return EmitCall(Convert(code, PointerTo(new C.QualifiedType(signature))), signature, arguments, function.IsNoReturn, new C.GimpleVirtualTarget(GetClass(@class).Type, slot));
    }
}
