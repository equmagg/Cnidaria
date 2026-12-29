using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;

namespace Cnidaria.Cpp;

internal sealed partial class Gimplifier
{
    private readonly Dictionary<ClassSymbol, bool> _hasMemberPointers = [];
    private C.QualifiedType? _memberFunctionType;
    private C.FieldSymbol _memberFunctionField = null!;
    private C.FieldSymbol _memberAdjustmentField = null!;

    // Where the lowest bit of a code address can be set, the adjustment is doubled and its lowest bit marks a virtual function instead
    private bool MarksAdjustment => !_target.IsX86 && !_target.IsRiscV;

    // Representation

    private C.CType TranslateMemberPointer(MemberPointerTypeSymbol type) => type.IsFunctionPointer ? GetMemberFunctionType().Type : DifferenceType.Type;

    private C.QualifiedType GetMemberFunctionType()
    {
        if (_memberFunctionType is C.QualifiedType known)
            return known;

        var tag = new C.TagSymbol("<member function>", C.TagKind.Struct, null);
        _memberFunctionField = new C.FieldSymbol("ptr", VoidPointerType, tag, 0, null);
        _memberAdjustmentField = new C.FieldSymbol("adj", DifferenceType, tag, 1, null);
        tag.TryDefineFields([_memberFunctionField, _memberAdjustmentField], new C.TagLayout(2 * _target.PointerSize, _target.PointerAlignment, new Dictionary<C.FieldSymbol, C.FieldPlacement>
        {
            [_memberFunctionField] = C.FieldPlacement.ForMember(0),
            [_memberAdjustmentField] = C.FieldPlacement.ForMember(_target.PointerSize),
        }));
        _memberFunctionType = new C.QualifiedType(new C.TagType(tag));
        return _memberFunctionType.Value;
    }

    private static bool IsMemberFunctionPointer(TypeSymbol type) => type is MemberPointerTypeSymbol member && member.IsFunctionPointer;

    private C.GimplePlace FunctionPart(C.GimplePlace pointer) => CreateMember(pointer, _memberFunctionField, VoidPointerType);

    private C.GimplePlace AdjustmentPart(C.GimplePlace pointer) => CreateMember(pointer, _memberAdjustmentField, DifferenceType);

    private C.GimplePlace CreateMemberFunction(C.GimpleValue function, C.GimpleValue adjustment)
    {
        C.GimplePlace pointer = CreateLocal("member_function", GetMemberFunctionType());
        Store(FunctionPart(pointer), function);
        Store(AdjustmentPart(pointer), adjustment);
        return pointer;
    }

    /// <summary>Creates the place for a scalar that several branches give a value</summary>
    private C.GimplePlace CreateResult(C.QualifiedType type) => C.GimpleTypes.IsAggregate(type) ? CreateLocal("value", type) : CreateTemporary(type);

    // Constants

    private static long GetMemberDistance(TypeSymbol type, ClassSymbol owner)
    {
        var @class = (ClassSymbol)type;
        return @class.GetDistanceTo(owner) >= 0 ? FindBase(@class, owner).Offset : -FindBase(owner, @class).Offset;
    }

    private long GetMemberOffset(BoundMemberPointer pointer, FieldSymbol field)
    {
        ClassSymbol owner = Binder.GetMemberClass(field);
        return Binder.GetFieldOffset(owner, field) + GetMemberDistance(((MemberPointerTypeSymbol)pointer.Type.Type).ClassType, owner);
    }

    // A virtual function is known by the distance of its entry from the start of the table
    private (C.FunctionSymbol? Function, long Entry, long Adjustment) GetMemberFunction(BoundMemberPointer pointer, FunctionSymbol function)
    {
        ClassSymbol owner = function.ContainingClass!;
        long adjustment = GetMemberDistance(((MemberPointerTypeSymbol)pointer.Type.Type).ClassType, owner) * (MarksAdjustment ? 2 : 1);
        if (function.IsVirtual)
        {
            long offset = (long)FindSlot(GetSlots(owner), function) * _target.PointerSize;
            return MarksAdjustment ? (null, offset, adjustment | 1) : (null, offset | 1, adjustment);
        }

        return (GetFunction(function), 0, adjustment);
    }

    private C.GimpleValue LowerMemberPointer(BoundMemberPointer pointer)
    {
        if (pointer.Member is FieldSymbol field)
            return CreateInteger(GetMemberOffset(pointer, field), DifferenceType);

        (C.FunctionSymbol? function, long entry, long adjustment) = GetMemberFunction(pointer, (FunctionSymbol)pointer.Member);
        return CreateMemberFunction(function is null ? CreateInteger(entry, VoidPointerType) : AddressOf(CreateSymbolValue(function), VoidPointerType), CreateInteger(adjustment, DifferenceType));
    }

    private C.GimpleValue LowerNullMember(MemberPointerTypeSymbol type)
        => type.IsFunctionPointer ? CreateMemberFunction(CreateZero(VoidPointerType), CreateZero(DifferenceType)) : CreateInteger(-1, DifferenceType);

    private C.GimpleInitializer? GetStaticMemberPointer(MemberPointerTypeSymbol type, BoundExpression value)
    {
        C.QualifiedType target = Translate(new QualifiedType(type));
        if (value is not BoundMemberPointer pointer)
            return value.ConstantValue is null ? null : CreateZeroInitializer(type, target);
        if (pointer.Member is FieldSymbol field)
            return new C.GimpleExpressionInitializer(null, target, CreateInteger(GetMemberOffset(pointer, field), target));

        (C.FunctionSymbol? function, long entry, long adjustment) = GetMemberFunction(pointer, (FunctionSymbol)pointer.Member);
        return new C.GimpleInitializerList(null, target,
        [
            new C.GimpleInitializerListItem(null, default, CreateAddress(new StaticAddress(function, entry), VoidPointerType), -1),
            new C.GimpleInitializerListItem(null, default, new C.GimpleExpressionInitializer(null, DifferenceType, CreateInteger(adjustment, DifferenceType)), -1),
        ]);
    }

    // Null pointers to data members, whose bits are not zero because that is the offset of a first member

    private bool HasMemberPointer(TypeSymbol type)
    {
        switch (type)
        {
            case MemberPointerTypeSymbol member:
                return !member.IsFunctionPointer;

            case ArrayTypeSymbol array:
                return HasMemberPointer(array.ElementType.Type);

            case ClassSymbol @class:
                if (!_hasMemberPointers.TryGetValue(@class, out bool isFound))
                {
                    isFound = @class.Bases.Any(@base => HasMemberPointer(@base.Type)) || GetZeroedFields(@class).Any(field => HasMemberPointer(field.Type.Type));
                    _hasMemberPointers.Add(@class, isFound);
                }

                return isFound;

            default:
                return false;
        }
    }

    // Only the first member of a union takes part in zero initialization
    private static IEnumerable<FieldSymbol> GetZeroedFields(ClassSymbol @class)
    {
        IEnumerable<FieldSymbol> fields = @class.Fields.Where(static field => !field.IsUnnamedBitField);
        return @class.IsUnion ? fields.Take(1) : fields;
    }

    private void ZeroObject(C.GimplePlace place, TypeSymbol type)
    {
        Zero(place);
        if (HasMemberPointer(type))
            StoreNullMembers(place, type, isComplete: true);
    }

    private void StoreNullMembers(C.GimplePlace place, TypeSymbol type, bool isComplete)
    {
        switch (type)
        {
            case MemberPointerTypeSymbol:
                Store(place, CreateInteger(-1, DifferenceType));
                break;

            case ArrayTypeSymbol array:
                (QualifiedType element, long count) = Flatten(array);
                C.QualifiedType elementType = Translate(element);
                ForEachElement(AddressOf(place, PointerTo(elementType)), CreateInteger(0, SizeType), CreateInteger(count, SizeType), elementType, isReversed: false,
                    (item, _) => StoreNullMembers(item, element.Type, isComplete: true));
                break;

            case ClassSymbol @class:
                foreach (BaseClass @base in @class.Bases.Where(@base => !@base.IsVirtual && HasMemberPointer(@base.Type)))
                    StoreNullMembers(BaseMember(place, @class, @base.Type), @base.Type, isComplete: false);
                foreach (FieldSymbol field in GetZeroedFields(@class).Where(field => HasMemberPointer(field.Type.Type)))
                    StoreNullMembers(Member(place, field), field.Type.Type, isComplete: true);
                if (!isComplete)
                    break;

                foreach (Subobject @base in @class.Object.VirtualBases.Where(@base => HasMemberPointer(@base.Class)))
                    StoreNullMembers(Offset(place, CreateInteger(@base.Offset, DifferenceType), GetClass(@base.Class).BaseType), @base.Class, isComplete: false);
                break;
        }
    }

    private C.GimpleInitializer CreateZeroInitializer(TypeSymbol type, C.QualifiedType target)
    {
        if (!HasMemberPointer(type))
            return CreateZeroInitializer(target);
        if (type is MemberPointerTypeSymbol)
            return new C.GimpleExpressionInitializer(null, target, CreateInteger(-1, target));

        byte[] image = new byte[_target.SizeOf(target)];
        WriteNullMembers(image, 0, type, isComplete: true);
        return CreateByteImage(target, image);
    }

    private void WriteNullMembers(byte[] image, long offset, TypeSymbol type, bool isComplete)
    {
        if (!HasMemberPointer(type))
            return;

        switch (type)
        {
            case MemberPointerTypeSymbol:
                Write(image, offset, -1, 0, _target.PointerSize * 8, _target.PointerSize);
                break;

            case ArrayTypeSymbol array:
                long size = _facts.SizeOf(array.ElementType.Type);
                for (long i = 0; i < array.Length; i++)
                    WriteNullMembers(image, offset + i * size, array.ElementType.Type, isComplete: true);
                break;

            case ClassSymbol @class:
                foreach (BaseClass @base in @class.Bases.Where(static @base => !@base.IsVirtual))
                    WriteNullMembers(image, offset + @class.Layout!.GetBaseOffset(@base.Type), @base.Type, isComplete: false);
                foreach (FieldSymbol field in GetZeroedFields(@class))
                    WriteNullMembers(image, offset + @class.Layout!.GetPlacement(field).ByteOffset, field.Type.Type, isComplete: true);
                if (!isComplete)
                    break;

                foreach (Subobject @base in @class.Object.VirtualBases)
                    WriteNullMembers(image, offset + @base.Offset, @base.Class, isComplete: false);
                break;
        }
    }

    // Operations

    private C.GimpleValue ConvertMemberPointer(C.GimpleValue value, MemberPointerTypeSymbol from, MemberPointerTypeSymbol to, bool isToDerived)
    {
        long distance = isToDerived ? GetMemberDistance(to.ClassType, (ClassSymbol)from.ClassType) : -GetMemberDistance(from.ClassType, (ClassSymbol)to.ClassType);
        if (distance == 0)
            return value;

        if (from.IsFunctionPointer)
        {
            var source = (C.GimplePlace)value;
            C.GimpleValue scaled = CreateInteger(distance * (MarksAdjustment ? 2 : 1), DifferenceType);
            return CreateMemberFunction(Load(FunctionPart(source)), EmitBinary(C.GimpleTreeCode.PlusExpr, Load(AdjustmentPart(source)), scaled, DifferenceType));
        }

        C.GimpleTemporaryValue result = CreateTemporary(DifferenceType);
        C.GimpleLabel moving = CreateLabel("move"), end = CreateLabel("moved");
        Store(result, value);
        Emit(new C.GimpleCondStatement(C.GimpleTreeCode.NeExpr, value, CreateInteger(-1, DifferenceType), moving, end));
        StartBlock(moving);
        Store(result, EmitBinary(C.GimpleTreeCode.PlusExpr, value, CreateInteger(distance, DifferenceType), DifferenceType));
        StartBlock(end);
        return result;
    }

    /// <summary>Tests whether a pointer to a member is not null</summary>
    private C.GimpleValue TestMemberPointer(C.GimpleValue value, MemberPointerTypeSymbol type)
    {
        if (!type.IsFunctionPointer)
            return EmitBinary(C.GimpleTreeCode.NeExpr, value, CreateInteger(-1, DifferenceType), BoolType);

        var pointer = (C.GimplePlace)value;
        C.GimpleValue hasFunction = EmitBinary(C.GimpleTreeCode.NeExpr, Load(FunctionPart(pointer)), CreateZero(VoidPointerType), BoolType);
        return MarksAdjustment
            ? EmitBinary(C.GimpleTreeCode.BitIorExpr, hasFunction, EmitVirtualTest(Load(AdjustmentPart(pointer))), BoolType)
            : hasFunction;
    }

    private C.GimpleValue EmitVirtualTest(C.GimpleValue bits)
    {
        C.GimpleValue mark = EmitBinary(C.GimpleTreeCode.BitAndExpr, bits, CreateInteger(1, DifferenceType), DifferenceType);
        return EmitBinary(C.GimpleTreeCode.NeExpr, mark, CreateZero(DifferenceType), BoolType);
    }

    // Null pointers to member functions are equal whatever their adjustments are
    private C.GimpleValue CompareMemberFunctions(C.GimpleValue left, C.GimpleValue right)
    {
        (var first, var second) = ((C.GimplePlace)left, (C.GimplePlace)right);
        C.GimpleValue function = Load(FunctionPart(first));
        C.GimpleValue adjustment = Load(AdjustmentPart(first)), otherAdjustment = Load(AdjustmentPart(second));
        C.GimpleValue isSameFunction = EmitBinary(C.GimpleTreeCode.EqExpr, function, Load(FunctionPart(second)), BoolType);
        C.GimpleValue isNull = EmitBinary(C.GimpleTreeCode.EqExpr, function, CreateZero(VoidPointerType), BoolType);
        if (MarksAdjustment)
        {
            C.GimpleValue isVirtual = EmitVirtualTest(EmitBinary(C.GimpleTreeCode.BitIorExpr, adjustment, otherAdjustment, DifferenceType));
            isNull = EmitBinary(C.GimpleTreeCode.GtExpr, isNull, isVirtual, BoolType);
        }

        C.GimpleValue isSameObject = EmitBinary(C.GimpleTreeCode.EqExpr, adjustment, otherAdjustment, BoolType);
        return EmitBinary(C.GimpleTreeCode.BitAndExpr, isSameFunction, EmitBinary(C.GimpleTreeCode.BitIorExpr, isSameObject, isNull, BoolType), BoolType);
    }

    // Access

    private C.GimplePlace LowerMemberPointerAccess(BoundMemberPointerAccess access)
    {
        C.GimplePlace receiver = LowerPlace(access.Receiver);
        return Offset(receiver, LowerValue(access.Pointer), Translate(access.Type));
    }

    private C.GimplePlace? LowerMemberPointerCall(BoundCall call, C.GimplePlace? target)
    {
        var pointerType = (MemberPointerTypeSymbol)call.Callee!.Type.Type;
        var type = (FunctionTypeSymbol)pointerType.MemberType.Type;
        var @class = (ClassSymbol)pointerType.ClassType;
        C.FunctionType signature = GetSignature(type, @class, []);
        C.GimpleValue receiver = AddressOf(LowerPlace(call.Receiver!), BytePointerType);
        var pointer = (C.GimplePlace)LowerValue(call.Callee);
        C.GimpleValue function = Load(FunctionPart(pointer));
        C.GimpleValue adjustment = Load(AdjustmentPart(pointer));
        ImmutableArray<C.GimpleValue> arguments = LowerArguments(type, call.Arguments);

        C.GimpleValue mark = MarksAdjustment ? adjustment : Convert(function, DifferenceType);
        if (MarksAdjustment)
            adjustment = EmitBinary(C.GimpleTreeCode.RshiftExpr, adjustment, CreateInteger(1, DifferenceType), DifferenceType);
        C.GimpleValue @object = EmitBinary(C.GimpleTreeCode.PointerPlusExpr, receiver, adjustment, BytePointerType);

        C.GimpleTemporaryValue code = CreateTemporary(VoidPointerType);
        C.GimpleLabel isVirtual = CreateLabel("virtual_member"), end = CreateLabel("member_function");
        Store(code, function);
        Emit(new C.GimpleCondStatement(C.GimpleTreeCode.NeExpr, EmitVirtualTest(mark), CreateZero(BoolType), isVirtual, end));
        StartBlock(isVirtual);
        C.GimpleValue table = Load(Dereference(@object, BytePointerType));
        C.GimpleValue offset = Convert(function, DifferenceType);
        if (!MarksAdjustment)
            offset = EmitBinary(C.GimpleTreeCode.MinusExpr, offset, CreateInteger(1, DifferenceType), DifferenceType);
        Store(code, Load(Dereference(EmitBinary(C.GimpleTreeCode.PointerPlusExpr, table, offset, BytePointerType), VoidPointerType)));
        StartBlock(end);

        C.GimpleValue callee = Convert(code, PointerTo(new C.QualifiedType(signature)));
        arguments = arguments.Insert(0, Convert(@object, PointerTo(GetClass(@class).Type)));
        return FinishCall(type, target, arguments, final => EmitCall(callee, signature, final, isNothrow: type.IsNoexcept));
    }
}
