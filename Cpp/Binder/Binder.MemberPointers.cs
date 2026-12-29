using System;
using System.Collections.Immutable;
using System.Linq;

namespace Cnidaria.Cpp;

internal sealed partial class Binder
{
    private static bool IsRelated(ClassSymbol first, ClassSymbol second)
        => ReferenceEquals(first, second) || first.IsDerivedFrom(second) || second.IsDerivedFrom(first);

    /// <summary>Gets the class whose objects a member is reached through</summary>
    internal static ClassSymbol GetMemberClass(TypedSymbol member) => member is FieldSymbol field ? GetNamedOwner(field) : member.ContainingClass!;

    // Addresses of members

    /// <summary>Binds what '&amp;' is applied to in the form that can name a member without an object</summary>
    private BoundExpression BindQualifiedOperand(QualifiedNameSyntax syntax)
    {
        NameResult result = LookupName(syntax);
        if (result.HasErrors || result.Symbols.IsEmpty)
            return BindName(syntax, result);
        if (result.Symbols is [FieldSymbol field])
            return MakeMemberPointer(syntax, field, result.NamingClass);
        if (!result.Symbols.All(static symbol => symbol is FunctionSymbol))
            return BindName(syntax, result);

        return new BoundOverloadGroup(syntax, result.Name, [.. result.Symbols.Cast<FunctionSymbol>()], null, isQualified: true)
        {
            NamingClass = result.NamingClass,
            TemplateArguments = result.Arguments,
            IsMemberAddress = true,
        };
    }

    private BoundExpression MakeMemberPointer(SyntaxNode? syntax, TypedSymbol member, ClassSymbol? namingClass)
    {
        switch (member)
        {
            case FieldSymbol field when field.IsBitField:
                return Error(syntax, "A bit-field has no address.");

            case FieldSymbol field when field.Type.Type.IsReference:
                return Error(syntax, $"There are no pointers to members that are references, such as '{field}'.");

            case FunctionSymbol function when function.IsConstructor || function.IsDestructor:
                return Error(syntax, "Constructors and destructors have no address.");

            case FunctionSymbol function when function.IsDeleted:
                return Error(syntax, $"'{function.ToDisplayString()}' is deleted.");

            case FunctionSymbol function:
                ResolveReturnType(function);
                if (ContainsPlaceholder(function.FunctionType.ReturnType))
                    return Error(syntax, $"The return type of '{function.Name}' is not known yet.");
                MarkUsed(function);
                break;
        }

        CheckAccess(syntax, member, namingClass, namingClass);
        if (syntax is not null)
            _data.References[syntax] = member;
        return new BoundMemberPointer(syntax, member, _types.MemberPointerTo(GetMemberClass(member), member.Type));
    }

    // Conversions

    private ImplicitConversion ClassifyMemberPointer(Operand from, TypeSymbol source, MemberPointerTypeSymbol target)
    {
        var to = new QualifiedType(target);
        if (source is not MemberPointerTypeSymbol pointer)
            return IsNullConstant(from) ? new ImplicitConversion(ConversionRank.Standard, to) { IsNullToPointer = true } : ImplicitConversion.None;
        if (!IsQualificationConversion(pointer.MemberType, target.MemberType))
            return ImplicitConversion.None;
        if (ReferenceEquals(pointer.ClassType, target.ClassType))
            return new ImplicitConversion(ConversionRank.Exact, to) { AddsQualifiers = true };

        // What works for a class also does for those derived from it, while pointers to objects go the other way
        EnsureComplete(target.ClassType);
        return target.ClassType is ClassSymbol derived && pointer.ClassType is ClassSymbol @base && derived.GetDistanceTo(@base) is > 0 and int distance
            ? new ImplicitConversion(ConversionRank.Standard, to) { BaseDistance = distance }
            : ImplicitConversion.None;
    }

    private BoundExpression ConvertMemberPointer(SyntaxNode? syntax, BoundExpression value, MemberPointerTypeSymbol target)
    {
        var to = new QualifiedType(target);
        if (value.Type.Type is not MemberPointerTypeSymbol source)
            return new BoundConversion(syntax, ConversionKind.NullToPointer, value, to, constantValue: ConstantValue.FromInteger(0));
        if (ReferenceEquals(source, target))
            return value;

        ConversionKind kind = ConversionKind.Reinterpret;
        if (!ReferenceEquals(source.ClassType, target.ClassType))
        {
            (var from, var @class) = ((ClassSymbol)source.ClassType, (ClassSymbol)target.ClassType);
            bool isToDerived = @class.IsDerivedFrom(from);
            (ClassSymbol derived, ClassSymbol @base) = isToDerived ? (@class, from) : (from, @class);
            if (IsBehindVirtual(derived, @base))
                return Error(syntax, $"'{@base}' is a virtual base of '{derived}', whose members have no fixed place in it.");
            CheckBase(syntax, derived, @base);
            kind = isToDerived ? ConversionKind.MemberToDerived : ConversionKind.MemberToBase;
        }

        return value is BoundMemberPointer constant && IsRelated((ClassSymbol)target.ClassType, GetMemberClass(constant.Member))
            ? new BoundMemberPointer(syntax, constant.Member, to)
            : new BoundConversion(syntax, kind, value, to, constantValue: value.ConstantValue);
    }

    private BoundExpression? CastMemberPointer(SyntaxNode syntax, CastKind kind, MemberPointerTypeSymbol target, BoundExpression value)
    {
        if (value.Type.Type is not MemberPointerTypeSymbol source)
            return null;

        bool isStatic = kind is CastKind.Static or CastKind.CStyle;
        bool isSameClass = ReferenceEquals(source.ClassType, target.ClassType);
        bool isSimilar = IsSimilar(source.MemberType, target.MemberType);
        if (isSameClass && isSimilar && (kind != CastKind.Static || IsQualificationConversion(source.MemberType, target.MemberType)))
            return ConvertMemberPointer(syntax, value, target);
        if (isStatic && (kind == CastKind.CStyle ? isSimilar : IsQualificationConversion(source.MemberType, target.MemberType))
            && source.ClassType is ClassSymbol from && target.ClassType is ClassSymbol to && IsRelated(from, to))
        {
            return ConvertMemberPointer(syntax, value, target);
        }

        return kind is CastKind.Reinterpret or CastKind.CStyle && source.IsFunctionPointer == target.IsFunctionPointer
            ? new BoundConversion(syntax, ConversionKind.Reinterpret, value, new QualifiedType(target), constantValue: value.ConstantValue)
            : null;
    }

    /// <summary>Gets the type two pointers to members have in common, or null when there is none</summary>
    private QualifiedType? MergeMemberPointers(MemberPointerTypeSymbol first, MemberPointerTypeSymbol second, Func<QualifiedType, QualifiedType, QualifiedType?> merge)
    {
        if (merge(first.MemberType, second.MemberType) is not QualifiedType member || first.ClassType is not ClassSymbol left || second.ClassType is not ClassSymbol right)
            return null;
        if (ReferenceEquals(left, right) || left.IsDerivedFrom(right))
            return _types.MemberPointerTo(left, member);
        return right.IsDerivedFrom(left) ? _types.MemberPointerTo(right, member) : null;
    }

    // Access

    private BoundExpression BindMemberPointerAccess(SyntaxNode syntax, SyntaxKind kind, BoundExpression left, BoundExpression right)
    {
        QualifiedType leftType = left.Type, rightType = right.Type;
        bool isArrow = kind == SyntaxKind.ArrowStarToken;
        BoundExpression pointer = ToRValue(ConvertClassOperand(right, static type => type is MemberPointerTypeSymbol));
        BoundExpression receiver = isArrow ? ToRValue(ConvertClassOperand(left, static type => type is PointerTypeSymbol)) : ToGLValue(left);
        if (pointer.HasErrors || receiver.HasErrors)
            return new BoundErrorExpression(syntax);

        if (isArrow && receiver.Type.Type is PointerTypeSymbol objectPointer)
            receiver = new BoundUnaryExpression(receiver.Syntax, UnaryOperatorKind.Dereference, receiver, objectPointer.PointeeType, ValueCategory.LValue);
        else if (isArrow)
            return Error(syntax, $"'->*' needs a pointer, not '{leftType}'.");
        if (pointer.Type.Type is not MemberPointerTypeSymbol type)
            return Error(syntax, $"'{GetPunctuator(kind)}' needs a pointer to a member, not '{rightType}'.");

        EnsureComplete(receiver.Type.Type);
        if (receiver.Type.Type is not ClassSymbol source || type.ClassType is not ClassSymbol @class || source.GetDistanceTo(@class) < 0)
            return Error(syntax, $"'{type}' does not point to a member of '{receiver.Type}'.");

        receiver = ConvertToBase(syntax, receiver, @class);
        if (type.MemberType.Type is FunctionTypeSymbol function)
        {
            bool canBind = function.ReferenceQualifier switch
            {
                ReferenceQualifier.LValue => receiver.IsLValue || function.Qualifiers == TypeQualifiers.Const,
                ReferenceQualifier.RValue => !receiver.IsLValue,
                _ => true,
            };
            return canBind && (receiver.Type.Qualifiers & ~function.Qualifiers) == 0
                ? new BoundMemberPointerAccess(syntax, receiver, pointer, type.MemberType, ValueCategory.PRValue)
                : Error(syntax, $"A function of type '{function}' cannot be called on an object of type '{receiver.Type}'.");
        }

        QualifiedType result = _types.Qualify(type.MemberType, receiver.Type.Qualifiers);
        if (pointer is not BoundMemberPointer constant || constant.Member is not FieldSymbol field || @class.GetDistanceTo(GetMemberClass(field)) < 0)
            return new BoundMemberPointerAccess(syntax, receiver, pointer, result, receiver.Category);

        BoundExpression access = MakeFieldAccess(syntax, receiver, field);
        return access.HasErrors || access.Type == result ? access : new BoundConversion(syntax, ConversionKind.Reinterpret, access, result, access.Category);
    }

    private BoundExpression BindMemberPointerCall(SyntaxNode syntax, BoundMemberPointerAccess callee, ImmutableArray<BoundExpression> arguments)
    {
        var type = (FunctionTypeSymbol)callee.Type.Type;
        if (ConvertPointerArguments(syntax, type, arguments) is not ImmutableArray<BoundExpression> converted)
            return new BoundErrorExpression(syntax);

        (QualifiedType result, ValueCategory category) = GetResult(type.ReturnType);
        var @class = (ClassSymbol)callee.Receiver.Type.Type;
        if (callee.Pointer is not BoundMemberPointer constant || constant.Member is not FunctionSymbol function || @class.GetDistanceTo(function.ContainingClass!) < 0)
            return new BoundCall(syntax, null, callee.Pointer, callee.Receiver, converted, false, result, category);

        bool isVirtual = function.IsVirtual && !function.IsFinal && !@class.IsFinal;
        return new BoundCall(syntax, function, null, ConvertToBase(syntax, callee.Receiver, function.ContainingClass!, isAccessChecked: false), converted, isVirtual, result, category);
    }
}
