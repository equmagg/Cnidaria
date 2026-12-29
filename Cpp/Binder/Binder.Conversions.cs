using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Numerics;

namespace Cnidaria.Cpp;

internal sealed partial class Binder
{
    // Ordered from best to worst
    private enum ConversionRank : byte
    {
        Exact,
        Promotion,
        Standard,
        User,
        Ellipsis,
        None,
    }

    /// <summary>Holds what a conversion depends on, which for the result of a conversion function is known without an expression</summary>
    private readonly record struct Operand(QualifiedType Type, ValueCategory Category, BoundExpression? Expression = null)
    {
        public static implicit operator Operand(BoundExpression expression) => new(expression.Type, expression.Category, expression);
    }

    /// <summary>Describes how a value gets to a type and everything overload resolution compares about it</summary>
    private sealed record ImplicitConversion(ConversionRank Rank, QualifiedType Target)
    {
        public static ImplicitConversion None { get; } = new(ConversionRank.None, TypeCatalog.Error);
        public static ImplicitConversion Ellipsis { get; } = new(ConversionRank.Ellipsis, TypeCatalog.Error);

        public bool AddsQualifiers { get; init; }

        /// <summary>Gets the number of steps to the base class an object or pointer is converted to</summary>
        public int BaseDistance { get; init; }
        public bool IsToVoidPointer { get; init; }
        public bool IsPointerToBool { get; init; }
        public bool IsNullToPointer { get; init; }

        public bool BindsReference { get; init; }
        public bool BindsRValueReference { get; init; }
        public bool BindsToRValue { get; init; }
        public bool NeedsTemporary { get; init; }

        /// <summary>Tells that a braced list becomes a std::initializer_list</summary>
        public bool IsWholeList { get; init; }

        /// <summary>Tells that the conversion is for the object of a member function without a reference qualifier</summary>
        public bool IsObject { get; init; }

        /// <summary>Gets the constructor or conversion function, with the conversion of its argument and of what it returns</summary>
        public FunctionSymbol? Function { get; init; }
        public ImplicitConversion? Argument { get; init; }
        public ImplicitConversion? Result { get; init; }
        public bool IsAmbiguous { get; init; }

        public bool Exists => Rank != ConversionRank.None;
        public bool IsIdentity => Rank == ConversionRank.Exact && !AddsQualifiers;
    }

    // Classification

    private ImplicitConversion Classify(Operand from, QualifiedType to, bool allowUser = true, bool allowExplicit = false)
    {
        if (from.Expression is BoundOverloadGroup group)
        {
            if (FindGroupTarget(group, to) is FunctionSymbol chosen)
                return chosen.HasThis ? Classify(GetFunctionOperand(chosen), to, allowUser) : new ImplicitConversion(ConversionRank.Exact, to);
            if (GetOnlyFunction(group) is not FunctionSymbol function || (function.HasThis && !group.IsMemberAddress))
                return ImplicitConversion.None;
            from = GetFunctionOperand(function);
        }

        if (from.Expression is BoundList list)
            return ClassifyList(list, to, allowUser);

        if (to.Type is ReferenceTypeSymbol reference)
            return ClassifyReference(from, reference, allowUser, allowExplicit);

        ImplicitConversion standard = ClassifyStandard(from, to);
        return standard.Exists || !allowUser ? standard : ClassifyUser(from, to, allowExplicit);
    }

    private Operand GetFunctionOperand(FunctionSymbol function) => function.HasThis
        ? new Operand(_types.MemberPointerTo(function.ContainingClass!, function.Type), ValueCategory.PRValue)
        : new Operand(function.Type, ValueCategory.LValue);

    private ImplicitConversion ClassifyStandard(Operand from, QualifiedType to)
    {
        TypeSymbol source = _types.Decay(from.Type).Type;
        TypeSymbol target = to.Type;
        to = to.Unqualified;
        if (ReferenceEquals(source, target))
            return target.IsVoid ? ImplicitConversion.None : new ImplicitConversion(ConversionRank.Exact, to);

        EnsureComplete(source);
        if (source is ClassSymbol sourceClass)
        {
            int distance = target is ClassSymbol @base ? sourceClass.GetDistanceTo(@base) : -1;
            return distance > 0 ? new ImplicitConversion(ConversionRank.Standard, to) { BaseDistance = distance } : ImplicitConversion.None;
        }

        if (target.IsBool)
        {
            if (source is PointerTypeSymbol or MemberPointerTypeSymbol)
                return new ImplicitConversion(ConversionRank.Standard, to) { IsPointerToBool = true };
            return source.IsArithmeticOrUnscopedEnum ? new ImplicitConversion(ConversionRank.Standard, to) : ImplicitConversion.None;
        }

        if (target.IsArithmetic)
        {
            if (!source.IsArithmeticOrUnscopedEnum)
                return ImplicitConversion.None;

            bool isPromotion = source.IsIntegerOrUnscopedEnum
                ? ReferenceEquals(_facts.Promote(source), target) || (source is EnumSymbol enumeration && enumeration.HasFixedUnderlyingType && ReferenceEquals(enumeration.UnderlyingType, target))
                : source.IsBuiltin(BuiltinTypeKind.Float) && target.IsBuiltin(BuiltinTypeKind.Double);
            return new ImplicitConversion(isPromotion ? ConversionRank.Promotion : ConversionRank.Standard, to);
        }

        if (target.IsNullPointer)
            return IsNullConstant(from) ? new ImplicitConversion(ConversionRank.Standard, to) : ImplicitConversion.None;

        if (target is MemberPointerTypeSymbol member)
            return ClassifyMemberPointer(from, source, member);
        if (target is not PointerTypeSymbol pointer)
            return ImplicitConversion.None;

        if (source is not PointerTypeSymbol sourcePointer)
            return source.IsNullPointer || IsNullConstant(from) ? new ImplicitConversion(ConversionRank.Standard, to) { IsNullToPointer = true } : ImplicitConversion.None;

        QualifiedType pointee = pointer.PointeeType;
        QualifiedType sourcePointee = sourcePointer.PointeeType;
        if (IsQualificationConversion(sourcePointee, pointee))
            return new ImplicitConversion(ConversionRank.Exact, to) { AddsQualifiers = true };

        if ((sourcePointee.ObjectQualifiers & ~pointee.Qualifiers) != 0)
            return ImplicitConversion.None;

        if (pointee.Type.IsVoid && !sourcePointee.Type.IsFunction)
            return new ImplicitConversion(ConversionRank.Standard, to) { IsToVoidPointer = true };

        EnsureComplete(sourcePointee.Type);
        return sourcePointee.Type is ClassSymbol derived && pointee.Type is ClassSymbol baseClass && derived.GetDistanceTo(baseClass) is > 0 and int steps
            ? new ImplicitConversion(ConversionRank.Standard, to) { BaseDistance = steps }
            : ImplicitConversion.None;
    }

    private static bool IsNullConstant(Operand operand)
        => operand.Type.Type.IsNullPointer
            || (operand.Expression is BoundLiteral literal
                && literal.Syntax is LiteralExpressionSyntax syntax
                && syntax.LiteralToken.Kind is SyntaxKind.IntegerLiteralToken or SyntaxKind.NullKeyword
                && literal.ConstantValue is ConstantValue value
                && !value.IsFloating
                && value.IsZero);

    // Below the first level, every pointer on the way to an added qualifier has to be const itself
    private bool IsQualificationConversion(QualifiedType from, QualifiedType to, bool isConstSoFar = true)
    {
        if (from == to)
            return true;
        if ((from.Qualifiers & ~to.Qualifiers) != 0 || (from.Qualifiers != to.Qualifiers && !isConstSoFar))
            return false;
        if (ReferenceEquals(from.Type, to.Type))
            return true;

        return (from.Type, to.Type) switch
        {
            (PointerTypeSymbol first, PointerTypeSymbol second)
                => IsQualificationConversion(first.PointeeType, second.PointeeType, isConstSoFar && (to.Qualifiers & TypeQualifiers.Const) != 0),
            (MemberPointerTypeSymbol first, MemberPointerTypeSymbol second) when ReferenceEquals(first.ClassType, second.ClassType)
                => IsQualificationConversion(first.MemberType, second.MemberType, isConstSoFar && (to.Qualifiers & TypeQualifiers.Const) != 0),
            (ArrayTypeSymbol first, ArrayTypeSymbol second) when first.Length == second.Length || second.Length is null
                => IsQualificationConversion(first.ElementType, second.ElementType, isConstSoFar),
            (FunctionTypeSymbol first, FunctionTypeSymbol second) when first.IsNoexcept => ReferenceEquals(_types.WithNoexcept(first, false), second),
            _ => false,
        };
    }

    /// <summary>Tests whether a reference to a type can name objects of another one when qualifiers are left aside</summary>
    private bool IsReferenceRelated(QualifiedType referred, QualifiedType type)
    {
        TypeSymbol target = _types.Unqualify(referred).Type;
        TypeSymbol source = _types.Unqualify(type).Type;
        if (ReferenceEquals(source, target))
            return true;

        EnsureComplete(source);
        return (source is ClassSymbol derived && target is ClassSymbol @base && derived.IsDerivedFrom(@base))
            || (source is FunctionTypeSymbol function && function.IsNoexcept && ReferenceEquals(_types.WithNoexcept(function, false), target));
    }

    private ImplicitConversion ClassifyReference(Operand from, ReferenceTypeSymbol to, bool allowUser, bool allowExplicit)
    {
        QualifiedType referred = to.ReferredType;
        bool isRelated = IsReferenceRelated(referred, from.Type);
        bool isCompatible = isRelated && (from.Type.ObjectQualifiers & ~referred.ObjectQualifiers) == 0;
        bool takesRValues = to.IsRValue || (referred.IsConst && !referred.IsVolatile);
        bool isLValue = from.Category == ValueCategory.LValue;
        bool isBitField = from.Expression?.IsBitField == true;

        var binding = new ImplicitConversion(ConversionRank.Exact, referred)
        {
            BindsReference = true,
            BindsRValueReference = to.IsRValue,
            BindsToRValue = !isLValue,
        };

        if (isCompatible && !isBitField)
        {
            bool isObject = from.Category != ValueCategory.PRValue || !from.Type.Type.IsScalar;
            bool canBind = to.IsRValue ? !isLValue || referred.Type.IsFunction : isLValue || takesRValues;
            if (!canBind)
                return ImplicitConversion.None;

            int distance = from.Type.Type is ClassSymbol derived ? Math.Max(derived.GetDistanceTo((ClassSymbol)referred.Type), 0) : 0;
            if (isObject)
                return binding with { Rank = distance > 0 ? ConversionRank.Standard : ConversionRank.Exact, BaseDistance = distance };
        }
        else if (!isRelated && allowUser && from.Type.Type is ClassSymbol source)
        {
            // A conversion function can give an object to bind to
            ImplicitConversion converted = ChooseUserConversion(GetConversions(source, new QualifiedType(to))
                .Where(function => allowExplicit || !function.IsExplicit)
                .Select(function => ClassifyConversionFunction(from, function, result => ClassifyReference(result, to, allowUser: false, allowExplicit: false)))
                .Where(static conversion => conversion.Exists && !conversion.Result!.NeedsTemporary));
            if (converted.Exists)
                return converted with { BindsReference = true, BindsRValueReference = to.IsRValue };
        }

        // Anything else needs a temporary, which cannot stand in for an object that is there already
        if (!takesRValues || (isRelated && (!isCompatible || (to.IsRValue && isLValue))))
            return ImplicitConversion.None;

        ImplicitConversion value = Classify(from, referred.Unqualified, allowUser, allowExplicit);
        return !value.Exists ? value : value with
        {
            Target = referred,
            BindsReference = true,
            BindsRValueReference = to.IsRValue,
            BindsToRValue = true,
            NeedsTemporary = true,
        };
    }

    private ImplicitConversion ClassifyUser(Operand from, QualifiedType to, bool allowExplicit)
    {
        var candidates = new List<ImplicitConversion>();
        if (to.Type is ClassSymbol target)
        {
            EnsureComplete(target);
            foreach (FunctionSymbol declared in target.Constructors)
            {
                if ((declared.IsTemplate ? DeduceCall(declared, default, [from], allowUser: false) : declared) is not FunctionSymbol constructor)
                    continue;
                if ((constructor.IsExplicit && !allowExplicit) || constructor.RequiredParameterCount > 1 || (constructor.Parameters.IsEmpty && !constructor.FunctionType.IsVariadic))
                    continue;

                ImplicitConversion argument = constructor.Parameters.IsEmpty ? ImplicitConversion.Ellipsis : Classify(from, constructor.Parameters[0].Type, allowUser: false);
                if (argument.Exists)
                    candidates.Add(new ImplicitConversion(ConversionRank.User, to.Unqualified) { Function = constructor, Argument = argument });
            }
        }

        if (from.Type.Type is ClassSymbol source)
        {
            foreach (FunctionSymbol function in GetConversions(source, to))
            {
                if (function.IsExplicit && !allowExplicit)
                    continue;

                ImplicitConversion conversion = ClassifyConversionFunction(from, function, result => ClassifyStandard(result, to));

                // Even a cast does not combine an explicit function with another conversion
                if (conversion.Exists && (!function.IsExplicit || conversion.Result!.Rank == ConversionRank.Exact))
                    candidates.Add(conversion);
            }
        }

        return ChooseUserConversion(candidates);
    }

    private ImplicitConversion ClassifyConversionFunction(Operand from, FunctionSymbol function, Func<Operand, ImplicitConversion> classifyResult)
    {
        ImplicitConversion receiver = ClassifyObject(from, function);
        if (!receiver.Exists)
            return ImplicitConversion.None;

        (QualifiedType type, ValueCategory category) = GetResult(function.FunctionType.ReturnType);
        ImplicitConversion result = classifyResult(new Operand(type, category));
        return result.Exists
            ? new ImplicitConversion(ConversionRank.User, result.Target) { Function = function, Argument = receiver, Result = result }
            : ImplicitConversion.None;
    }

    private ImplicitConversion ChooseUserConversion(IEnumerable<ImplicitConversion> candidates)
    {
        ImmutableArray<ImplicitConversion> conversions = [.. candidates];
        if (conversions.IsEmpty)
            return ImplicitConversion.None;

        ImplicitConversion? best = conversions.FirstOrDefault(conversion => conversions.All(other => ReferenceEquals(conversion, other) || CompareUser(conversion, other) < 0));
        return best ?? conversions[0] with { IsAmbiguous = true };

        int CompareUser(ImplicitConversion left, ImplicitConversion right)
        {
            int comparison = Compare(left.Argument!, right.Argument!);
            if (comparison == 0 && left.Result is not null && right.Result is not null)
                comparison = Compare(left.Result, right.Result);
            return comparison != 0 ? comparison : CompareFunctions(left.Function!, right.Function!);
        }
    }

    /// <summary>Gets the conversion functions of a class, with what templates among them give for a type</summary>
    private IEnumerable<FunctionSymbol> GetConversions(ClassSymbol @class, QualifiedType to)
    {
        EnsureComplete(@class);
        return GetConversions(@class).Select(function => function.IsTemplate ? DeduceConversion(function, to) : function).Append(FindPointerConversion(@class, to)).OfType<FunctionSymbol>();
    }

    /// <summary>Gets the conversion functions of a class with those of its bases that it does not hide</summary>
    private static List<FunctionSymbol> GetConversions(ClassSymbol @class)
    {
        List<FunctionSymbol> functions = [.. @class.Conversions];
        foreach (BaseClass @base in @class.Bases)
        {
            foreach (FunctionSymbol inherited in GetConversions(@base.Type))
            {
                if (!functions.Contains(inherited) && !@class.Conversions.Any(function => function.FunctionType.ReturnType == inherited.FunctionType.ReturnType))
                    functions.Add(inherited);
            }
        }

        return functions;
    }

    /// <summary>Classifies the conversion of an object to what 'this' points to in a member function</summary>
    private ImplicitConversion ClassifyObject(Operand from, FunctionSymbol function)
    {
        if (function.HasExplicitObject)
            return Classify(from, function.Parameters[0].Type, allowUser: false);

        FunctionTypeSymbol type = function.FunctionType;
        ClassSymbol @class = function.ContainingClass!;
        int distance = from.Type.Type is ClassSymbol source ? source.GetDistanceTo(@class) : -1;
        bool isLValue = from.Category == ValueCategory.LValue;
        bool canBind = type.ReferenceQualifier switch
        {
            ReferenceQualifier.LValue => isLValue || type.Qualifiers == TypeQualifiers.Const,
            ReferenceQualifier.RValue => !isLValue,
            _ => true,
        };
        if (distance < 0 || !canBind || (from.Type.Qualifiers & ~type.Qualifiers) != 0)
            return ImplicitConversion.None;

        return new ImplicitConversion(distance > 0 ? ConversionRank.Standard : ConversionRank.Exact, new QualifiedType(@class, type.Qualifiers))
        {
            BaseDistance = distance,
            BindsReference = true,
            BindsRValueReference = type.ReferenceQualifier == ReferenceQualifier.RValue,
            BindsToRValue = !isLValue,
            IsObject = type.ReferenceQualifier == ReferenceQualifier.None,
        };
    }

    private ImplicitConversion ClassifyList(BoundList list, QualifiedType to, bool allowUser)
    {
        if (list.Items.Any(static item => item.HasErrors))
            return ImplicitConversion.None;

        if (to.Type is ReferenceTypeSymbol reference)
        {
            QualifiedType referred = reference.ReferredType;
            if (!reference.IsRValue && !referred.IsConst)
                return ImplicitConversion.None;

            ImplicitConversion value = ClassifyList(list, _types.Unqualify(referred), allowUser);
            return !value.Exists ? value : value with { Target = referred, BindsReference = true, BindsRValueReference = reference.IsRValue, BindsToRValue = true, NeedsTemporary = true };
        }

        to = to.Unqualified;
        ImmutableArray<BoundExpression> items = list.Items;
        switch (to.Type)
        {
            case ArrayTypeSymbol array:
                return (array.Length is null || items.Length <= array.Length) && items.All(item => Classify(item, array.ElementType, allowUser).Exists)
                    ? new ImplicitConversion(ConversionRank.Exact, to)
                    : ImplicitConversion.None;

            case ClassSymbol @class:
                EnsureComplete(@class);
                if (IsInitializerList(to))
                    return ClassifyInitializerList(items, to, @class);
                if (items is [not BoundList and BoundExpression single] && single.Type.Type is ClassSymbol source && source.GetDistanceTo(@class) >= 0)
                    return Classify(single, to, allowUser);
                if (!allowUser)
                    return ImplicitConversion.None;

                if (@class.IsAggregate)
                    return IsAggregateList(@class, list) ? new ImplicitConversion(ConversionRank.User, to) : ImplicitConversion.None;

                if (items.IsEmpty && FindSpecialMember(@class, SpecialMember.DefaultConstructor) is FunctionSymbol @default)
                    return new ImplicitConversion(ConversionRank.User, to) { Function = @default, Argument = ImplicitConversion.Ellipsis };

                OverloadResult result = ResolveListConstructor(@class, list, out _);
                return result.Best is null
                    ? result.IsAmbiguous ? new ImplicitConversion(ConversionRank.User, to) { IsAmbiguous = true } : ImplicitConversion.None
                    : new ImplicitConversion(ConversionRank.User, to) { Function = result.Best.Function, Argument = ImplicitConversion.Ellipsis };

            default:
                return items switch
                {
                    [] => new ImplicitConversion(ConversionRank.Exact, to),
                    [not BoundList and BoundExpression item] => Classify(item, to, allowUser),
                    _ => ImplicitConversion.None,
                };
        }
    }

    // A list is as close to the parameter as its worst item
    private ImplicitConversion ClassifyInitializerList(ImmutableArray<BoundExpression> items, QualifiedType to, ClassSymbol @class)
    {
        ImplicitConversion worst = new(ConversionRank.Exact, to) { IsWholeList = true };
        foreach (BoundExpression item in items)
        {
            ImplicitConversion conversion = Classify(item, @class.TemplateArguments[0].Type);
            if (!conversion.Exists)
                return conversion;
            if (conversion.Rank > worst.Rank)
                worst = new ImplicitConversion(conversion.Rank, to) { Function = conversion.Function, IsWholeList = true };
        }

        return worst;
    }

    /// <summary>Finds the constructor for a braced list, which goes to one that takes the whole list if there is any</summary>
    private OverloadResult ResolveListConstructor(ClassSymbol @class, BoundList list, out bool isWhole)
    {
        isWhole = false;
        if (@class.Constructors.Any(TakesList))
        {
            OverloadResult result = ResolveOverload(@class.Constructors.Where(TakesList), null, [list]);
            isWhole = result.Best is not null || result.IsAmbiguous;
            if (isWhole)
                return result;
        }

        return ResolveOverload(@class.Constructors, null, list.Items);

        static bool TakesList(FunctionSymbol constructor) => constructor.RequiredParameterCount <= 1 && constructor.Parameters is [ParameterSymbol first, ..] && IsInitializerList(first.Type);
    }

    // Brace elision can only be judged while the list is taken apart, so a part that is an aggregate counts as a match
    private bool IsAggregateList(ClassSymbol @class, BoundList list)
    {
        ImmutableArray<QualifiedType> parts = GetAggregateParts(@class);
        if (list.HasDesignators)
        {
            return list.List.Items.All(item => item.Designators is [FieldDesignatorSyntax designator]
                && @class.Scope.LookupLocal(designator.NameToken.Text).Any(static symbol => symbol is FieldSymbol));
        }

        bool hasAggregates = parts.Any(static part => part.Type is ArrayTypeSymbol || (part.Type is ClassSymbol @class && @class.IsAggregate));
        return (hasAggregates || list.Items.Length <= parts.Length)
            && parts.Zip(list.Items).All(pair => hasAggregates || Classify(pair.Second, pair.First).Exists);
    }

    private static ImmutableArray<QualifiedType> GetAggregateParts(ClassSymbol @class)
    {
        IEnumerable<QualifiedType> fields = @class.Fields.Where(static field => !field.IsUnnamedBitField).Select(static field => field.Type);
        return [.. @class.Bases.Select(static @base => new QualifiedType(@base.Type)), .. @class.IsUnion ? fields.Take(1) : fields];
    }

    /// <summary>Compares two conversions of one argument, giving a negative number when the first is better</summary>
    private static int Compare(ImplicitConversion left, ImplicitConversion right)
    {
        if (left.Rank != right.Rank && (left.Rank >= ConversionRank.User || right.Rank >= ConversionRank.User))
            return left.Rank.CompareTo(right.Rank);
        if (left.IsWholeList != right.IsWholeList)
            return left.IsWholeList ? -1 : 1;

        if (left.Rank == ConversionRank.User)
        {
            // Ways through different functions cannot be told apart
            if (left.IsAmbiguous || right.IsAmbiguous || !ReferenceEquals(left.Function, right.Function))
                return 0;

            int comparison = left.Result is null || right.Result is null ? 0 : Compare(left.Result, right.Result);
            return comparison != 0 ? comparison : CompareBinding(left, right);
        }

        if (left.Rank != right.Rank)
            return left.Rank.CompareTo(right.Rank);
        if (left.Rank == ConversionRank.Ellipsis)
            return 0;
        if (left.IsPointerToBool != right.IsPointerToBool)
            return left.IsPointerToBool ? 1 : -1;
        if (left.IsToVoidPointer != right.IsToVoidPointer && (left.BaseDistance > 0 || right.BaseDistance > 0))
            return left.IsToVoidPointer ? 1 : -1;
        if (left.BaseDistance != right.BaseDistance)
            return left.BaseDistance.CompareTo(right.BaseDistance);

        if (left.IsIdentity != right.IsIdentity && left.Rank == ConversionRank.Exact)
            return left.IsIdentity ? -1 : 1;
        return CompareBinding(left, right);
    }

    private static int CompareBinding(ImplicitConversion left, ImplicitConversion right)
    {
        if (left.BindsReference && right.BindsReference && !left.IsObject && !right.IsObject && left.BindsRValueReference != right.BindsRValueReference)
        {
            // Rvalues prefer rvalue references, and functions lvalue references
            if (left.Target.Type.IsFunction)
                return left.BindsRValueReference ? 1 : -1;
            if (left.BindsToRValue && right.BindsToRValue)
                return left.BindsRValueReference ? -1 : 1;
        }

        return CompareQualifiers(left, right);
    }

    private static int CompareQualifiers(ImplicitConversion left, ImplicitConversion right)
    {
        QualifiedType first = left.Target;
        QualifiedType second = right.Target;
        if (!left.BindsReference || !right.BindsReference)
        {
            // Null becomes any pointer in one step, so qualifiers do not make one of them closer
            if (left.IsNullToPointer || GetTarget(first.Type) is not QualifiedType firstTarget || GetTarget(second.Type) is not QualifiedType secondTarget)
                return 0;
            (first, second) = (firstTarget, secondTarget);
        }

        TypeQualifiers firstQualifiers = first.ObjectQualifiers;
        TypeQualifiers secondQualifiers = second.ObjectQualifiers;
        if (firstQualifiers == secondQualifiers || first.Type is not ArrayTypeSymbol && !ReferenceEquals(first.Type, second.Type))
            return 0;
        if ((firstQualifiers & ~secondQualifiers) == 0)
            return -1;
        return (secondQualifiers & ~firstQualifiers) == 0 ? 1 : 0;

        static QualifiedType? GetTarget(TypeSymbol type) => type switch
        {
            PointerTypeSymbol pointer => pointer.PointeeType,
            MemberPointerTypeSymbol member => member.MemberType,
            _ => null,
        };
    }

    // Conversion

    /// <summary>Converts a value the way an initialization with '=' does, or binds the reference the type stands for</summary>
    private BoundExpression ConvertImplicitly(BoundExpression value, QualifiedType to, SyntaxNode? syntax, bool allowExplicit = false)
    {
        if (value.HasErrors || to.Type.IsError)
            return new BoundErrorExpression(syntax);

        if (value is not BoundList && !to.Type.IsReference && to.Type is ClassSymbol && !RequireDefined(syntax, to))
            return new BoundErrorExpression(syntax);

        ImplicitConversion conversion = Classify(value, to, allowExplicit: allowExplicit);
        if (!conversion.Exists)
            return Error(syntax, DescribeFailure(value, to));
        if (conversion.IsAmbiguous)
            return Error(syntax, $"The conversion from '{value.Type}' to '{to}' is ambiguous.");
        return Apply(value, to, conversion, syntax);
    }

    private string DescribeFailure(BoundExpression value, QualifiedType to)
    {
        if (value is BoundList)
            return $"The braced list does not fit '{to}'.";
        if (value is BoundOverloadGroup group)
            return $"No overload of '{group.Name}' matches '{to}'.";

        if (to.Type is ReferenceTypeSymbol reference && IsReferenceRelated(reference.ReferredType, value.Type))
        {
            if ((value.Type.ObjectQualifiers & ~reference.ReferredType.ObjectQualifiers) != 0)
                return $"A '{to}' cannot refer to an object of type '{value.Type}', which has more qualifiers.";
            return value.IsLValue
                ? $"The rvalue reference '{to}' cannot be bound to an lvalue."
                : $"The reference '{to}' cannot be bound to {(value.IsBitField ? "a bit-field" : "a temporary value")}.";
        }

        return $"Cannot convert '{value.Type}' to '{to}'.";
    }

    private BoundExpression Apply(BoundExpression value, QualifiedType to, ImplicitConversion conversion, SyntaxNode? syntax)
    {
        if (value is BoundOverloadGroup group)
        {
            FunctionSymbol target = FindGroupTarget(group, to) ?? GetOnlyFunction(group) ?? group.Functions[0];
            BoundExpression function = target.HasThis ? MakeMemberPointer(value.Syntax, target, group.NamingClass) : MakeFunctionExpression(value.Syntax, target);
            if (function.HasErrors)
                return function;
            return Apply(function, to, Classify(function, to), syntax);
        }

        if (value is BoundList list)
            return ListInitialize(to, list, isCopy: true, syntax);
        if (to.Type is not ReferenceTypeSymbol reference)
            return ApplyToValue(value, to.Unqualified, conversion, syntax);

        QualifiedType referred = reference.ReferredType;
        if (conversion.NeedsTemporary)
            return MakeTemporary(ApplyToValue(value, referred.Unqualified, conversion, syntax));

        if (conversion.Rank == ConversionRank.User)
            return Apply(MakeConversionCall(syntax, conversion, value), to, conversion.Result!, syntax);

        value = ToGLValue(value);
        return conversion.BaseDistance > 0 ? ConvertToBase(syntax, value, (ClassSymbol)referred.Type) : value;
    }

    private BoundExpression ApplyToValue(BoundExpression value, QualifiedType to, ImplicitConversion conversion, SyntaxNode? syntax)
    {
        if (conversion.Rank == ConversionRank.User)
        {
            if (conversion.Function!.IsConstructor)
                return MakeConstruction(syntax, to, conversion.Function, [value], [conversion.Argument!]);

            return ApplyToValue(MakeConversionCall(syntax, conversion, value), to, conversion.Result!, syntax);
        }

        if (to.Type is not ClassSymbol)
            return ConvertScalar(value, to, syntax);

        // A value of the class already is the new object
        return !value.IsGLValue && ReferenceEquals(value.Type.Type, to.Type) ? value : DirectInitialize(to, [value], syntax);
    }

    private BoundExpression MakeConversionCall(SyntaxNode? syntax, ImplicitConversion conversion, BoundExpression value)
        => MakeCall(syntax, conversion.Function!, value, [], [], isQualified: false);

    /// <summary>Converts between types that are not classes once it is clear that the conversion is allowed</summary>
    private BoundExpression ConvertScalar(BoundExpression value, QualifiedType to, SyntaxNode? syntax = null)
    {
        value = ToRValue(value);
        to = to.Unqualified;
        TypeSymbol source = value.Type.Type;
        TypeSymbol target = to.Type;
        if (value.HasErrors || ReferenceEquals(source, target))
            return value;

        syntax ??= value.Syntax;
        if (target.IsVoid)
            return new BoundConversion(syntax, ConversionKind.ToVoid, value, to);
        if (target.IsBool)
            return new BoundConversion(syntax, ConversionKind.ToBool, value, to, constantValue: value.ConstantValue is ConstantValue constant ? ConstantValue.FromBool(!constant.IsZero) : null);

        if (target is MemberPointerTypeSymbol member)
            return ConvertMemberPointer(syntax, value, member);
        if (target is PointerTypeSymbol pointer)
        {
            if (source.IsNullPointer || IsNullConstant(value))
                return new BoundConversion(syntax, ConversionKind.NullToPointer, value, to, constantValue: ConstantValue.FromInteger(0));
            if (source is not PointerTypeSymbol sourcePointer)
                return new BoundConversion(syntax, ConversionKind.IntegerToPointer, ConvertScalar(value, _facts.IsSigned(source) ? _facts.DifferenceType : _facts.SizeType), to);

            if (sourcePointer.PointeeType.Type is ClassSymbol derived && pointer.PointeeType.Type is ClassSymbol @base && derived.IsDerivedFrom(@base))
            {
                CheckBase(syntax, derived, @base);
                return new BoundConversion(syntax, ConversionKind.DerivedToBase, value, to);
            }

            return new BoundConversion(syntax, ConversionKind.Reinterpret, value, to, constantValue: value.ConstantValue);
        }

        if (target.IsNullPointer)
            return new BoundLiteral(syntax, to, ConstantValue.FromInteger(0));

        if (source is PointerTypeSymbol || source.IsNullPointer)
        {
            var address = new BoundConversion(syntax, ConversionKind.PointerToInteger, value, _facts.SizeType);
            return ConvertScalar(address, to, syntax);
        }

        ConversionKind kind = (source.IsFloating, target.IsFloating) switch
        {
            (true, true) => ConversionKind.Floating,
            (true, false) => ConversionKind.FloatingToInteger,
            (false, true) => ConversionKind.IntegerToFloating,
            _ => ConversionKind.Integer,
        };
        return new BoundConversion(syntax, kind, value, to, constantValue: value.ConstantValue is ConstantValue number ? FoldConversion(number, source, target) : null);
    }

    /// <summary>Reads an object, or lets an array or function decay to a pointer. Objects of classes stay as they are</summary>
    private BoundExpression ToRValue(BoundExpression expression)
    {
        expression = ResolveGroup(expression);
        if (expression.HasErrors)
            return expression;

        switch (expression.Type.Type)
        {
            case ArrayTypeSymbol array:
                return new BoundConversion(expression.Syntax, ConversionKind.ArrayToPointer, ToGLValue(expression), _types.PointerTo(array.ElementType));

            case FunctionTypeSymbol:
                return new BoundConversion(expression.Syntax, ConversionKind.FunctionToPointer, expression, _types.PointerTo(expression.Type));

            case ClassSymbol:
                return expression;

            default:
                return expression.IsGLValue
                    ? new BoundConversion(expression.Syntax, ConversionKind.LValueToRValue, expression, expression.Type.Unqualified, constantValue: expression.ConstantValue)
                    : expression;
        }
    }

    /// <summary>Puts a value into a temporary object if it is not in one already</summary>
    private BoundExpression ToGLValue(BoundExpression expression)
        => expression.IsGLValue || expression.HasErrors ? expression : MakeTemporary(expression);

    private BoundExpression MakeTemporary(BoundExpression value)
    {
        if (value.HasErrors)
            return value;

        UseDestructor(value.Syntax, value.Type);
        return new BoundTemporary(value.Syntax, value);
    }

    private BoundExpression Promote(BoundExpression value)
        => value.HasErrors ? value : ConvertScalar(value, new QualifiedType(_facts.Promote(_types.Decay(value.Type).Type)));

    /// <summary>Converts a condition, for which an explicit conversion function will do</summary>
    private BoundExpression ConvertToBool(BoundExpression value, SyntaxNode? syntax)
    {
        value = ResolveGroup(value);
        if (value.Type.Type.IsNullPointer)
            return ConvertScalar(value, TypeCatalog.Bool, syntax);
        return ConvertImplicitly(value, TypeCatalog.Bool, syntax, allowExplicit: true);
    }

    /// <summary>Converts an object of a class to the only scalar type its conversion functions lead to</summary>
    private BoundExpression ConvertClassOperand(BoundExpression value, Func<TypeSymbol, bool> accepts)
    {
        value = ResolveGroup(value);
        if (value.Type.Type is not ClassSymbol @class)
            return value;

        EnsureComplete(@class);
        ImmutableArray<FunctionSymbol> functions = [.. GetConversions(@class).Where(function => !function.IsExplicit && !function.IsTemplate
            && accepts(GetResult(function.FunctionType.ReturnType).Type.Type)
            && ClassifyObject(value, function).Exists)];

        // Of functions that differ in qualifiers only, the one closest to those of the object is meant
        if (functions.Length > 1 && functions.Skip(1).All(function => GetResult(function.FunctionType.ReturnType).Type.Type == GetResult(functions[0].FunctionType.ReturnType).Type.Type))
            functions = ResolveOverload(functions, value, []).Best is Candidate best ? [best.Function] : functions;
        return functions is [FunctionSymbol single] ? MakeCall(value.Syntax, single, value, [], [], isQualified: false) : value;
    }

    /// <summary>Converts an object to one of its base class subobjects</summary>
    private BoundExpression ConvertToBase(SyntaxNode? syntax, BoundExpression value, ClassSymbol target, bool isAccessChecked = true)
    {
        value = ToGLValue(value);
        if (value.HasErrors || ReferenceEquals(value.Type.Type, target))
            return value;

        CheckBase(syntax, (ClassSymbol)value.Type.Type, target, isAccessChecked);
        return new BoundConversion(syntax, ConversionKind.DerivedToBase, value, new QualifiedType(target, value.Type.Qualifiers), value.Category);
    }

    /// <summary>Takes the base class that a qualified name goes through, which can tell apart two copies of the one that has the member</summary>
    private BoundExpression NarrowToNamed(SyntaxNode? syntax, BoundExpression receiver, ClassSymbol? namingClass)
        => namingClass is not null && receiver.Type.Type is ClassSymbol @class && @class.IsDerivedFrom(namingClass)
            ? ConvertToBase(syntax, receiver, namingClass, isAccessChecked: false)
            : receiver;

    private void CheckBase(SyntaxNode? syntax, ClassSymbol derived, ClassSymbol target, bool isAccessChecked = true)
    {
        if (derived.CountSubobjects(target) > 1)
            Report(syntax, $"'{target}' is an ambiguous base of '{derived}'.");
        else if (isAccessChecked && !CanReachBase(derived, target))
            Report(syntax, $"'{target}' is an inaccessible base of '{derived}'.");
    }

    // Narrowing

    /// <summary>Converts an element of a braced list, which must not lose information</summary>
    private BoundExpression ConvertNarrowing(BoundExpression value, QualifiedType to, SyntaxNode? syntax)
    {
        BoundExpression converted = ConvertImplicitly(value, to, syntax);
        if (!converted.HasErrors)
            CheckNarrowing(value, to, syntax);
        return converted;
    }

    private void CheckNarrowing(BoundExpression value, QualifiedType to, SyntaxNode? syntax)
    {
        if (value is BoundList or BoundOverloadGroup || !IsNarrowing(value, (to.Type as ReferenceTypeSymbol)?.ReferredType.Type ?? to.Type))
            return;

        Report(syntax, value.ConstantValue is ConstantValue constant
            ? $"The value {constant} does not fit into '{to}'."
            : $"The conversion from '{value.Type}' to '{to}' can lose information.");
    }

    private bool IsNarrowing(BoundExpression value, TypeSymbol target)
    {
        TypeSymbol source = _types.Decay(value.Type).Type;
        if (ReferenceEquals(source, target))
            return false;
        if (source is PointerTypeSymbol or MemberPointerTypeSymbol)
            return target.IsBool;
        if (!source.IsArithmeticOrUnscopedEnum || !(target.IsArithmetic || target is EnumSymbol))
            return false;

        ConstantValue? constant = value.ConstantValue;
        if (source.IsFloating)
        {
            if (!target.IsFloating)
                return true;
            return _facts.SizeOf(target) < _facts.SizeOf(source)
                && (constant is not ConstantValue number || (double.IsFinite(number.Floating) && !double.IsFinite(Round(number.Floating, target))));
        }

        if (target.IsFloating)
            return constant is not ConstantValue integer || FoldConversion(FoldConversion(integer, source, target)!.Value, target, source) != integer;

        return !_facts.CanRepresentAll(target, source)
            && (constant is not ConstantValue known || ToBigInteger(known, source) != ToBigInteger(FoldConversion(known, source, target)!.Value, target));
    }

    // Constants

    private BoundExpression BindConstantOperand(ExpressionSyntax syntax) => ToRValue(BindExpression(syntax));

    private BoundExpression BindConstantCondition(ExpressionSyntax syntax) => EvaluateConstant(ConvertToBool(BindExpression(syntax), syntax));

    private Int128? BindIntegerConstant(ExpressionSyntax syntax)
    {
        BoundExpression value = EvaluateConstant(ToRValue(ConvertClassOperand(BindExpression(syntax), static type => type.IsIntegerOrUnscopedEnum)));
        if (value.HasErrors)
            return null;
        if (value.Type.Type.IsIntegerOrUnscopedEnum && value.ConstantValue is ConstantValue constant)
            return constant.Integer;

        Report(syntax, "Expected a constant integer.");
        return null;
    }

    private static double Round(double value, TypeSymbol type)
        => type.IsBuiltin(BuiltinTypeKind.Float) ? (float)value : value;

    private BigInteger ToBigInteger(ConstantValue value, TypeSymbol type)
        => _facts.IsSigned(type) ? value.Integer : (BigInteger)(UInt128)value.Integer;

    private ConstantValue? FoldConversion(ConstantValue value, TypeSymbol from, TypeSymbol to)
    {
        if (to.IsFloating)
        {
            if (value.IsFloating)
                return ConstantValue.FromFloating(Round(value.Floating, to));

            bool isSigned = _facts.IsSigned(from);
            return ConstantValue.FromFloating(to.IsBuiltin(BuiltinTypeKind.Float)
                ? isSigned ? (float)value.Integer : (float)(UInt128)value.Integer
                : isSigned ? (double)value.Integer : (double)(UInt128)value.Integer);
        }

        if (!value.IsFloating)
            return ConstantValue.FromInteger(_facts.Truncate(value.Integer, to));

        double truncated = Math.Truncate(value.Floating);
        if (!(Math.Abs(truncated) < 1.7e38) || !_facts.CanRepresent(to, (Int128)truncated))
            return null;
        return ConstantValue.FromInteger((Int128)truncated);
    }

    private ConstantValue? FoldUnary(UnaryOperatorKind @operator, BoundExpression operand)
        => operand.ConstantValue is ConstantValue value ? FoldUnary(@operator, value, operand.Type.Type) : null;

    private ConstantValue? FoldUnary(UnaryOperatorKind @operator, ConstantValue value, TypeSymbol type) => @operator switch
    {
        UnaryOperatorKind.Plus => value,
        UnaryOperatorKind.Not => ConstantValue.FromBool(value.IsZero),
        UnaryOperatorKind.Negate when value.IsFloating => ConstantValue.FromFloating(-value.Floating),
        UnaryOperatorKind.Negate => FromBigInteger(-ToBigInteger(value, type), type),
        UnaryOperatorKind.Complement => ConstantValue.FromInteger(_facts.Truncate(~value.Integer, type)),
        _ => null,
    };

    // Overflow of a signed type is not a constant expression, while unsigned types wrap
    private ConstantValue? FromBigInteger(BigInteger value, TypeSymbol type)
    {
        int width = _facts.GetBitWidth(type);
        if (_facts.IsSigned(type))
        {
            BigInteger limit = BigInteger.One << (width - 1);
            return value >= -limit && value < limit ? ConstantValue.FromInteger((Int128)value) : null;
        }

        return ConstantValue.FromInteger((Int128)(UInt128)(value & ((BigInteger.One << width) - 1)));
    }

    private ConstantValue? FoldBinary(BinaryOperatorKind @operator, BoundExpression left, BoundExpression right)
        => left.ConstantValue is ConstantValue first && right.ConstantValue is ConstantValue second ? FoldBinary(@operator, first, left.Type.Type, second, right.Type.Type) : null;

    private ConstantValue? FoldBinary(BinaryOperatorKind @operator, ConstantValue first, TypeSymbol type, ConstantValue second, TypeSymbol rightType)
    {
        if (first.IsFloating)
        {
            double x = first.Floating, y = second.Floating;
            return @operator switch
            {
                BinaryOperatorKind.Multiply => FromFloating(x * y),
                BinaryOperatorKind.Divide => FromFloating(x / y),
                BinaryOperatorKind.Add => FromFloating(x + y),
                BinaryOperatorKind.Subtract => FromFloating(x - y),
                BinaryOperatorKind.Equal => ConstantValue.FromBool(x == y),
                BinaryOperatorKind.NotEqual => ConstantValue.FromBool(x != y),
                BinaryOperatorKind.Less => ConstantValue.FromBool(x < y),
                BinaryOperatorKind.LessOrEqual => ConstantValue.FromBool(x <= y),
                BinaryOperatorKind.Greater => ConstantValue.FromBool(x > y),
                BinaryOperatorKind.GreaterOrEqual => ConstantValue.FromBool(x >= y),
                _ => null,
            };
        }

        if (type is PointerTypeSymbol or MemberPointerTypeSymbol || type.IsNullPointer)
            return @operator switch
            {
                BinaryOperatorKind.Equal => ConstantValue.FromBool(true),
                BinaryOperatorKind.NotEqual => ConstantValue.FromBool(false),
                _ => null,
            };

        BigInteger a = ToBigInteger(first, type), b = ToBigInteger(second, rightType);
        return @operator switch
        {
            BinaryOperatorKind.Multiply => FromBigInteger(a * b, type),
            BinaryOperatorKind.Divide => b.IsZero ? null : FromBigInteger(BigInteger.Divide(a, b), type),
            BinaryOperatorKind.Remainder => b.IsZero || FromBigInteger(BigInteger.Divide(a, b), type) is null ? null : FromBigInteger(BigInteger.Remainder(a, b), type),
            BinaryOperatorKind.Add => FromBigInteger(a + b, type),
            BinaryOperatorKind.Subtract => FromBigInteger(a - b, type),
            BinaryOperatorKind.ShiftLeft => IsShiftCount(b) ? ConstantValue.FromInteger(_facts.Truncate(first.Integer << (int)b, type)) : null,
            BinaryOperatorKind.ShiftRight => IsShiftCount(b) ? FromBigInteger(a >> (int)b, type) : null,
            BinaryOperatorKind.And => ConstantValue.FromInteger(first.Integer & second.Integer),
            BinaryOperatorKind.Xor => ConstantValue.FromInteger(first.Integer ^ second.Integer),
            BinaryOperatorKind.Or => ConstantValue.FromInteger(first.Integer | second.Integer),
            BinaryOperatorKind.Equal => ConstantValue.FromBool(a == b),
            BinaryOperatorKind.NotEqual => ConstantValue.FromBool(a != b),
            BinaryOperatorKind.Less => ConstantValue.FromBool(a < b),
            BinaryOperatorKind.LessOrEqual => ConstantValue.FromBool(a <= b),
            BinaryOperatorKind.Greater => ConstantValue.FromBool(a > b),
            BinaryOperatorKind.GreaterOrEqual => ConstantValue.FromBool(a >= b),
            _ => null,
        };

        ConstantValue? FromFloating(double value) => double.IsFinite(value) ? ConstantValue.FromFloating(Round(value, type)) : null;

        bool IsShiftCount(BigInteger count) => count >= 0 && count < _facts.GetBitWidth(type);
    }
}
