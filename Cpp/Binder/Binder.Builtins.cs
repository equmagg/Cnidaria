using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;

namespace Cnidaria.Cpp;

internal sealed partial class Binder
{
    /// <summary>Tells which questions about the initialization or assignment of a type a trait asks</summary>
    private enum TraitStrength : byte
    {
        Possible,
        Nothrow,
        Trivial,
    }

    /// <summary>Declares a vector type or intrinsic of RISC-V once a name refers to it, as there are thousands of them</summary>
    private Symbol? DeclareVectorName(string name)
    {
        if (C.RVVectorType.TryParseBuiltinName(name, out C.RVVectorType type))
        {
            var alias = new TypeAliasSymbol(name, new QualifiedType(new VectorTypeSymbol(type)));
            _global.Scope.Declare(alias);
            return alias;
        }

        if (!_model.SyntaxTree.DeclaresRiscVVectorIntrinsics || !name.StartsWith("__riscv_", StringComparison.Ordinal)
            || !C.RiscVVectorIntrinsics.TryGetDeclaration(name, out string text))
        {
            return null;
        }

        // An intrinsic is instructions rather than a call that could throw
        State state = SaveState();
        RestoreState(new State(_global.Scope, null, null, LanguageLinkage.C, null, null, false, new SemanticData(), false, false, null, null));
        foreach (DeclarationSyntax declaration in Parser.Parse(text.Replace(";", " noexcept;", StringComparison.Ordinal)).Root.Members)
            BindNamespaceMember(declaration);
        RestoreState(state);
        var intrinsic = _global.Scope.LookupLocal(name).FirstOrDefault() as FunctionSymbol;
        if (intrinsic is not null)
            intrinsic.IsVectorIntrinsic = true;
        return intrinsic;
    }

    /// <summary>Binds a call of something the compiler provides, or gives null when it does not know the name</summary>
    private BoundExpression? BindBuiltinCall(CallExpressionSyntax syntax, string name)
    {
        switch (name)
        {
            case "__builtin_addressof":
                if (BindBuiltinArguments(syntax, 1) is not [BoundExpression place])
                    return new BoundErrorExpression(syntax);
                return place.IsLValue
                    ? new BoundUnaryExpression(syntax, UnaryOperatorKind.AddressOf, place, _types.PointerTo(place.Type))
                    : Error(syntax, "Only something that stays in memory has an address.");

            case "__builtin_launder":
                return BindBuiltinArguments(syntax, 1) is [BoundExpression pointer] ? ToRValue(pointer) : new BoundErrorExpression(syntax);

            case "__builtin_expect":
                return BindBuiltinArguments(syntax, 2) is [BoundExpression value, _]
                    ? ConvertImplicitly(value, TypeCatalog.Builtin(BuiltinTypeKind.Long), syntax)
                    : new BoundErrorExpression(syntax);

            case "__builtin_is_constant_evaluated":
                return MakeConstantEvaluatedTest(syntax);

            case "__builtin_inf" or "__builtin_huge_val" or "__builtin_nan" or "__builtin_nans":
                return new BoundLiteral(syntax, TypeCatalog.Builtin(BuiltinTypeKind.Double), GetSpecialNumber(name));
            case "__builtin_inff" or "__builtin_huge_valf" or "__builtin_nanf" or "__builtin_nansf":
                return new BoundLiteral(syntax, TypeCatalog.Builtin(BuiltinTypeKind.Float), GetSpecialNumber(name));
            case "__builtin_infl" or "__builtin_huge_vall" or "__builtin_nanl" or "__builtin_nansl":
                return new BoundLiteral(syntax, TypeCatalog.Builtin(BuiltinTypeKind.LongDouble), GetSpecialNumber(name));
        }

        if (!name.StartsWith("__is_", StringComparison.Ordinal) && !name.StartsWith("__has_", StringComparison.Ordinal))
            return null;

        var types = ImmutableArray.CreateBuilder<QualifiedType>();
        foreach (ExpressionSyntax argument in syntax.Arguments)
        {
            ImmutableArray<QualifiedType?> operands = argument is PackExpansionSyntax pack
                ? ExpandPack(pack, () => TryBindTypeOperand(pack.Pattern), out _)
                : [TryBindTypeOperand(argument)];
            foreach (QualifiedType? operand in operands)
            {
                if (operand is not QualifiedType type)
                    return Error(argument, "Expected a type.");
                types.Add(type);
            }
        }

        if (types.Count == 0)
            return Error(syntax, "Expected a type.");
        if (types.Any(static type => type.Type.IsError || type.Type.IsDependent))
            return new BoundErrorExpression(syntax);
        return EvaluateTrait(syntax, name, types.ToImmutable()) is bool result ? MakeInteger(syntax, TypeCatalog.Bool, result ? 1 : 0) : null;
    }

    private static ConstantValue GetSpecialNumber(string name)
        => ConstantValue.FromFloating(name.StartsWith("__builtin_nan", StringComparison.Ordinal) ? BitConverter.UInt64BitsToDouble(0x7FF8_0000_0000_0000) : double.PositiveInfinity);

    private BoundCall MakeConstantEvaluatedTest(SyntaxNode syntax) => new(syntax, ConstantEvaluatedFunction, null, null, [], false, TypeCatalog.Bool, ValueCategory.PRValue);

    private FunctionSymbol ConstantEvaluatedFunction => _constantEvaluatedFunction ??= new FunctionSymbol(
        "__builtin_is_constant_evaluated",
        _types.Function(TypeCatalog.Bool, [], isNoexcept: true),
        [],
        FunctionKind.Ordinary) { IsConstexpr = true, IsConstantEvaluatedTest = true };

    private FunctionSymbol? _constantEvaluatedFunction;

    private ImmutableArray<BoundExpression> BindBuiltinArguments(CallExpressionSyntax syntax, int count)
    {
        ImmutableArray<BoundExpression> arguments = [.. BindArguments(syntax.Arguments).Select(ResolveGroup)];
        if (arguments.Any(static argument => argument.HasErrors))
            return [];
        if (arguments.Length != count)
            Report(syntax, $"Expected {count} argument{(count == 1 ? string.Empty : "s")}.");
        return arguments.Length == count ? arguments : [];
    }

    private bool? EvaluateTrait(CallExpressionSyntax syntax, string name, ImmutableArray<QualifiedType> types)
    {
        QualifiedType type = types[0];
        TypeSymbol element = GetElementType(type.Type);
        EnsureComplete(element, syntax);
        var @class = element as ClassSymbol;
        ClassSymbol? plainClass = type.Type is ClassSymbol ? @class : null;
        if (types.Length == 2)
        {
            QualifiedType other = types[1];
            switch (name)
            {
                case "__is_same" or "__is_same_as":
                    return type == other;
                case "__is_base_of":
                    EnsureComplete(other.Type, syntax);
                    return plainClass is not null && !plainClass.IsUnion && other.Type is ClassSymbol derived && derived.GetDistanceTo(plainClass) >= 0;
                case "__is_convertible" or "__is_convertible_to" or "__is_nothrow_convertible":
                    return IsConvertible(type, other, name == "__is_nothrow_convertible");
                case "__is_assignable" or "__is_nothrow_assignable" or "__is_trivially_assignable":
                    return IsAssignable(type, other, GetStrength(name));
            }
        }

        switch (name)
        {
            case "__is_constructible" or "__is_nothrow_constructible" or "__is_trivially_constructible":
                return IsConstructible(type, types[1..], GetStrength(name));
            case "__is_destructible" or "__is_nothrow_destructible" or "__is_trivially_destructible":
                return IsDestructible(type, GetStrength(name));
        }

        if (types.Length != 1)
            return null;
        switch (name)
        {
            case "__is_void": return type.Type.IsVoid;
            case "__is_integral": return type.Type.IsInteger;
            case "__is_floating_point": return type.Type.IsFloating;
            case "__is_arithmetic": return type.Type.IsArithmetic;
            case "__is_const": return type.IsConst && !type.Type.IsReference;
            case "__is_volatile": return type.IsVolatile && !type.Type.IsReference;
            case "__is_array": return type.Type is ArrayTypeSymbol;
            case "__is_bounded_array": return type.Type is ArrayTypeSymbol && !type.Type.IsUnboundedArray;
            case "__is_unbounded_array": return type.Type.IsUnboundedArray;
            case "__is_pointer": return type.Type is PointerTypeSymbol;
            case "__is_reference": return type.Type.IsReference;
            case "__is_lvalue_reference": return type.Type.TypeKind == TypeKind.LValueReference;
            case "__is_rvalue_reference": return type.Type.TypeKind == TypeKind.RValueReference;
            case "__is_function": return type.Type.IsFunction;
            case "__is_signed": return type.Type.IsFloating || (type.Type.IsInteger && _facts.IsSigned(type.Type));
            case "__is_unsigned": return type.Type.IsInteger && !_facts.IsSigned(type.Type);
            case "__is_enum": return type.Type is EnumSymbol;
            case "__is_scoped_enum": return type.Type is EnumSymbol enumeration && enumeration.IsScoped;
            case "__is_class": return plainClass is not null && !plainClass.IsUnion;
            case "__is_union": return plainClass is not null && plainClass.IsUnion;
            case "__is_object": return !type.Type.IsVoid && !type.Type.IsReference && !type.Type.IsFunction;
            case "__is_scalar": return type.Type.IsScalar && type.Type is not VectorTypeSymbol;
            case "__is_member_pointer": return type.Type is MemberPointerTypeSymbol;
            case "__is_member_object_pointer": return type.Type is MemberPointerTypeSymbol data && !data.IsFunctionPointer;
            case "__is_member_function_pointer": return type.Type is MemberPointerTypeSymbol method && method.IsFunctionPointer;
        }

        // The rest looks inside of a class, which has to be there
        if (@class is not null && !RequireDefined(syntax, new QualifiedType(@class)))
            return false;
        switch (name)
        {
            case "__is_empty": return plainClass is not null && !plainClass.IsUnion && plainClass.IsEmpty;
            case "__is_polymorphic": return plainClass is not null && plainClass.IsPolymorphic;
            case "__is_abstract": return plainClass is not null && plainClass.IsAbstract;
            case "__is_final": return plainClass is not null && plainClass.IsFinal;
            case "__is_aggregate": return type.Type is ArrayTypeSymbol || (plainClass is not null && plainClass.IsAggregate);
            case "__is_trivially_copyable": return IsTriviallyCopyable();
            case "__is_trivial": return IsTriviallyCopyable() && IsConstructible(new QualifiedType(element), [], TraitStrength.Trivial);
            case "__is_pod": return IsTriviallyCopyable() && IsConstructible(new QualifiedType(element), [], TraitStrength.Trivial) && IsStandardLayout(element);
            case "__is_standard_layout": return (element.IsScalar || @class is not null) && IsStandardLayout(element);
            case "__has_virtual_destructor": return plainClass?.Destructor is FunctionSymbol destructor && destructor.IsVirtual;
            case "__has_unique_object_representations": return IsTriviallyCopyable() && HasUniqueRepresentation(element);
            default: return null;
        }

        bool IsTriviallyCopyable() => element.IsScalar || (@class is not null && @class.IsTriviallyCopyable);
    }

    private static TraitStrength GetStrength(string name)
        => name.StartsWith("__is_nothrow", StringComparison.Ordinal) ? TraitStrength.Nothrow
            : name.StartsWith("__is_trivially", StringComparison.Ordinal) ? TraitStrength.Trivial
            : TraitStrength.Possible;

    /// <summary>Makes an expression with the type and category std::declval gives</summary>
    private static BoundExpression? MakeOperand(QualifiedType type)
    {
        if (type.Type.IsVoid)
            return null;

        (QualifiedType referred, ValueCategory category) = type.Type is ReferenceTypeSymbol ? GetResult(type) : (type, type.Type.IsFunction ? ValueCategory.LValue : ValueCategory.XValue);
        return new BoundSymbolExpression(null, new VariableSymbol("__operand", type), referred, category);
    }

    // Runs an initialization or assignment for nothing but the question whether it works
    private bool Test(Func<BoundExpression> bind, TraitStrength strength, Func<BoundExpression, bool> isTrivial)
    {
        (bool canThrow, bool wasUnevaluated) = (_canThrow, _isUnevaluated);
        (_canThrow, _isUnevaluated) = (false, true);
        BoundExpression value = Try(bind, out bool hasErrors);
        bool result = !hasErrors && !value.HasErrors && strength switch
        {
            TraitStrength.Nothrow => !_canThrow,
            TraitStrength.Trivial => isTrivial(value),
            _ => true,
        };
        (_canThrow, _isUnevaluated) = (canThrow, wasUnevaluated);
        return result;
    }

    private bool IsConstructible(QualifiedType type, ImmutableArray<QualifiedType> argumentTypes, TraitStrength strength)
    {
        if (type.Type.IsVoid || type.Type.IsFunction || type.Type.IsUnboundedArray || (type.Type.IsReference && argumentTypes.Length != 1))
            return false;

        ImmutableArray<BoundExpression?> arguments = [.. argumentTypes.Select(MakeOperand)];
        if (arguments.Contains(null) || !IsDestructible(type, strength == TraitStrength.Trivial ? strength : TraitStrength.Possible))
            return false;
        return Test(
            () =>
            {
                if (!RequireComplete(null, type))
                    return new BoundErrorExpression(null);
                return arguments.IsEmpty ? ValueInitialize(type, null) : DirectInitialize(type, arguments.CastArray<BoundExpression>(), null);
            },
            strength,
            IsTrivial);

        static bool IsTrivial(BoundExpression value) => value switch
        {
            BoundConstruction construction => construction.Constructor.IsTrivial,
            BoundAggregate aggregate => aggregate.Elements.All(static element => IsTrivial(element.Value)) && (aggregate.Filler is null || IsTrivial(aggregate.Filler)),
            BoundConversion conversion => IsTrivial(conversion.Operand),
            BoundCall => false,
            _ => true,
        };
    }

    private bool IsAssignable(QualifiedType target, QualifiedType source, TraitStrength strength)
        => MakeOperand(target) is BoundExpression left && MakeOperand(source) is BoundExpression right
            && Test(() => BindAssignment(null, left, right), strength, static value => value is not BoundCall call || call.Function?.IsTrivial == true);

    private bool IsConvertible(QualifiedType from, QualifiedType to, bool isNothrow)
    {
        if (to.Type.IsVoid || from.Type.IsVoid)
            return to.Type.IsVoid && from.Type.IsVoid;
        if (to.Type.IsFunction || to.Type is ArrayTypeSymbol)
            return false;

        BoundExpression value = MakeOperand(from)!;
        return Test(
            () => RequireComplete(null, to) ? ConvertImplicitly(value, to, null) : new BoundErrorExpression(null),
            isNothrow ? TraitStrength.Nothrow : TraitStrength.Possible,
            static _ => true);
    }

    private bool IsDestructible(QualifiedType type, TraitStrength strength)
    {
        if (type.Type.IsReference)
            return true;
        if (type.Type.IsVoid || type.Type.IsFunction || type.Type.IsUnboundedArray)
            return false;
        if (GetElementType(type.Type) is not ClassSymbol @class)
            return true;

        EnsureComplete(@class);
        return @class.IsComplete && @class.Destructor is FunctionSymbol destructor && !destructor.IsDeleted && IsAccessible(destructor, @class, null) && strength switch
        {
            TraitStrength.Nothrow => destructor.FunctionType.IsNoexcept,
            TraitStrength.Trivial => destructor.IsTrivial,
            _ => true,
        };
    }

    private static bool IsStandardLayout(TypeSymbol type)
    {
        if (type is not ClassSymbol @class)
            return !type.IsReference;
        if (@class.HasTable || @class.Fields.Select(static field => field.Accessibility).Distinct().Count() > 1)
            return false;

        var bases = new List<ClassSymbol>(@class.Bases.Select(static @base => @base.Type));
        return @class.Fields.All(static field => IsStandardLayout(GetElementType(field.Type.Type)))
            && bases.TrueForAll(IsStandardLayout)
            && bases.Count(static @base => !@base.IsEmpty) + (@class.Fields.IsEmpty ? 0 : 1) <= 1;
    }

    private bool HasUniqueRepresentation(TypeSymbol type)
    {
        type = GetElementType(type);
        if (type is not ClassSymbol @class)
            return !type.IsFloating && !type.IsNullPointer;

        long size = @class.Bases.Sum(@base => @base.Type.IsEmpty ? 0 : _facts.SizeOf(@base.Type)) + @class.Fields.Sum(field => _facts.SizeOf(field.Type.Type));
        return !@class.IsUnion && !@class.HasTable && size == _facts.SizeOf(@class)
            && @class.Bases.All(@base => HasUniqueRepresentation(@base.Type))
            && @class.Fields.All(field => !field.IsBitField && HasUniqueRepresentation(field.Type.Type));
    }
}
