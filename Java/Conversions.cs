using System.Linq;
using Cnidaria.Cs;

namespace Cnidaria.Java;

///<summary>Identifies one conversion step</summary>
internal enum ConversionKind : byte
{
    None,
    Identity,
    WideningPrimitive,
    NarrowingPrimitive,
    ///<summary>A constant that keeps its value in a smaller or an unsigned type</summary>
    ConstantNarrowing,
    WideningReference,
    ///<summary>Checked at run time</summary>
    NarrowingReference,
    ///<summary>A primitive type to its wrapper, or any other value type to a reference type</summary>
    Boxing,
    ///<summary>A wrapper to its primitive type, null throws</summary>
    Unboxing,
    ///<summary>Between a C# enum and an integral type</summary>
    Enumeration,
    NullLiteral,
}

///<summary>Describes a conversion of one or two steps</summary>
///<remarks>The first step leads to the intermediate type, a default value represents no conversion</remarks>
internal readonly record struct Conversion(ConversionKind Kind, ConversionKind FirstKind = ConversionKind.None, TypeSymbol? IntermediateType = null)
{
    public bool Exists => Kind != ConversionKind.None;
    public bool IsIdentity => Kind == ConversionKind.Identity;
}

///<summary>Identifies the contexts of JLS chapter 5 that allow different implicit conversions</summary>
internal enum ConversionContext : byte
{
    ///<summary>The first phase of overload resolution, without boxing</summary>
    StrictInvocation,
    LooseInvocation,
    Assignment,
}

///<summary>Classifies conversions</summary>
internal sealed class Conversions(KnownTypes types)
{
    ///<summary>Finds the method that a lambda expression with a target type implements</summary>
    public FunctionalInterface? FindFunctionalInterface(TypeSymbol type) => types.MemberLookup.FindFunctionalInterface(type);

    public Conversion Classify(BoundExpression expression, TypeSymbol target, ConversionContext context)
    {
        TypeSymbol source = expression.Type;
        Conversion conversion = Classify(source, target, allowBoxing: context != ConversionContext.StrictInvocation);
        if (conversion.Exists || context == ConversionContext.StrictInvocation || !expression.ConstantValueOpt.HasValue || !TypeFacts.IsIntegral(source))
            return conversion;

        return ClassifyConstant(expression.ConstantValueOpt.Value, source, target, context);
    }

    // Any integral constant converts to an unsigned type that can hold it, Java only knows this for int constants, small types and assignments
    private Conversion ClassifyConstant(object value, TypeSymbol source, TypeSymbol target, ConversionContext context)
    {
        TypeSymbol? primitive = KnownTypes.Unbox(target);
        if (primitive is null || !TypeFacts.IsIntegral(primitive) || !ConstantFolder.IsInRange(value, primitive))
            return default;

        bool isUnsigned = TypeFacts.IsUnsigned(primitive) && primitive.SpecialType != SpecialType.System_Char;
        bool isJava = context == ConversionContext.Assignment && TypeFacts.IntegerBits(primitive) < 32 &&
            (TypeFacts.IntegerBits(source) < 32 || source.SpecialType == SpecialType.System_Int32);
        if (!isUnsigned && !isJava)
            return default;

        return primitive == target
            ? new Conversion(ConversionKind.ConstantNarrowing)
            : new Conversion(ConversionKind.Boxing, ConversionKind.ConstantNarrowing, primitive);
    }

    ///<summary>Classifies the conversions that need neither a cast nor a constant</summary>
    public Conversion Classify(TypeSymbol source, TypeSymbol target, bool allowBoxing)
    {
        if (source == target)
            return new Conversion(ConversionKind.Identity);
        if (TypeFacts.IsVoid(source) || TypeFacts.IsVoid(target) || TypeFacts.IsError(source) || TypeFacts.IsError(target))
            return default;
        if (TypeFacts.IsNull(source))
            return TypeFacts.IsReference(target) ? new Conversion(ConversionKind.NullLiteral) : default;
        if (IsWideningPrimitive(source, target))
            return new Conversion(ConversionKind.WideningPrimitive);

        bool isSourceReference = TypeFacts.IsReference(source);
        bool isTargetReference = TypeFacts.IsReference(target);
        if (isSourceReference && isTargetReference)
            return IsSubtype(source, target) || types.Relations.IsUncheckedSubtype(source, target) ? new Conversion(ConversionKind.WideningReference) : default;
        if (!allowBoxing)
            return default;

        if (isSourceReference)
        {
            if ((TypeFacts.UnderlyingValueType(source) ?? KnownTypes.Unbox(source)) is not TypeSymbol underlying)
                return default;
            if (underlying == target)
                return new Conversion(ConversionKind.Unboxing);

            return IsWideningPrimitive(underlying, target)
                ? new Conversion(ConversionKind.WideningPrimitive, ConversionKind.Unboxing, underlying)
                : default;
        }

        if (!isTargetReference || types.Box(source) is not TypeSymbol wrapper)
            return default;
        if (wrapper == target)
            return new Conversion(ConversionKind.Boxing);
        if (IsSubtype(wrapper, target))
            return new Conversion(ConversionKind.WideningReference, ConversionKind.Boxing, wrapper);

        return ImplementsInterface(source, target) ? new Conversion(ConversionKind.Boxing) : default;
    }

    ///<summary>Classifies the conversion of a cast</summary>
    public Conversion ClassifyCast(TypeSymbol source, TypeSymbol target)
    {
        Conversion conversion = Classify(source, target, allowBoxing: true);
        if (conversion.Exists)
            return conversion;
        if (TypeFacts.IsNumeric(source) && TypeFacts.IsNumeric(target))
            return new Conversion(ConversionKind.NarrowingPrimitive);
        if (TypeFacts.IsVoid(source) || TypeFacts.IsVoid(target) || TypeFacts.IsError(source) || TypeFacts.IsError(target) || TypeFacts.IsNull(source))
            return default;
        if (!TypeFacts.IsReference(source))
            return default;
        if (TypeFacts.IsReference(target))
            return IsCastable(source, target) ? new Conversion(ConversionKind.NarrowingReference) : default;

        // Object to int first checks for Integer, a wrapper only ever unboxes to its own type
        return types.Box(target) is TypeSymbol wrapper && wrapper != source && IsCastable(source, wrapper)
            ? new Conversion(ConversionKind.Unboxing, ConversionKind.NarrowingReference, wrapper)
            : default;
    }

    public static bool IsWideningPrimitive(TypeSymbol source, TypeSymbol target)
    {
        if (source == target || !TypeFacts.IsNumeric(source) || !TypeFacts.IsNumeric(target))
            return false;
        if (target.SpecialType == SpecialType.System_Double)
            return true;
        if (source.SpecialType == SpecialType.System_Double)
            return false;
        if (target.SpecialType == SpecialType.System_Single)
            return true;
        if (source.SpecialType == SpecialType.System_Single || target.SpecialType == SpecialType.System_Char)
            return false;

        int sourceBits = TypeFacts.IntegerBits(source);
        int targetBits = TypeFacts.IntegerBits(target);
        return TypeFacts.IsUnsigned(source)
            ? targetBits > sourceBits || targetBits == sourceBits && TypeFacts.IsUnsigned(target)
            : targetBits > sourceBits && !TypeFacts.IsUnsigned(target);
    }

    public bool IsSubtype(TypeSymbol source, TypeSymbol target) => types.Relations.IsSubtype(source, target);

    // A value type of C# has no wrapper with the same supertypes
    private bool ImplementsInterface(TypeSymbol source, TypeSymbol target)
        => target is NamedTypeSymbol named && types.Relations.AsSuper(source, named.OriginalDefinition) == target;

    ///<summary>Whether a value of the source type can be one of the target type at run time</summary>
    public bool IsCastable(TypeSymbol source, TypeSymbol target)
    {
        TypeRelations relations = types.Relations;
        if (IsSubtype(source, target) || IsSubtype(target, source) || relations.IsUncheckedSubtype(source, target) || relations.IsUncheckedSubtype(target, source))
            return true;
        if (TypeRelations.HasUpperBounds(source))
            return relations.GetUpperBounds(source).All(b => IsCastable(b, target));
        if (TypeRelations.HasUpperBounds(target))
            return relations.GetUpperBounds(target).All(b => IsCastable(source, b));
        if (source is ArrayTypeSymbol sourceArray && target is ArrayTypeSymbol targetArray)
        {
            return TypeFacts.IsReference(sourceArray.ElementType) && TypeFacts.IsReference(targetArray.ElementType) &&
                IsCastable(sourceArray.ElementType, targetArray.ElementType);
        }

        if (source is not NamedTypeSymbol sourceType || target is not NamedTypeSymbol targetType)
            return false;

        return !AreDisjoint(sourceType.OriginalDefinition, targetType.OriginalDefinition) && !relations.HasDistinctArguments(sourceType, targetType);
    }

    // No class can be a subtype of both types, JLS 5.1.6.1
    private bool AreDisjoint(NamedTypeSymbol first, NamedTypeSymbol second)
    {
        if (types.Relations.AsSuper(first, second) is not null || types.Relations.AsSuper(second, first) is not null)
            return false;

        return first.IsSealed || second.IsSealed || !TypeFacts.IsInterface(first) && !TypeFacts.IsInterface(second) ||
            HasDisjointSubtypes(first, second) || HasDisjointSubtypes(second, first);
    }

    private bool HasDisjointSubtypes(NamedTypeSymbol type, NamedTypeSymbol other)
        => type is SourceTypeSymbol source && !source.PermittedSubtypes.IsEmpty && source.PermittedSubtypes.All(s => AreDisjoint(s, other));
}
