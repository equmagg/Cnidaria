using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Cnidaria.Cs;

namespace Cnidaria.C;

internal static class CAbi
{
    public const int RegisterCount = 8;
    public const int MaxRegisterAggregateRegisters = 2;

    public static LirRegisterClass PreferredLirRegisterClass(TargetInfo target, QualifiedType type)
    {
        if (target is null)
            throw new ArgumentNullException(nameof(target));

        if (type.Type is BuiltinType builtin)
        {
            return builtin.BuiltinKind switch
            {
                BuiltinTypeKind.Void => LirRegisterClass.Void,
                BuiltinTypeKind.Int128 or BuiltinTypeKind.UnsignedInt128 => LirRegisterClass.Aggregate,
                BuiltinTypeKind.Float or BuiltinTypeKind.Double or BuiltinTypeKind.LongDouble =>
                    TargetRegisterInfo.PreferredFloatingPointRegisterClass(target, type, isVariadicUnnamedArgument: false),
                _ => LirRegisterClass.General,
            };
        }

        if (type.Type is RVVectorType or VectorType)
            return LirRegisterClass.Vector;

        return type.Type.Kind switch
        {
            TypeKind.Pointer or TypeKind.Function => LirRegisterClass.Address,
            TypeKind.Array or TypeKind.Struct or TypeKind.Union => LirRegisterClass.Aggregate,
            TypeKind.Enum => LirRegisterClass.General,
            TypeKind.Error => LirRegisterClass.Unknown,
            _ => LirRegisterClass.Unknown,
        };
    }

    public static bool UsesHardwareFloatingRegister(TargetInfo target, QualifiedType type, bool isVariadicUnnamedArgument)
    {
        if (target is null)
            throw new ArgumentNullException(nameof(target));

        return HardwareFloatingAbiRegisterClass(target, type, isVariadicUnnamedArgument, isVariadicFunction: false).HasValue;
    }

    private static AbiRegisterClass? HardwareFloatingAbiRegisterClass(
        TargetInfo target,
        QualifiedType type,
        bool isVariadicUnnamedArgument,
        bool isVariadicFunction)
    {
        if (target is null)
            throw new ArgumentNullException(nameof(target));

        if (!IsFloating(type))
            return null;

        if (target.IsRiscV)
        {
            if (isVariadicUnnamedArgument)
                return null;

            var abiFlen = RiscVAbiFloatingRegisterSize(target);
            return abiFlen > 0 && Math.Max(1, target.SizeOf(type)) <= abiFlen
                ? AbiRegisterClass.Floating
                : null;
        }

        if (target.IsArm)
        {
            if (target.Architecture == TargetArchitectureKind.Arm32 && (isVariadicUnnamedArgument || isVariadicFunction))
                return null;
            if (TargetRegisterInfo.IsWindowsArm64(target) && isVariadicFunction)
                return null;

            var abiFlen = TargetRegisterInfo.ArmAbiFloatingRegisterSize(target);
            if (abiFlen == 0 || Math.Max(1, target.SizeOf(type)) > abiFlen)
                return null;
            return target.Architecture == TargetArchitectureKind.Arm64
                ? AbiRegisterClass.Vector
                : AbiRegisterClass.Floating;
        }

        if (target.IsX86)
        {
            var abiFlen = TargetRegisterInfo.X86AbiFloatingRegisterSize(target);
            return abiFlen > 0 && Math.Max(1, target.SizeOf(type)) <= abiFlen
                ? AbiRegisterClass.Vector
                : null;
        }

        return AbiRegisterClass.Floating;
    }

    internal static AbiValue ClassifyValue(
        TargetInfo target,
        QualifiedType type,
        bool isReturn,
        bool isVariadicUnnamedArgument,
        bool isVariadicFunction = false)
    {
        if (target is null)
            throw new ArgumentNullException(nameof(target));

        if (IsVoid(type))
            return AbiValue.Void(type);

        if (target.IsRiscV)
            return ClassifyRiscVValue(target, type, isReturn, isVariadicUnnamedArgument);

        if (target.IsArm)
            return ClassifyArmValue(target, type, isReturn, isVariadicUnnamedArgument, isVariadicFunction);

        if (target.IsX86)
            return ClassifyX86Value(target, type, isReturn, isVariadicUnnamedArgument);

        return ClassifyRegisterBytecodeValue(target, type, isReturn);
    }

    private static AbiValue ClassifyRegisterBytecodeValue(TargetInfo target, QualifiedType type, bool isReturn)
    {
        if (GimpleTypes.IsIntegerLike(type) && target.SizeOf(type) == 16)
            return isReturn ? IndirectForTarget(target, type, 16, 16) : AbiValue.Stack(type, 16, 16);
        if (IsFloat32(type))
            return ScalarForTarget(target, type, AbiRegisterClass.Floating, size: 4, alignment: Math.Max(1, target.AlignOf(type)));
        if (IsFloat64(type))
            return ScalarForTarget(target, type, AbiRegisterClass.Floating, size: Math.Min(8, Math.Max(1, target.SizeOf(type))), alignment: Math.Max(1, target.AlignOf(type)));

        if (IsAggregate(type))
        {
            // The only channel out of a frame is a register, so a returned aggregate takes the buffer
            if (isReturn)
            {
                var size = Math.Max(1, target.SizeOf(type));
                return IndirectForTarget(target, type, size, Math.Max(1, target.AlignOf(type)));
            }

            return ClassifySmallRegisterAggregate(target, type, isReturn, passLargeByReference: false, requireAlignedPair: false);
        }

        if (IsPointerLike(type))
            return ScalarForTarget(target, type, AbiRegisterClass.General, size: target.PointerSize, alignment: target.PointerAlignment);
        if (IsIntegerLike(type))
        {
            var size = Math.Max(1, target.SizeOf(type));
            return ScalarForTarget(target, type, AbiRegisterClass.General, size, Math.Max(1, target.AlignOf(type)));
        }

        return AbiValue.Unsupported(type);
    }

    private static AbiValue ClassifyRiscVValue(TargetInfo target, QualifiedType type, bool isReturn, bool isVariadicUnnamedArgument)
    {
        var size = Math.Max(1, target.SizeOf(type));
        var alignment = Math.Max(1, target.AlignOf(type));

        var fpClass = HardwareFloatingAbiRegisterClass(target, type, isVariadicUnnamedArgument, isVariadicFunction: false);
        if (fpClass.HasValue)
        {
            // A real that finds no floating register left is passed the integer way
            var real = ScalarForTarget(target, type, fpClass.Value, size, alignment);
            return isReturn
                ? real
                : real.WithFallback(ClassifyIntegerConventionScalar(target, type, size, alignment, isReturn, isVariadicUnnamedArgument).Segments);
        }

        if (IsAggregate(type))
        {
            AbiValue integer = ClassifySmallRegisterAggregate(target, type, isReturn, passLargeByReference: true, requireAlignedPair: isVariadicUnnamedArgument);
            return !isVariadicUnnamedArgument && TryClassifyRiscVFloatingAggregate(target, type, size, alignment, isReturn, integer, out var floating)
                ? floating
                : integer;
        }

        if (IsPointerLike(type))
            return ScalarForTarget(target, type, AbiRegisterClass.General, size: target.PointerSize, alignment: target.PointerAlignment);

        if (IsIntegerLike(type) || IsFloating(type))
            return ClassifyIntegerConventionScalar(target, type, size, alignment, isReturn, isVariadicUnnamedArgument);

        return AbiValue.Unsupported(type);
    }

    /// <summary>Puts a struct of one or two reals, or a real and an integer, in floating and integer registers (hardware floating-point convention)</summary>
    private static bool TryClassifyRiscVFloatingAggregate(
        TargetInfo target,
        QualifiedType type,
        int size,
        int alignment,
        bool isReturn,
        AbiValue integer,
        out AbiValue value)
    {
        value = default;
        var flen = RiscVAbiFloatingRegisterSize(target);
        var members = new List<(int Offset, QualifiedType Type)>(2);
        if (flen == 0 || type.Type is not TagType tag || tag.Symbol.TagKind != TagKind.Struct || integer.PassingKind != AbiPassingKind.MultiRegister ||
            !TryFlattenRiscVMembers(target, type, 0, members) || members.Count == 0)
        {
            return false;
        }

        var reals = 0;
        foreach (var (_, memberType) in members)
        {
            var memberSize = Math.Max(1, target.SizeOf(memberType));
            if (IsFloating(memberType) ? memberSize > flen : memberSize > target.RegisterSize)
                return false;
            if (IsFloating(memberType))
                reals++;
        }
        if (reals == 0 || members.Count == 1 && reals != 1)
            return false;

        var segments = ImmutableArray.CreateBuilder<AbiSegment>(members.Count);
        foreach (var (offset, memberType) in members)
        {
            segments.Add(CreateSegment(target, offset, Math.Max(1, target.SizeOf(memberType)),
                IsFloating(memberType) ? AbiRegisterClass.Floating : AbiRegisterClass.General));
        }
        value = new AbiValue(type, AbiPassingKind.MultiRegister, size, alignment, segments.MoveToImmutable(),
            requiresAllRegisters: !isReturn, fallbackSegments: isReturn ? default : integer.Segments);
        return true;
    }

    // A bit-field is an integer of its declared type at the byte of its first bit, and one of zero width is no member
    private static bool TryFlattenRiscVMembers(TargetInfo target, QualifiedType type, int offset, List<(int Offset, QualifiedType Type)> members)
    {
        switch (type.Type)
        {
            case TagType tagType when tagType.Symbol is TagSymbol tag && tag.TagKind == TagKind.Struct && tag.IsComplete:
                foreach (var field in tag.Fields)
                {
                    if (field.BitWidth is int width)
                    {
                        if (width == 0)
                            continue;
                        var placement = target.GetFieldPlacement(field);
                        members.Add((checked(offset + placement.ByteOffset + placement.BitOffset / 8), field.Type));
                        if (members.Count > 2)
                            return false;
                        continue;
                    }
                    if (!TryFlattenRiscVMembers(target, field.Type, checked(offset + FieldOffset(target, field)), members))
                        return false;
                }
                return true;

            case ArrayType array when array.Length is long length:
                var elementSize = Math.Max(1, target.SizeOf(array.ElementType));
                for (var i = 0L; i < length; i++)
                {
                    if (members.Count > 2 || !TryFlattenRiscVMembers(target, array.ElementType, checked(offset + (int)(i * elementSize)), members))
                        return false;
                }
                return true;

            default:
                if (!IsFloating(type) && !IsIntegerLike(type) && !IsPointerLike(type))
                    return false;
                members.Add((offset, type));
                return members.Count <= 2;
        }
    }


    private static AbiValue ClassifyArmValue(
        TargetInfo target,
        QualifiedType type,
        bool isReturn,
        bool isVariadicUnnamedArgument,
        bool isVariadicFunction)
    {
        var size = Math.Max(1, target.SizeOf(type));
        var alignment = Math.Max(1, target.AlignOf(type));

        var fpClass = HardwareFloatingAbiRegisterClass(target, type, isVariadicUnnamedArgument, isVariadicFunction);
        if (fpClass.HasValue)
            return ScalarForTarget(target, type, fpClass.Value, size, alignment);

        if (IsAggregate(type))
        {
            if (TryClassifyArmHomogeneousAggregate(target, type, isReturn, isVariadicFunction, out var homogeneous))
                return homogeneous;

            return target.Architecture == TargetArchitectureKind.Arm64
                ? ClassifyArm64Aggregate(target, type, isReturn)
                : ClassifyArm32Aggregate(target, type, isReturn);
        }

        if (IsPointerLike(type))
            return ScalarForTarget(target, type, AbiRegisterClass.General, target.PointerSize, target.PointerAlignment);

        if (IsIntegerLike(type) || IsFloating(type))
            return target.Architecture == TargetArchitectureKind.Arm32
                ? ClassifyArm32Scalar(target, type, size, alignment, isReturn)
                : ClassifyArm64Scalar(target, type, size, alignment, isReturn);

        return AbiValue.Unsupported(type);
    }

    private static bool TryClassifyArmHomogeneousAggregate(
        TargetInfo target,
        QualifiedType type,
        bool isReturn,
        bool isVariadicFunction,
        out AbiValue value)
    {
        value = default;
        if (target.Architecture == TargetArchitectureKind.Arm32 && TargetRegisterInfo.ArmAbiFloatingRegisterSize(target) == 0)
            return false;
        if (!isReturn && target.Architecture == TargetArchitectureKind.Arm32 && isVariadicFunction)
            return false;
        if (!isReturn && TargetRegisterInfo.IsWindowsArm64(target) && isVariadicFunction)
            return false;
        if (!TryDescribeArmHomogeneousAggregate(target, type, out var baseSize, out var elementCount))
            return false;

        var registerClass = target.Architecture == TargetArchitectureKind.Arm64
            ? AbiRegisterClass.Vector
            : AbiRegisterClass.Floating;
        var segments = ImmutableArray.CreateBuilder<AbiSegment>(elementCount);
        for (var i = 0; i < elementCount; i++)
            segments.Add(CreateSegment(target, checked(i * baseSize), baseSize, registerClass));

        value = AbiValue.MultiRegister(
            type,
            Math.Max(1, target.SizeOf(type)),
            Math.Max(1, target.AlignOf(type)),
            segments.ToImmutable(),
            requiresAllRegisters: true);
        return true;
    }

    private static bool TryDescribeArmHomogeneousAggregate(
        TargetInfo target,
        QualifiedType type,
        out int baseSize,
        out int elementCount)
    {
        baseSize = 0;
        elementCount = 0;

        if (type.Type is BuiltinType builtin &&
            builtin.BuiltinKind is BuiltinTypeKind.Float or BuiltinTypeKind.Double or BuiltinTypeKind.LongDouble)
        {
            var size = Math.Max(1, target.SizeOf(type));
            if (size is not (4 or 8 or 16))
                return false;
            baseSize = size;
            elementCount = 1;
            return true;
        }

        if (type.Type is ArrayType array && array.Length is > 0 and <= 4)
        {
            if (!TryDescribeArmHomogeneousAggregate(target, array.ElementType, out baseSize, out var nestedCount))
                return false;
            elementCount = checked(nestedCount * (int)array.Length.Value);
            return elementCount <= 4 && target.SizeOf(type) == checked(baseSize * elementCount);
        }

        if (type.Type is not TagType tag || !tag.Symbol.IsComplete || tag.Symbol.Fields.Length == 0 || tag.Symbol.TagKind == TagKind.Enum)
            return false;

        var count = 0;
        foreach (var field in tag.Symbol.Fields)
        {
            if (!TryDescribeArmHomogeneousAggregate(target, field.Type, out var fieldBaseSize, out var fieldCount))
                return false;
            if (baseSize != 0 && baseSize != fieldBaseSize)
                return false;
            baseSize = fieldBaseSize;
            count = tag.Symbol.TagKind == TagKind.Union
                ? Math.Max(count, fieldCount)
                : checked(count + fieldCount);
            if (count > 4)
                return false;
        }

        elementCount = count;
        return elementCount is >= 1 and <= 4 && target.SizeOf(type) == checked(baseSize * elementCount);
    }

    private static AbiValue ClassifyArm64Scalar(TargetInfo target, QualifiedType type, int size, int alignment, bool isReturn)
    {
        if (size <= target.RegisterSize)
            return ScalarForTarget(target, type, AbiRegisterClass.General, size, alignment);

        if (size <= checked(target.RegisterSize * 2))
        {
            var requireAlignedPair = !isReturn && alignment >= checked(target.RegisterSize * 2);
            return AbiValue.MultiRegister(
                type,
                size,
                alignment,
                CreateGeneralSegments(target, size, alignment, requireAlignedPair),
                requiresAllRegisters: !isReturn);
        }

        return IndirectForTarget(target, type, size, alignment);
    }

    private static AbiValue ClassifyArm64Aggregate(TargetInfo target, QualifiedType type, bool isReturn)
    {
        var size = Math.Max(1, target.SizeOf(type));
        var alignment = Math.Max(1, target.AlignOf(type));
        if (size <= checked(target.RegisterSize * 2))
        {
            var requireAlignedPair = !isReturn && alignment >= checked(target.RegisterSize * 2);
            return AbiValue.MultiRegister(
                type,
                size,
                alignment,
                CreateGeneralSegments(target, size, alignment, requireAlignedPair),
                requiresAllRegisters: !isReturn);
        }

        return IndirectForTarget(target, type, size, alignment);
    }

    private static AbiValue ClassifyArm32Scalar(TargetInfo target, QualifiedType type, int size, int alignment, bool isReturn)
    {
        if (size <= target.RegisterSize)
            return ScalarForTarget(target, type, AbiRegisterClass.General, size, alignment);

        if (size <= checked(target.RegisterSize * 2))
        {
            var requireAlignedPair = !isReturn && alignment >= checked(target.RegisterSize * 2);
            return AbiValue.MultiRegister(type, size, alignment, CreateGeneralSegments(target, size, alignment, requireAlignedPair));
        }

        return ClassifyArm32Aggregate(target, type, isReturn);
    }

    private static AbiValue ClassifyArm32Aggregate(TargetInfo target, QualifiedType type, bool isReturn)
    {
        var size = Math.Max(1, target.SizeOf(type));
        var alignment = Math.Max(1, target.AlignOf(type));

        if (isReturn)
        {
            if (size <= target.RegisterSize)
                return AbiValue.MultiRegister(type, size, alignment, CreateGeneralSegments(target, size, alignment, requireVariadicAlignedPair: false));
            return IndirectForTarget(target, type, size, alignment);
        }

        alignment = Math.Min(alignment, MaxArgumentAlignment(target));
        return AbiValue.MultiRegister(
            type,
            size,
            alignment,
            CreateGeneralSegments(target, size, alignment, requireVariadicAlignedPair: alignment >= checked(target.RegisterSize * 2)));
    }

    private static AbiValue ClassifyX86Value(TargetInfo target, QualifiedType type, bool isReturn, bool isVariadicUnnamedArgument)
    {
        var size = Math.Max(1, target.SizeOf(type));
        var alignment = Math.Max(1, target.AlignOf(type));

        // The i386 va_list only walks the stack
        if (isVariadicUnnamedArgument && target.Architecture == TargetArchitectureKind.I386)
            return AbiValue.Stack(type, size, Math.Min(alignment, MaxArgumentAlignment(target)));

        var fpClass = HardwareFloatingAbiRegisterClass(target, type, isVariadicUnnamedArgument, isVariadicFunction: false);
        if (fpClass.HasValue)
            return ScalarForTarget(target, type, fpClass.Value, size, alignment);

        if (IsAggregate(type))
            return ClassifyX86Aggregate(target, type, isReturn);

        if (IsPointerLike(type))
            return ScalarForTarget(target, type, AbiRegisterClass.General, target.PointerSize, target.PointerAlignment);

        if (IsIntegerLike(type) || IsFloating(type))
            return ClassifyX86Scalar(target, type, size, alignment, isReturn);

        if (type.Type is VectorType vector && !vector.IsScalable)
            return ClassifyX86Vector(target, type, size, alignment, isReturn);

        return AbiValue.Unsupported(type);
    }

    private static AbiValue ClassifyX86Vector(TargetInfo target, QualifiedType type, int size, int alignment, bool isReturn)
    {
        if (target.Architecture == TargetArchitectureKind.X86_64)
        {
            bool inRegister = TargetRegisterInfo.IsWindowsX64(target)
                ? isReturn && size == 16
                : size == 16 || size == 32 && target.HasFeature(TargetArchitectureFeatures.X86Avx) || size == 64 && target.HasFeature(TargetArchitectureFeatures.X86Avx512);
            if (inRegister)
                return ScalarForTarget(target, type, AbiRegisterClass.Vector, size, alignment);
            if (TargetRegisterInfo.IsWindowsX64(target))
                return IndirectForTarget(target, type, size, alignment);
        }

        return isReturn ? IndirectForTarget(target, type, size, alignment) : AbiValue.Stack(type, size, alignment);
    }

    private static AbiValue ClassifyX86Scalar(TargetInfo target, QualifiedType type, int size, int alignment, bool isReturn)
    {
        if (size == 16 && TargetRegisterInfo.IsWindowsX64(target))
            return isReturn ? ScalarForTarget(target, type, AbiRegisterClass.Vector, size, alignment) : IndirectForTarget(target, type, size, alignment);
        if (target.Architecture == TargetArchitectureKind.I386)
        {
            if (size <= target.RegisterSize)
                return ScalarForTarget(target, type, AbiRegisterClass.General, size, alignment);

            if (size <= 8)
                return AbiValue.MultiRegister(type, size, alignment, CreateGeneralSegments(target, size, alignment, requireVariadicAlignedPair: false));

            return isReturn ? IndirectForTarget(target, type, size, alignment) : AbiValue.Stack(type, size, Math.Min(alignment, MaxArgumentAlignment(target)));
        }

        if (size <= target.RegisterSize)
            return ScalarForTarget(target, type, AbiRegisterClass.General, size, alignment);

        if (size <= checked(target.RegisterSize * MaxRegisterAggregateRegisters))
            return new AbiValue(type, AbiPassingKind.MultiRegister, size, alignment,
                CreateGeneralSegments(target, size, alignment, requireVariadicAlignedPair: false),
                requiresAllRegisters: !isReturn, keepsRegistersWhenStacked: true);

        return isReturn ? IndirectForTarget(target, type, size, alignment) : AbiValue.Stack(type, size, alignment);
    }

    private static AbiValue ClassifyX86Aggregate(TargetInfo target, QualifiedType type, bool isReturn)
    {
        var size = Math.Max(1, target.SizeOf(type));
        var alignment = Math.Max(1, target.AlignOf(type));

        if (target.Architecture == TargetArchitectureKind.I386)
            return isReturn ? IndirectForTarget(target, type, size, alignment) : AbiValue.Stack(type, size, Math.Min(alignment, MaxArgumentAlignment(target)));

        if (TargetRegisterInfo.IsWindowsX64(target))
        {
            if (size is 1 or 2 or 4 or 8)
                return ScalarForTarget(target, type, AbiRegisterClass.General, size, alignment);

            return IndirectForTarget(target, type, size, alignment);
        }

        if (size <= checked(target.RegisterSize * MaxRegisterAggregateRegisters))
        {
            return new AbiValue(type, AbiPassingKind.MultiRegister, size, alignment, CreateSystemVSegments(target, type, size),
                requiresAllRegisters: !isReturn, keepsRegistersWhenStacked: true);
        }

        return isReturn ? IndirectForTarget(target, type, size, alignment) : AbiValue.Stack(type, size, alignment);
    }

    // System V classifies every eightbyte on its own, and one holding nothing but float or double is SSE
    private static ImmutableArray<AbiSegment> CreateSystemVSegments(TargetInfo target, QualifiedType type, int size)
    {
        var registerSize = Math.Max(1, target.RegisterSize);
        var segments = ImmutableArray.CreateBuilder<AbiSegment>();
        for (var offset = 0; offset < size; offset += registerSize)
        {
            var segmentSize = Math.Min(registerSize, size - offset);
            var registerClass = IsFloatingEightbyte(target, type, 0, offset, checked(offset + segmentSize))
                ? AbiRegisterClass.Vector
                : AbiRegisterClass.General;
            segments.Add(CreateSegment(target, offset, segmentSize, registerClass));
        }

        return segments.ToImmutable();
    }

    private static bool IsFloatingEightbyte(TargetInfo target, QualifiedType type, int typeOffset, int start, int end)
    {
        if (typeOffset >= end || checked(typeOffset + Math.Max(1, target.SizeOf(type))) <= start)
            return true;

        if (type.Type is ArrayType array)
        {
            var elementSize = Math.Max(1, target.SizeOf(array.ElementType));
            var length = array.Length ?? 0;
            for (long i = 0; i < length; i++)
            {
                if (!IsFloatingEightbyte(target, array.ElementType, checked(typeOffset + (int)(i * elementSize)), start, end))
                    return false;
            }

            return true;
        }

        if (type.Type is TagType tag && tag.Symbol.TagKind != TagKind.Enum && tag.Symbol.IsComplete)
        {
            foreach (var field in tag.Symbol.Fields)
            {
                if (!IsFloatingEightbyte(target, field.Type, checked(typeOffset + FieldOffset(target, field)), start, end))
                    return false;
            }

            return true;
        }

        return IsFloat32(type) || IsFloat64(type);
    }

    private static int FieldOffset(TargetInfo target, FieldSymbol field)
        => target.GetFieldPlacement(field).ByteOffset;

    private static AbiValue ClassifySmallRegisterAggregate(TargetInfo target, QualifiedType type, bool isReturn, bool passLargeByReference, bool requireAlignedPair)
    {
        var size = Math.Max(1, target.SizeOf(type));
        var alignment = Math.Max(1, target.AlignOf(type));
        if (size <= MaxRegisterAggregateSize(target))
        {
            requireAlignedPair &= alignment >= checked(target.RegisterSize * 2);
            return AbiValue.MultiRegister(type, size, alignment, CreateGeneralSegments(target, size, alignment, requireAlignedPair));
        }

        if (passLargeByReference)
            return IndirectForTarget(target, type, size, alignment);

        return new AbiValue(type, isReturn ? AbiPassingKind.Indirect : AbiPassingKind.Stack, size, alignment, ImmutableArray<AbiSegment>.Empty, indirectSize: target.PointerSize);
    }

    private static AbiValue ClassifyIntegerConventionScalar(
        TargetInfo target,
        QualifiedType type,
        int size,
        int alignment,
        bool isReturn,
        bool isVariadicUnnamedArgument)
    {
        var registerSize = Math.Max(1, target.RegisterSize);
        if (size <= registerSize)
            return ScalarForTarget(target, type, AbiRegisterClass.General, size, alignment);

        if (size <= checked(registerSize * MaxRegisterAggregateRegisters))
        {
            var requirePair = isVariadicUnnamedArgument && size == checked(registerSize * 2) && alignment >= checked(registerSize * 2);
            return AbiValue.MultiRegister(type, size, alignment, CreateGeneralSegments(target, size, alignment, requirePair));
        }

        return IndirectForTarget(target, type, size, alignment);
    }

    private static AbiValue ScalarForTarget(TargetInfo target, QualifiedType type, AbiRegisterClass registerClass, int size, int alignment)
        => new AbiValue(type, AbiPassingKind.Scalar, size, alignment, ImmutableArray.Create(CreateSegment(target, 0, size, registerClass)));

    private static AbiValue IndirectForTarget(TargetInfo target, QualifiedType type, int size, int alignment)
        => new AbiValue(type, AbiPassingKind.Indirect, size, alignment, ImmutableArray.Create(CreateSegment(target, 0, target.PointerSize, AbiRegisterClass.General)), indirectSize: target.PointerSize);

    /// <summary>The strictest alignment an argument other than a vector keeps in the argument area</summary>
    internal static int MaxArgumentAlignment(TargetInfo target)
        => target.Architecture switch
        {
            TargetArchitectureKind.I386 => 4,
            TargetArchitectureKind.Arm32 => 8,
            _ => 16,
        };

    /// <summary>Whether a variadic argument of this size travels as the address of a caller copy</summary>
    internal static bool PassesVariadicByReference(TargetInfo target, int size)
        => (target.IsRiscV || target.Architecture == TargetArchitectureKind.Arm64) && size > target.RegisterSize * MaxRegisterAggregateRegisters;

    /// <summary>Whether va_arg has to gather an aggregate of this type from the register save area</summary>
    internal static bool GathersVariadicAggregate(TargetInfo target, QualifiedType type, out AbiValue value)
    {
        value = default;
        if (target.Architecture is not (TargetArchitectureKind.Arm64 or TargetArchitectureKind.X86_64) ||
            target.OperatingSystem == OperatingSystemKind.Windows || !IsAggregate(type))
        {
            return false;
        }
        value = ClassifyValue(target, type, isReturn: false, isVariadicUnnamedArgument: true, isVariadicFunction: true);
        return value.PassingKind == AbiPassingKind.MultiRegister && value.Segments.Any(static segment => segment.RegisterClass == AbiRegisterClass.Vector);
    }

    private static ImmutableArray<AbiSegment> CreateGeneralSegments(TargetInfo target, int size, int alignment, bool requireVariadicAlignedPair)
    {
        var registerSize = Math.Max(1, target.RegisterSize);
        var segments = ImmutableArray.CreateBuilder<AbiSegment>();
        for (var offset = 0; offset < size; offset += registerSize)
        {
            var segmentSize = Math.Min(registerSize, size - offset);
            var isFirstSegment = offset == 0;
            var registerSlotAlignment = requireVariadicAlignedPair && isFirstSegment ? 2 : 1;
            var minimumRegisterSlots = requireVariadicAlignedPair && isFirstSegment ? 2 : 1;
            var forceStackAfterStack = requireVariadicAlignedPair && isFirstSegment;
            var stackSlotAlignment = isFirstSegment ? Math.Max(1, AlignUp(alignment, registerSize) / registerSize) : 1;
            segments.Add(CreateSegment(target, offset, segmentSize, AbiRegisterClass.General, registerSlotAlignment, minimumRegisterSlots, forceStackAfterStack, stackSlotAlignment));
        }

        return segments.ToImmutable();
    }

    private static AbiSegment CreateSegment(
        TargetInfo target,
        int offset,
        int size,
        AbiRegisterClass registerClass,
        int registerSlotAlignment = 1,
        int minimumRegisterSlots = 1,
        bool forceStackAfterStack = false,
        int stackSlotAlignment = 1)
    {
        var usesArm32VfpSlots = target.Architecture == TargetArchitectureKind.Arm32 && registerClass == AbiRegisterClass.Floating;
        var registerSlotsConsumed = usesArm32VfpSlots && size > 4 ? 2 : 1;
        if (usesArm32VfpSlots)
        {
            registerSlotAlignment = Math.Max(registerSlotAlignment, registerSlotsConsumed);
            minimumRegisterSlots = Math.Max(minimumRegisterSlots, registerSlotsConsumed);
            stackSlotAlignment = Math.Max(stackSlotAlignment, registerSlotsConsumed);
        }

        var argumentRegisters = registerClass switch
        {
            AbiRegisterClass.Floating => TargetRegisterInfo.FloatingArgumentRegisters(target),
            AbiRegisterClass.Vector => TargetRegisterInfo.VectorArgumentRegisters(target),
            _ => TargetRegisterInfo.IntegerArgumentRegisters(target),
        };
        var returnRegisters = registerClass switch
        {
            AbiRegisterClass.Floating => TargetRegisterInfo.FloatingReturnRegisters(target, size),
            AbiRegisterClass.Vector => TargetRegisterInfo.VectorReturnRegisters(target),
            _ => TargetRegisterInfo.IntegerReturnRegisters(target),
        };

        return new AbiSegment(
            offset,
            size,
            registerClass,
            registerSlotAlignment,
            minimumRegisterSlots,
            forceStackAfterStack,
            stackSlotAlignment,
            argumentRegisters,
            returnRegisters,
            TargetRegisterInfo.UsesUnifiedArgumentCursor(target),
            registerSlotsConsumed,
            usesArm32VfpSlots);
    }

    public static AbiLocation AssignArgumentLocation(AbiValue value, ref AbiCursor cursor, int stackSlotSize)
    {
        var locations = AssignArgumentLocations(value, ref cursor, stackSlotSize);
        if (locations.Length == 0)
            return AbiLocation.None;
        if (locations.Length == 1)
            return locations[0];

        foreach (var location in locations)
        {
            if (location.Kind == AbiLocationKind.Stack)
                return location;
        }

        return AbiLocation.RegisterGroup;
    }

    public static ImmutableArray<AbiLocation> AssignArgumentLocations(AbiValue value, ref AbiCursor cursor, int stackSlotSize)
        => PlaceArgument(value, ref cursor, stackSlotSize).Locations;

    /// <summary>Places an argument, giving the value as it travels: as classified, in its fallback convention, or whole on the stack</summary>
    public static AbiPlacement PlaceArgument(AbiValue value, ref AbiCursor cursor, int stackSlotSize)
    {
        switch (value.PassingKind)
        {
            case AbiPassingKind.Void:
                return new AbiPlacement(value, ImmutableArray<AbiLocation>.Empty);

            case AbiPassingKind.Unsupported:
                throw new NotSupportedException("Unsupported ABI value: " + value.Type.ToDisplayString() + ".");

            case AbiPassingKind.Indirect:
                var pointer = value.Segments.Length != 0 ? value.Segments[0] : new AbiSegment(0, value.IndirectSize, AbiRegisterClass.General);
                return new AbiPlacement(value, ImmutableArray.Create(AssignSegmentArgumentLocation(pointer, ref cursor, stackSlotSize)));

            case AbiPassingKind.Scalar when value.Segments.Length == 0:
                return new AbiPlacement(value, ImmutableArray.Create(AssignSegmentArgumentLocation(new AbiSegment(0, value.Size, AbiRegisterClass.General), ref cursor, stackSlotSize)));

            case AbiPassingKind.Scalar or AbiPassingKind.MultiRegister when value.Segments.Length != 0:
                if (!value.RequiresAllRegisters && value.FallbackSegments.IsEmpty)
                {
                    var builder = ImmutableArray.CreateBuilder<AbiLocation>(value.Segments.Length);
                    foreach (var segment in value.Segments)
                        builder.Add(AssignSegmentArgumentLocation(segment, ref cursor, stackSlotSize));
                    return new AbiPlacement(value, builder.MoveToImmutable());
                }
                if (TryAssignAllRegisters(value, ref cursor, out var locations))
                    return new AbiPlacement(value, locations);
                if (!value.FallbackSegments.IsEmpty)
                {
                    var fallbackKind = value.FallbackSegments.Length == 1 && !IsAggregate(value.Type) ? AbiPassingKind.Scalar : AbiPassingKind.MultiRegister;
                    return PlaceArgument(new AbiValue(value.Type, fallbackKind, value.Size, value.Alignment, value.FallbackSegments), ref cursor, stackSlotSize);
                }
                if (!value.KeepsRegistersWhenStacked)
                {
                    foreach (var segment in value.Segments)
                        ExhaustRegisters(ref cursor, segment);
                }
                var stacked = AbiValue.Stack(value.Type, value.Size, value.Alignment);
                return new AbiPlacement(stacked, AssignWholeValueToStack(value, ref cursor, stackSlotSize));

            default:
                return new AbiPlacement(value, AssignWholeValueToStack(value, ref cursor, stackSlotSize));
        }
    }

    public static AbiLocation AssignParameterSegmentLocation(AbiValue value, int index, ref AbiCursor cursor, int stackSlotSize)
        => PlaceArgument(value, ref cursor, stackSlotSize).Locations[index];

    private static void ExhaustRegisters(ref AbiCursor cursor, AbiSegment segment)
    {
        switch (segment.RegisterClass)
        {
            case AbiRegisterClass.Floating:
                cursor.Float = Math.Max(cursor.Float, segment.ArgumentRegisters.Length);
                break;
            case AbiRegisterClass.Vector:
                cursor.Vector = Math.Max(cursor.Vector, segment.ArgumentRegisters.Length);
                break;
            default:
                cursor.Integer = Math.Max(cursor.Integer, segment.ArgumentRegisters.Length);
                break;
        }
    }

    // Every segment takes the next register of its own class, and the cursor moves only when all of them fit
    private static bool TryAssignAllRegisters(AbiValue value, ref AbiCursor cursor, out ImmutableArray<AbiLocation> locations)
    {
        locations = default;
        var first = value.Segments[0];
        var registers = first.ArgumentRegisters;
        if (first.UsesArm32VfpSlots)
        {
            var requiredSlots = 0;
            foreach (var segment in value.Segments)
                requiredSlots = checked(requiredSlots + segment.RegisterSlotsConsumed);

            if (TryAllocateArm32VfpSlots(
                ref cursor,
                requiredSlots,
                first.RegisterSlotAlignment,
                registers.Length,
                out var vfpRegisterCursor))
            {
                var builder = ImmutableArray.CreateBuilder<AbiLocation>(value.Segments.Length);
                var registerOffset = 0;
                foreach (var segment in value.Segments)
                {
                    var slot = vfpRegisterCursor + registerOffset;
                    builder.Add(AbiLocation.FromRegister(
                        registers[slot],
                        segment.Size,
                        segment.RegisterClass,
                        segment.Offset,
                        Arm32VfpRegisterByteOffset(slot, segment.Size)));
                    registerOffset = checked(registerOffset + segment.RegisterSlotsConsumed);
                }
                locations = builder.ToImmutable();
                return true;
            }

            cursor.Arm32VfpUnavailable = true;
            return false;
        }

        var integer = cursor.Integer;
        var floating = cursor.Float;
        var vector = cursor.Vector;
        var placed = ImmutableArray.CreateBuilder<AbiLocation>(value.Segments.Length);
        foreach (var segment in value.Segments)
        {
            ref var classCursor = ref segment.RegisterClass == AbiRegisterClass.Floating ? ref floating
                : ref segment.RegisterClass == AbiRegisterClass.Vector ? ref vector
                : ref integer;
            var at = AlignRegisterCursor(classCursor, segment.RegisterSlotAlignment);
            var slots = Math.Max(1, segment.RegisterSlotsConsumed);
            if (segment.RegisterClass == AbiRegisterClass.General && cursor.ForceStack || at + slots > segment.ArgumentRegisters.Length)
                return false;
            placed.Add(AbiLocation.FromRegister(segment.ArgumentRegisters[at], segment.Size, segment.RegisterClass, segment.Offset));
            classCursor = at + slots;
        }

        cursor.Integer = integer;
        cursor.Float = floating;
        cursor.Vector = vector;
        locations = placed.MoveToImmutable();
        return true;
    }

    private static ImmutableArray<AbiLocation> AssignWholeValueToStack(AbiValue value, ref AbiCursor cursor, int stackSlotSize)
    {
        stackSlotSize = Math.Max(1, stackSlotSize);
        cursor.Stack = AlignRegisterCursor(cursor.Stack, Math.Max(1, AlignUp(value.Alignment, stackSlotSize) / stackSlotSize));
        var slot = cursor.Stack;
        cursor.Stack = checked(cursor.Stack + SlotsFor(value.Size, stackSlotSize));
        return ImmutableArray.Create(AbiLocation.FromStack(slot, 0, value.Size, value.Alignment));
    }

    private static int Arm32VfpRegisterByteOffset(int slot, int size)
        => size <= 4 && (slot & 1) != 0 ? 4 : 0;

    private static bool TryAllocateArm32VfpSlots(
        ref AbiCursor cursor,
        int slotCount,
        int alignment,
        int registerCount,
        out int firstSlot)
    {
        firstSlot = -1;
        if (cursor.Arm32VfpUnavailable || slotCount <= 0 || slotCount > registerCount)
            return false;

        var mask = slotCount == 32 ? uint.MaxValue : checked((1u << slotCount) - 1u);
        for (var start = 0; start + slotCount <= registerCount; start++)
        {
            if (AlignRegisterCursor(start, alignment) != start)
                continue;
            var shiftedMask = mask << start;
            if ((cursor.Arm32VfpMask & shiftedMask) != 0)
                continue;
            cursor.Arm32VfpMask |= shiftedMask;
            cursor.Float = Math.Max(cursor.Float, start + slotCount);
            firstSlot = start;
            return true;
        }

        return false;
    }

    public static AbiLocation AssignSegmentArgumentLocation(AbiSegment segment, ref AbiCursor cursor, int stackSlotSize)
        => AssignScalarArgumentLocation(
            segment.RegisterClass,
            segment.Size,
            ref cursor,
            stackSlotSize,
            segment.Offset,
            segment.RegisterSlotAlignment,
            segment.MinimumRegisterSlots,
            segment.ForceStackAfterStack,
            segment.StackSlotAlignment,
            segment.ArgumentRegisters,
            segment.UsesUnifiedArgumentCursor,
            segment.RegisterSlotsConsumed,
            segment.UsesArm32VfpSlots);

    public static AbiLocation AssignScalarArgumentLocation(
        AbiRegisterClass registerClass,
        int size,
        ref AbiCursor cursor,
        int stackSlotSize,
        int stackOffset = 0,
        int registerSlotAlignment = 1,
        int minimumRegisterSlots = 1,
        bool forceStackAfterStack = false,
        int stackSlotAlignment = 1,
        ImmutableArray<MachineRegister> argumentRegisters = default,
        bool usesUnifiedArgumentCursor = false,
        int registerSlotsConsumed = 1,
        bool usesArm32VfpSlots = false)
    {
        if (stackSlotSize <= 0)
            stackSlotSize = 1;

        if (argumentRegisters.IsDefault)
        {
            argumentRegisters = registerClass switch
            {
                AbiRegisterClass.Floating => ImmutableArray.Create(MachineRegister.F10, MachineRegister.F11, MachineRegister.F12, MachineRegister.F13, MachineRegister.F14, MachineRegister.F15, MachineRegister.F16, MachineRegister.F17),
                AbiRegisterClass.Vector => ImmutableArray.Create(MachineRegister.V0, MachineRegister.V1, MachineRegister.V2, MachineRegister.V3, MachineRegister.V4, MachineRegister.V5, MachineRegister.V6, MachineRegister.V7),
                _ => ImmutableArray.Create(MachineRegister.X10, MachineRegister.X11, MachineRegister.X12, MachineRegister.X13, MachineRegister.X14, MachineRegister.X15, MachineRegister.X16, MachineRegister.X17),
            };
        }

        if (usesArm32VfpSlots)
        {
            if (TryAllocateArm32VfpSlots(
                ref cursor,
                Math.Max(1, registerSlotsConsumed),
                registerSlotAlignment,
                argumentRegisters.Length,
                out var vfpSlot))
            {
                return AbiLocation.FromRegister(
                    argumentRegisters[vfpSlot],
                    size,
                    registerClass,
                    stackOffset,
                    Arm32VfpRegisterByteOffset(vfpSlot, size));
            }

            cursor.Arm32VfpUnavailable = true;
        }
        else if (!(registerClass == AbiRegisterClass.General && cursor.ForceStack) && argumentRegisters.Length != 0)
        {
            if (usesUnifiedArgumentCursor)
            {
                var slot = cursor.Unified++;
                if (slot < argumentRegisters.Length)
                    return AbiLocation.FromRegister(argumentRegisters[slot], size, registerClass, stackOffset);
            }
            else if (registerClass == AbiRegisterClass.Floating)
            {
                var alignedFloatCursor = AlignRegisterCursor(cursor.Float, registerSlotAlignment);
                if (alignedFloatCursor + Math.Max(1, registerSlotsConsumed) <= argumentRegisters.Length)
                {
                    cursor.Float = alignedFloatCursor + Math.Max(1, registerSlotsConsumed);
                    return AbiLocation.FromRegister(argumentRegisters[alignedFloatCursor], size, registerClass, stackOffset);
                }
            }
            else if (registerClass == AbiRegisterClass.Vector)
            {
                var alignedVectorCursor = AlignRegisterCursor(cursor.Vector, registerSlotAlignment);
                if (alignedVectorCursor + Math.Max(1, registerSlotsConsumed) <= argumentRegisters.Length)
                {
                    cursor.Vector = alignedVectorCursor + Math.Max(1, registerSlotsConsumed);
                    return AbiLocation.FromRegister(argumentRegisters[alignedVectorCursor], size, registerClass, stackOffset);
                }
            }
            else
            {
                var alignedIntegerCursor = AlignRegisterCursor(cursor.Integer, registerSlotAlignment);
                if (alignedIntegerCursor + Math.Max(Math.Max(1, minimumRegisterSlots), registerSlotsConsumed) <= argumentRegisters.Length)
                {
                    cursor.Integer = alignedIntegerCursor + Math.Max(1, registerSlotsConsumed);
                    return AbiLocation.FromRegister(argumentRegisters[alignedIntegerCursor], size, registerClass, stackOffset);
                }
            }
        }

        if (usesUnifiedArgumentCursor)
            cursor.Stack = Math.Max(cursor.Stack, argumentRegisters.Length);

        cursor.Stack = AlignRegisterCursor(cursor.Stack, stackSlotAlignment);
        var stackSlot = cursor.Stack;
        var offset = PositiveModulo(stackOffset, stackSlotSize);
        cursor.Stack = checked(cursor.Stack + Math.Max(1, SlotsFor(offset + Math.Max(1, size), stackSlotSize)));
        if (forceStackAfterStack)
            cursor.ForceStack = true;
        return AbiLocation.FromStack(stackSlot, offset, size, Math.Min(Math.Max(1, size), stackSlotSize));
    }

    public static int ReturnRegisterByteOffset(AbiSegment segment, int ordinal)
        => segment.UsesArm32VfpSlots && segment.Size <= 4 && (ordinal & 1) != 0 ? 4 : 0;

    /// <summary>Gets the register a landing pad gets the selector of the clause that matched in, behind the one with the exception</summary>
    public static MachineRegister LandingPadSelectorRegister(TargetInfo target)
        => target switch
        {
            _ when target.IsX86 => target.PointerSize == 4 || target.OperatingSystem == OperatingSystemKind.Windows ? MachineRegister.X2 : MachineRegister.X3,
            _ when target.IsArm => MachineRegister.X1,
            _ => MachineRegister.X11,
        };

    public static MachineRegister ReturnRegister(AbiSegment segment, int ordinal)
    {
        if (ordinal >= 0 && ordinal < segment.ReturnRegisters.Length)
            return segment.ReturnRegisters[ordinal];

        if (segment.RegisterClass == AbiRegisterClass.Floating)
            return (MachineRegister)((int)MachineRegister.F10 + ordinal);
        if (segment.RegisterClass == AbiRegisterClass.Vector)
            return (MachineRegister)((int)MachineRegister.V0 + ordinal);
        return (MachineRegister)((int)MachineRegister.X10 + ordinal);
    }

    // Each register class draws its return registers in order, whatever the segments of other classes take
    public static MachineRegister SegmentReturnRegister(AbiValue value, int index)
        => ReturnRegister(value.Segments[index], SegmentReturnOrdinal(value, index));

    public static int SegmentReturnRegisterByteOffset(AbiValue value, int index)
        => ReturnRegisterByteOffset(value.Segments[index], SegmentReturnOrdinal(value, index));

    private static int SegmentReturnOrdinal(AbiValue value, int index)
    {
        var ordinal = 0;
        for (var i = 0; i < index; i++)
        {
            if (value.Segments[i].RegisterClass == value.Segments[index].RegisterClass)
                ordinal++;
        }
        return ordinal;
    }

    public static bool RequiresHiddenReturnBuffer(TargetInfo target, QualifiedType returnType)
        => ClassifyValue(target, returnType, isReturn: true, isVariadicUnnamedArgument: false).PassingKind == AbiPassingKind.Indirect;

    public static AbiLocation AssignHiddenReturnBufferLocation(TargetInfo target, ref AbiCursor cursor, int stackSlotSize)
    {
        if (target is null)
            throw new ArgumentNullException(nameof(target));

        if (target.Architecture == TargetArchitectureKind.Arm64)
            return AbiLocation.FromRegister(MachineRegister.X8, target.PointerSize, AbiRegisterClass.General);

        return AssignSegmentArgumentLocation(CreateSegment(target, 0, target.PointerSize, AbiRegisterClass.General), ref cursor, stackSlotSize);
    }

    public static int MaxRegisterAggregateSize(TargetInfo target)
    {
        if (target is null)
            throw new ArgumentNullException(nameof(target));
        return checked(Math.Max(1, target.RegisterSize) * MaxRegisterAggregateRegisters);
    }

    public static int ComputeOutgoingArgumentAreaSize(LirInstruction instruction, int startOperand, TargetInfo target, int stackSlotSize, bool includeVariadicHomeArea)
    {
        if (instruction is null)
            throw new ArgumentNullException(nameof(instruction));
        if (target is null)
            throw new ArgumentNullException(nameof(target));

        int maxByte = ArgumentAreaEnd(instruction, startOperand, target, stackSlotSize, includeVariadicHomeArea);
        foreach ((int _, int offset, int size) in IndirectVectorCopies(instruction, startOperand, target, stackSlotSize))
            maxByte = Math.Max(maxByte, offset + size);

        return AlignUp(maxByte, stackSlotSize);
    }

    /// <summary>Caller copies of vectors passed by reference above the stack arguments, operand 0 being the returned vector</summary>
    public static IEnumerable<(int Operand, int Offset, int Size)> IndirectVectorCopies(LirInstruction instruction, int startOperand, TargetInfo target, int stackSlotSize)
    {
        if (!target.IsX86)
            yield break;
        int offset = -1;
        for (int i = startOperand - 1; i < instruction.Operands.Length; i++)
        {
            bool isReturn = i < startOperand;
            QualifiedType type = isReturn ? instruction.Result?.Type ?? default : instruction.Operands[i].Type;
            if (type.Type is not VectorType vector || vector.IsScalable ||
                ClassifyValue(target, type, isReturn, isVariadicUnnamedArgument: false).PassingKind != AbiPassingKind.Indirect)
                continue;
            if (offset < 0)
                offset = AlignUp(ArgumentAreaEnd(instruction, startOperand, target, stackSlotSize, includeVariadicHomeArea: true), 16);
            int size = target.SizeOf(type);
            yield return (isReturn ? 0 : i, offset, size);
            offset += size;
        }
    }

    private static int ArgumentAreaEnd(LirInstruction instruction, int startOperand, TargetInfo target, int stackSlotSize, bool includeVariadicHomeArea)
    {
        var cursor = new AbiCursor();
        var maxByte = TargetRegisterInfo.MinimumOutgoingArgumentAreaSize(target, stackSlotSize);
        if (instruction.Result is not null && RequiresHiddenReturnBuffer(target, instruction.Result.Type))
        {
            var hidden = AssignHiddenReturnBufferLocation(target, ref cursor, stackSlotSize);
            if (hidden.Kind == AbiLocationKind.Stack)
                maxByte = Math.Max(maxByte, hidden.EndByte(stackSlotSize));
        }

        var signature = instruction.CallSignature;
        for (var i = startOperand; i < instruction.Operands.Length; i++)
        {
            var isVariadicUnnamed = IsVariadicUnnamedArgument(signature, i - startOperand);
            var value = ClassifyValue(
                target,
                instruction.Operands[i].Type,
                isReturn: false,
                isVariadicUnnamed,
                isVariadicFunction: signature?.IsVariadic == true);
            foreach (var location in AssignArgumentLocations(value, ref cursor, stackSlotSize))
            {
                if (location.Kind == AbiLocationKind.Stack)
                    maxByte = Math.Max(maxByte, location.EndByte(stackSlotSize));
            }
        }

        if (includeVariadicHomeArea && target.IsRegisterBytecode && signature is not null && signature.IsVariadic)
        {
            var fixedCount = signature.Parameters.Length;
            var homeSlotSize = VariadicHomeSlotSize(target, stackSlotSize);
            maxByte = AlignUp(Math.Max(maxByte, cursor.Stack * stackSlotSize), homeSlotSize);
            for (int i = 1 + fixedCount; i < instruction.Operands.Length; i++)
            {
                QualifiedType type = instruction.Operands[i].Type;
                maxByte = checked(AlignUp(maxByte, target.AlignOf(type)) + AlignUp(target.SizeOf(type), homeSlotSize));
            }
        }

        return maxByte;
    }

    public static int VariadicHomeSlotSize(TargetInfo target, int stackSlotSize)
    {
        if (target is null)
            throw new ArgumentNullException(nameof(target));
        return target.IsRiscV || target.Architecture == TargetArchitectureKind.Arm64
            ? Math.Max(8, Math.Max(1, stackSlotSize))
            : Math.Max(1, stackSlotSize);
    }

    public static int RiscVAbiFloatingRegisterSize(TargetInfo target)
    {
        if (target is null)
            throw new ArgumentNullException(nameof(target));

        if (!target.IsRiscV)
            return 0;

        var features = target.ArchitectureFeatures;
        if ((features & TargetArchitectureFeatures.RiscVD) != 0)
            return 8;
        if ((features & TargetArchitectureFeatures.RiscVF) != 0)
            return 4;
        return 0;
    }

    public static int SlotsFor(int size, int stackSlotSize)
        => size <= 0 ? 0 : Math.Max(1, AlignUp(size, stackSlotSize) / stackSlotSize);

    public static int AlignUp(int value, int alignment)
    {
        if (alignment <= 1)
            return value;
        var remainder = value % alignment;
        return remainder == 0 ? value : checked(value + alignment - remainder);
    }

    public static bool IsAggregate(QualifiedType type)
        => type.Type.Kind is TypeKind.Struct or TypeKind.Union or TypeKind.Array;

    private static bool IsVariadicUnnamedArgument(FunctionType? signature, int zeroBasedArgumentIndex)
        => signature is not null && signature.IsVariadic && zeroBasedArgumentIndex >= signature.Parameters.Length;

    private static int AlignRegisterCursor(int value, int alignment)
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

    private static bool IsVoid(QualifiedType type)
        => type.Type is BuiltinType builtin && builtin.BuiltinKind == BuiltinTypeKind.Void;

    private static bool IsPointerLike(QualifiedType type)
        => type.Type.Kind is TypeKind.Pointer or TypeKind.Array or TypeKind.Function;

    private static bool IsIntegerLike(QualifiedType type)
        => (type.Type.Kind is TypeKind.Builtin or TypeKind.Enum) && !IsFloating(type) && !IsVoid(type);

    internal static bool IsFloating(QualifiedType type)
        => IsFloat32(type) || IsFloat64(type);

    private static bool IsFloat32(QualifiedType type)
        => type.Type is BuiltinType builtin && builtin.BuiltinKind == BuiltinTypeKind.Float;

    private static bool IsFloat64(QualifiedType type)
        => type.Type is BuiltinType builtin && builtin.BuiltinKind is BuiltinTypeKind.Double or BuiltinTypeKind.LongDouble;
}

internal readonly struct AbiPlacement
{
    public AbiValue Value { get; }
    public ImmutableArray<AbiLocation> Locations { get; }

    public AbiPlacement(AbiValue value, ImmutableArray<AbiLocation> locations)
    {
        Value = value;
        Locations = locations;
    }

    public bool KeepsClassification(AbiValue classified)
        => Value.PassingKind == classified.PassingKind && Value.Segments == classified.Segments;
}

internal enum AbiPassingKind
{
    Void,
    Scalar,
    MultiRegister,
    Stack,
    Indirect,
    Unsupported,
}

internal enum AbiRegisterClass
{
    General,
    Floating,
    Vector,
}

internal enum AbiLocationKind
{
    None,
    Register,
    RegisterGroup,
    Stack,
}

internal struct AbiCursor
{
    public int Integer;
    public int Float;
    public int Vector;
    public int Stack;
    public int Unified;
    public uint Arm32VfpMask;
    public bool Arm32VfpUnavailable;
    public bool ForceStack;
}

internal readonly struct AbiSegment
{
    public int Offset { get; }
    public int Size { get; }
    public AbiRegisterClass RegisterClass { get; }
    public int RegisterSlotAlignment { get; }
    public int MinimumRegisterSlots { get; }
    public bool ForceStackAfterStack { get; }
    public int StackSlotAlignment { get; }
    public ImmutableArray<MachineRegister> ArgumentRegisters { get; }
    public ImmutableArray<MachineRegister> ReturnRegisters { get; }
    public bool UsesUnifiedArgumentCursor { get; }
    public int RegisterSlotsConsumed { get; }
    public bool UsesArm32VfpSlots { get; }

    public AbiSegment(
        int offset,
        int size,
        AbiRegisterClass registerClass,
        int registerSlotAlignment = 1,
        int minimumRegisterSlots = 1,
        bool forceStackAfterStack = false,
        int stackSlotAlignment = 1,
        ImmutableArray<MachineRegister> argumentRegisters = default,
        ImmutableArray<MachineRegister> returnRegisters = default,
        bool usesUnifiedArgumentCursor = false,
        int registerSlotsConsumed = 1,
        bool usesArm32VfpSlots = false)
    {
        Offset = offset < 0 ? 0 : offset;
        Size = size <= 0 ? 1 : size;
        RegisterClass = registerClass;
        RegisterSlotAlignment = registerSlotAlignment <= 1 ? 1 : registerSlotAlignment;
        MinimumRegisterSlots = minimumRegisterSlots <= 1 ? 1 : minimumRegisterSlots;
        ForceStackAfterStack = forceStackAfterStack;
        StackSlotAlignment = stackSlotAlignment <= 1 ? 1 : stackSlotAlignment;
        ArgumentRegisters = argumentRegisters.IsDefault ? ImmutableArray<MachineRegister>.Empty : argumentRegisters;
        ReturnRegisters = returnRegisters.IsDefault ? ImmutableArray<MachineRegister>.Empty : returnRegisters;
        UsesUnifiedArgumentCursor = usesUnifiedArgumentCursor;
        RegisterSlotsConsumed = registerSlotsConsumed <= 1 ? 1 : registerSlotsConsumed;
        UsesArm32VfpSlots = usesArm32VfpSlots;
    }
}

internal readonly struct AbiValue
{
    public QualifiedType Type { get; }
    public AbiPassingKind PassingKind { get; }
    public int Size { get; }
    public int Alignment { get; }
    public ImmutableArray<AbiSegment> Segments { get; }
    public int IndirectSize { get; }
    public bool RequiresAllRegisters { get; }
    /// <summary>Gets the segments of the integer convention used when the registers of these segments run out</summary>
    public ImmutableArray<AbiSegment> FallbackSegments { get; }
    /// <summary>Gets whether a value that goes to the stack for want of registers leaves them to later arguments</summary>
    public bool KeepsRegistersWhenStacked { get; }

    public AbiValue(
        QualifiedType type,
        AbiPassingKind passingKind,
        int size,
        int alignment,
        ImmutableArray<AbiSegment> segments,
        int indirectSize = 0,
        bool requiresAllRegisters = false,
        ImmutableArray<AbiSegment> fallbackSegments = default,
        bool keepsRegistersWhenStacked = false)
    {
        Type = type;
        PassingKind = passingKind;
        Size = Math.Max(0, size);
        Alignment = Math.Max(1, alignment);
        Segments = segments.IsDefault ? ImmutableArray<AbiSegment>.Empty : segments;
        IndirectSize = indirectSize <= 0 ? Math.Max(1, Size) : indirectSize;
        RequiresAllRegisters = requiresAllRegisters;
        FallbackSegments = fallbackSegments.IsDefault ? ImmutableArray<AbiSegment>.Empty : fallbackSegments;
        KeepsRegistersWhenStacked = keepsRegistersWhenStacked;
    }

    public AbiValue WithFallback(ImmutableArray<AbiSegment> fallbackSegments)
        => new(Type, PassingKind, Size, Alignment, Segments, IndirectSize, RequiresAllRegisters, fallbackSegments, KeepsRegistersWhenStacked);

    public static AbiValue Void(QualifiedType type)
        => new AbiValue(type, AbiPassingKind.Void, 0, 1, ImmutableArray<AbiSegment>.Empty);

    public static AbiValue Scalar(QualifiedType type, AbiRegisterClass registerClass, int size, int alignment)
        => new AbiValue(type, AbiPassingKind.Scalar, size, alignment, ImmutableArray.Create(new AbiSegment(0, size, registerClass)));

    public static AbiValue MultiRegister(
        QualifiedType type,
        int size,
        int alignment,
        ImmutableArray<AbiSegment> segments,
        bool requiresAllRegisters = false)
        => new AbiValue(type, AbiPassingKind.MultiRegister, size, alignment, segments, requiresAllRegisters: requiresAllRegisters);

    public static AbiValue Stack(QualifiedType type, int size, int alignment)
        => new AbiValue(type, AbiPassingKind.Stack, size, alignment, ImmutableArray<AbiSegment>.Empty);

    public static AbiValue Indirect(QualifiedType type, int size, int alignment, int pointerSize)
        => new AbiValue(type, AbiPassingKind.Indirect, size, alignment, ImmutableArray<AbiSegment>.Empty, indirectSize: pointerSize);

    public static AbiValue Unsupported(QualifiedType type)
        => new AbiValue(type, AbiPassingKind.Unsupported, 0, 1, ImmutableArray<AbiSegment>.Empty);
}

internal readonly struct AbiLocation
{
    private readonly AbiLocationKind _kind;
    private readonly MachineRegister _register;
    private readonly int _stackSlotIndex;
    private readonly int _stackOffset;
    private readonly int _size;
    private readonly int _alignment;
    private readonly int _registerByteOffset;
    private readonly AbiRegisterClass _registerClass;

    public static readonly AbiLocation None = new AbiLocation(AbiLocationKind.None, MachineRegister.Invalid, 0, 0, 0, 1, AbiRegisterClass.General);
    public static readonly AbiLocation RegisterGroup = new AbiLocation(AbiLocationKind.RegisterGroup, MachineRegister.Invalid, 0, 0, 0, 1, AbiRegisterClass.General);

    public AbiLocationKind Kind => _kind;
    public MachineRegister Register => _register;
    public int StackSlotIndex => _stackSlotIndex;
    public int StackOffset => _stackOffset;
    public int Size => _size;
    public int Alignment => _alignment;
    public int RegisterByteOffset => _registerByteOffset;
    public AbiRegisterClass RegisterClass => _registerClass;

    private AbiLocation(
        AbiLocationKind kind,
        MachineRegister register,
        int stackSlotIndex,
        int stackOffset,
        int size,
        int alignment,
        AbiRegisterClass registerClass,
        int registerByteOffset = 0)
    {
        _kind = kind;
        _register = register;
        _stackSlotIndex = stackSlotIndex;
        _stackOffset = stackOffset < 0 ? 0 : stackOffset;
        _size = size < 0 ? 0 : size;
        _alignment = alignment < 1 ? 1 : alignment;
        _registerClass = registerClass;
        _registerByteOffset = registerByteOffset < 0 ? 0 : registerByteOffset;
    }

    public static AbiLocation FromRegister(
        MachineRegister register,
        int size,
        AbiRegisterClass registerClass,
        int stackOffset = 0,
        int registerByteOffset = 0)
    {
        var alignment = Math.Min(size < 1 ? 1 : size, 8);
        return new AbiLocation(
            AbiLocationKind.Register,
            register,
            -1,
            stackOffset,
            size,
            alignment,
            registerClass,
            registerByteOffset);
    }

    public static AbiLocation FromStack(int slotIndex, int offset, int size, int alignment)
        => new AbiLocation(AbiLocationKind.Stack, MachineRegister.Invalid, slotIndex, offset, size, alignment, AbiRegisterClass.General);

    public int StackByteOffset(int stackSlotSize)
        => checked(_stackSlotIndex * stackSlotSize + _stackOffset);

    public int EndByte(int stackSlotSize)
        => checked(StackByteOffset(stackSlotSize) + Math.Max(1, _size));
}
