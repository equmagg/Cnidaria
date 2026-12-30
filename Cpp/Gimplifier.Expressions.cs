using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;

namespace Cnidaria.Cpp;

internal sealed partial class Gimplifier
{
    // Places

    /// <summary>Evaluates a glvalue to the object or function it refers to</summary>
    private C.GimplePlace LowerPlace(BoundExpression expression)
    {
        switch (expression)
        {
            case BoundSymbolExpression name:
                return LowerSymbol(name);

            case BoundStringLiteral text:
                return CreateSymbolValue(GetStringLiteral(text));

            case BoundUnaryExpression unary when unary.Operator == UnaryOperatorKind.Dereference:
                return LowerDereference(unary);

            case BoundFieldAccess access:
                C.GimplePlace member = Member(LowerPlace(access.Receiver), access.Field);
                return access.Field.Type.Type is ReferenceTypeSymbol ? Dereference(Load(member), Translate(access.Type)) : member;

            case BoundMemberPointerAccess access:
                return LowerMemberPointerAccess(access);

            case BoundAssignmentExpression assignment:
                return LowerAssignment(assignment);

            case BoundIncrementExpression increment:
                return LowerIncrement(increment).Place;

            case BoundBinaryExpression comma when comma.Operator == BinaryOperatorKind.Comma:
                LowerEffect(comma.Left);
                return LowerPlace(comma.Right);

            case BoundConditionalExpression conditional:
                C.GimpleTemporaryValue address = CreateTemporary(PointerTo(Translate(conditional.Type)));
                LowerConditional(conditional, branch => Store(address, AddressOf(LowerPlace(branch), address.Type)));
                return Dereference(address, Translate(conditional.Type));

            case BoundTemporary temporary:
                return LowerTemporary(temporary);

            case BoundExceptionObject exception:
                return LowerExceptionObject(exception);

            case BoundCall call:
                return LowerCall(call, null)!;

            case BoundDefaultArgument argument:
                return LowerPlace(argument.Value!);

            case BoundDefaultMemberInitializer initializer:
                return LowerPlace(initializer.Value!);

            case BoundConversion conversion:
                return LowerPlaceConversion(conversion);

            case BoundDynamicCast cast:
                return Dereference(LowerDynamicCast(cast, PointerTo(Translate(cast.Type))), Translate(cast.Type));

            case BoundTypeInfo info:
                return LowerTypeInfo(info);

            default:
                throw new LoweringException($"An expression of the kind '{expression.Kind}' has no place.", expression.Syntax);
        }
    }

    private C.GimplePlace LowerSymbol(BoundSymbolExpression expression)
    {
        switch (expression.Symbol)
        {
            case FunctionSymbol function:
                return CreateSymbolValue(GetFunction(function));

            case VariableSymbol or ParameterSymbol:
                C.GimplePlace place = _state.Locals.TryGetValue(expression.Symbol, out C.GimplePlace? local) ? local : GetGlobal((VariableSymbol)expression.Symbol);
                return expression.Symbol.Type.Type is ReferenceTypeSymbol reference ? Dereference(Load(place), Translate(reference.ReferredType)) : place;

            default:
                throw new LoweringException($"'{expression.Symbol}' has no place.", expression.Syntax);
        }
    }

    private C.GimplePlace LowerDereference(BoundUnaryExpression expression)
    {
        C.QualifiedType type = Translate(expression.Type);
        if (expression.Type.Type.IsFunction)
            return Dereference(LowerValue(expression.Operand), type);

        if (expression.Operand is BoundBinaryExpression sum && sum.Operator == BinaryOperatorKind.PointerAdd)
        {
            C.GimpleValue container = sum.Left is BoundConversion decay && decay.Conversion == ConversionKind.ArrayToPointer && decay.Operand.IsGLValue
                ? LowerPlace(decay.Operand)
                : LowerValue(sum.Left);
            return Element(container, LowerValue(sum.Right), type);
        }

        return Dereference(LowerValue(expression.Operand), type);
    }

    private C.GimplePlace LowerPlaceConversion(BoundConversion conversion)
    {
        C.GimplePlace operand = LowerPlace(conversion.Operand);
        switch (conversion.Conversion)
        {
            case ConversionKind.DerivedToBase:
                return ConvertToBase(operand, (ClassSymbol)conversion.Operand.Type.Type, (ClassSymbol)conversion.Type.Type);

            case ConversionKind.BaseToDerived:
                var target = (ClassSymbol)conversion.Type.Type;
                long offset = FindBase(target, (ClassSymbol)conversion.Operand.Type.Type).Offset;
                C.QualifiedType pointer = PointerTo(Translate(conversion.Type));
                return Dereference(ConvertPointer(AddressOf(operand, BytePointerType), -offset, pointer, isNullChecked: false), Translate(conversion.Type));

            case ConversionKind.Reinterpret:
                return conversion.Type.Type.IsFunction || (operand as C.GimpleMemberAccessExpression)?.Field?.IsBitField == true ? operand : Reinterpret(operand, Translate(conversion.Type));

            default:
                throw new LoweringException($"The conversion '{conversion.Conversion}' does not give a place.", conversion.Syntax);
        }
    }

    private C.GimplePlace LowerTemporary(BoundTemporary temporary)
    {
        if (temporary.ExtendingVariable is VariableSymbol variable && !variable.IsAutomatic)
            return LowerStaticTemporary(temporary, variable);

        C.GimplePlace place = CreateObject(temporary.Type, "temporary");
        Initialize(place, temporary.Value);
        AddCleanup(place, temporary.Type.Type, isExtended: temporary.ExtendingVariable is not null);
        return place;
    }

    // Values

    /// <summary>Evaluates a scalar prvalue to a constant or a temporary</summary>
    private C.GimpleValue LowerValue(BoundExpression expression)
    {
        C.QualifiedType type = Translate(expression.Type.Unqualified);
        if (expression.Type.Type is MemberPointerTypeSymbol member && (expression.ConstantValue is not null || expression is BoundZeroInitialization))
            return LowerNullMember(member);
        if (expression.ConstantValue is ConstantValue constant)
            return CreateConstant(constant, type);

        switch (expression)
        {
            case BoundThis:
                return Convert(_state.This!, type);

            case BoundSymbolExpression symbol when symbol.Symbol is EnumConstantSymbol enumerator:
                return CreateInteger(enumerator.Value, type);

            case BoundZeroInitialization:
                return CreateZero(type);

            case BoundMemberPointer pointer:
                return LowerMemberPointer(pointer);

            case BoundUnaryExpression unary:
                return LowerUnary(unary, type);

            case BoundBinaryExpression binary:
                return LowerBinary(binary, type);

            case BoundIncrementExpression increment:
                return LowerIncrement(increment).Previous!;

            case BoundConversion conversion:
                return LowerConversion(conversion, type);

            case BoundDynamicCast cast:
                return LowerDynamicCast(cast, type);

            case BoundConditionalExpression conditional:
                C.GimplePlace result = CreateResult(type);
                LowerConditional(conditional, branch => Store(result, LowerValue(branch)));
                return result;

            case BoundCall call when call.Function?.IsConstantEvaluatedTest == true:
                return CreateZero(type);

            case BoundCall call:
                return LowerCall(call, null)!;

            case BoundDefaultArgument argument:
                return LowerValue(argument.Value!);

            case BoundDefaultMemberInitializer initializer:
                return LowerValue(initializer.Value!);

            case BoundNewExpression @new:
                return LowerNew(@new);

            default:
                throw new LoweringException($"An expression of the kind '{expression.Kind}' has no value.", expression.Syntax);
        }
    }

    /// <summary>Evaluates an expression for its side effects</summary>
    private void LowerEffect(BoundExpression expression)
    {
        switch (expression)
        {
            case BoundConversion conversion when conversion.Conversion == ConversionKind.ToVoid:
                LowerEffect(conversion.Operand);
                return;

            case BoundConditionalExpression conditional:
                LowerConditional(conditional, LowerEffect);
                return;

            case BoundBinaryExpression comma when comma.Operator == BinaryOperatorKind.Comma:
                LowerEffect(comma.Left);
                LowerEffect(comma.Right);
                return;

            case BoundIncrementExpression increment:
                LowerIncrement(increment);
                return;

            case BoundDeleteExpression delete:
                LowerDelete(delete);
                return;

            case BoundThrowExpression @throw:
                LowerThrow(@throw);
                return;

            case BoundCall call when call.Type.Type.IsVoid:
                LowerCall(call, null);
                return;
        }

        if (expression.IsGLValue)
        {
            C.GimplePlace place = LowerPlace(expression);
            if (expression.Type.IsVolatile && expression.Type.Type.IsScalar)
                Load(place);
        }
        else if (IsAggregate(expression.Type.Type))
        {
            C.GimplePlace place = CreateObject(expression.Type);
            Initialize(place, expression);
            AddCleanup(place, expression.Type.Type, isExtended: false);
        }
        else if (!expression.Type.Type.IsVoid)
        {
            LowerValue(expression);
        }
    }

    /// <summary>Reads a scalar object, without going through its address when the choice of object is conditional</summary>
    private C.GimpleValue LowerLoad(BoundExpression expression)
    {
        switch (expression)
        {
            case BoundConditionalExpression conditional:
                C.GimpleTemporaryValue result = CreateTemporary(Translate(conditional.Type));
                LowerConditional(conditional, branch => Store(result, LowerLoad(branch)));
                return result;

            case BoundBinaryExpression comma when comma.Operator == BinaryOperatorKind.Comma:
                LowerEffect(comma.Left);
                return LowerLoad(comma.Right);

            default:
                return Load(LowerPlace(expression));
        }
    }

    private void LowerConditional(BoundConditionalExpression expression, Action<BoundExpression> lowerBranch)
    {
        if (expression.Condition.ConstantValue is ConstantValue constant)
        {
            Lower(constant.IsZero ? expression.WhenFalse : expression.WhenTrue);
            return;
        }

        C.GimpleLabel whenTrue = CreateLabel("when_true"), whenFalse = CreateLabel("when_false"), end = CreateLabel("conditional_end");
        LowerBranch(expression.Condition, whenTrue, whenFalse);
        _state.ConditionalDepth++;
        StartBlock(whenTrue);
        Lower(expression.WhenTrue);
        Jump(end);
        StartBlock(whenFalse);
        Lower(expression.WhenFalse);
        _state.ConditionalDepth--;
        StartBlock(end);

        // A branch that throws has no value for the other one to share
        void Lower(BoundExpression branch)
        {
            if (branch is BoundThrowExpression)
                LowerEffect(branch);
            else
                lowerBranch(branch);
        }
    }

    private C.GimpleValue LowerUnary(BoundUnaryExpression expression, C.QualifiedType type)
    {
        switch (expression.Operator)
        {
            case UnaryOperatorKind.Plus:
                return LowerValue(expression.Operand);

            case UnaryOperatorKind.AddressOf:
                return AddressOf(LowerPlace(expression.Operand), type);

            case UnaryOperatorKind.Not:
                C.GimpleValue operand = LowerValue(expression.Operand);
                return EmitBinary(C.GimpleTreeCode.EqExpr, operand, CreateZero(operand.Type), type);

            default:
                return EmitUnary(expression.Operator == UnaryOperatorKind.Negate ? C.GimpleTreeCode.NegateExpr : C.GimpleTreeCode.BitNotExpr, LowerValue(expression.Operand), type);
        }
    }

    private C.GimpleValue LowerBinary(BoundBinaryExpression expression, C.QualifiedType type)
    {
        switch (expression.Operator)
        {
            case BinaryOperatorKind.Comma:
                LowerEffect(expression.Left);
                return LowerValue(expression.Right);

            case BinaryOperatorKind.LogicalAnd or BinaryOperatorKind.LogicalOr:
                C.GimpleTemporaryValue result = CreateTemporary(type);
                C.GimpleLabel whenTrue = CreateLabel("when_true"), whenFalse = CreateLabel("when_false"), end = CreateLabel("logical_end");
                LowerBranch(expression, whenTrue, whenFalse);
                StartBlock(whenTrue);
                Store(result, CreateInteger(1, type));
                Jump(end);
                StartBlock(whenFalse);
                Store(result, CreateInteger(0, type));
                StartBlock(end);
                return result;

            default:
                C.GimpleValue left = LowerValue(expression.Left);
                if (IsMemberFunctionPointer(expression.Left.Type.Type))
                {
                    C.GimpleValue isSame = CompareMemberFunctions(left, LowerValue(expression.Right));
                    return expression.Operator == BinaryOperatorKind.Equal ? isSame : EmitBinary(C.GimpleTreeCode.EqExpr, isSame, CreateZero(BoolType), type);
                }

                return EmitOperation(expression.Operator, left, LowerValue(expression.Right), type);
        }
    }

    private C.GimpleValue EmitOperation(BinaryOperatorKind @operator, C.GimpleValue left, C.GimpleValue right, C.QualifiedType type)
    {
        if (@operator == BinaryOperatorKind.PointerSubtract)
        {
            right = right is C.GimpleConstantValue constant && constant.Value is int or long
                ? CreateInteger(-System.Convert.ToInt64(constant.Value), DifferenceType)
                : EmitUnary(C.GimpleTreeCode.NegateExpr, Convert(right, DifferenceType), DifferenceType);
        }

        return EmitBinary(GetTreeCode(@operator, C.GimpleTypes.IsFloating(left.Type)), left, right, type);
    }

    private static C.GimpleTreeCode GetTreeCode(BinaryOperatorKind @operator, bool isFloating) => @operator switch
    {
        BinaryOperatorKind.Multiply => C.GimpleTreeCode.MultExpr,
        BinaryOperatorKind.Divide => isFloating ? C.GimpleTreeCode.RdivExpr : C.GimpleTreeCode.TruncDivExpr,
        BinaryOperatorKind.Remainder => C.GimpleTreeCode.TruncModExpr,
        BinaryOperatorKind.Add => C.GimpleTreeCode.PlusExpr,
        BinaryOperatorKind.Subtract => C.GimpleTreeCode.MinusExpr,
        BinaryOperatorKind.ShiftLeft => C.GimpleTreeCode.LshiftExpr,
        BinaryOperatorKind.ShiftRight => C.GimpleTreeCode.RshiftExpr,
        BinaryOperatorKind.And => C.GimpleTreeCode.BitAndExpr,
        BinaryOperatorKind.Xor => C.GimpleTreeCode.BitXorExpr,
        BinaryOperatorKind.Or => C.GimpleTreeCode.BitIorExpr,
        BinaryOperatorKind.Equal => C.GimpleTreeCode.EqExpr,
        BinaryOperatorKind.NotEqual => C.GimpleTreeCode.NeExpr,
        BinaryOperatorKind.Less => C.GimpleTreeCode.LtExpr,
        BinaryOperatorKind.LessOrEqual => C.GimpleTreeCode.LeExpr,
        BinaryOperatorKind.Greater => C.GimpleTreeCode.GtExpr,
        BinaryOperatorKind.GreaterOrEqual => C.GimpleTreeCode.GeExpr,
        BinaryOperatorKind.PointerAdd or BinaryOperatorKind.PointerSubtract => C.GimpleTreeCode.PointerPlusExpr,
        BinaryOperatorKind.PointerDifference => C.GimpleTreeCode.PointerDiffExpr,
        _ => throw new ArgumentOutOfRangeException(nameof(@operator)),
    };

    private C.GimplePlace LowerAssignment(BoundAssignmentExpression expression)
    {
        // The right side is evaluated first
        if (expression.Right is BoundArrayCopy copy)
        {
            C.GimplePlace array = LowerPlace(expression.Left);
            CopyArray(array, copy, isAssignment: true);
            return array;
        }

        C.GimpleValue right = LowerValue(expression.Right);
        C.GimplePlace target = LowerPlace(expression.Left);
        if (expression.Operator is BinaryOperatorKind @operator)
        {
            C.QualifiedType type = expression.ComputationType is QualifiedType computation ? Translate(computation.Unqualified) : WithoutQualifiers(Translate(expression.Left.Type));
            right = EmitOperation(@operator, Convert(Load(target), type), right, type);
        }

        Store(target, Convert(right, target.Type));
        return target;
    }

    private (C.GimplePlace Place, C.GimpleValue? Previous) LowerIncrement(BoundIncrementExpression expression)
    {
        C.GimplePlace place = LowerPlace(expression.Operand);
        C.GimpleValue previous = Load(place);
        C.QualifiedType type = WithoutQualifiers(previous.Type);
        C.GimpleValue updated = C.GimpleTypes.IsPointerLike(type)
            ? EmitBinary(C.GimpleTreeCode.PointerPlusExpr, previous, CreateInteger(expression.IsDecrement ? -1 : 1, DifferenceType), type)
            : EmitBinary(expression.IsDecrement ? C.GimpleTreeCode.MinusExpr : C.GimpleTreeCode.PlusExpr, previous, CreateOne(type), type);
        Store(place, updated);
        return (place, expression.IsPostfix ? previous : null);
    }

    private C.GimpleConstantValue CreateOne(C.QualifiedType type)
        => C.GimpleTypes.IsFloating(type) ? new C.GimpleConstantValue(1.0, type) : CreateInteger(1, type);

    private C.GimpleValue LowerConversion(BoundConversion expression, C.QualifiedType type)
    {
        BoundExpression operand = expression.Operand;
        switch (expression.Conversion)
        {
            case ConversionKind.LValueToRValue when IsMemberFunctionPointer(operand.Type.Type):
                C.GimplePlace copy = CreateLocal("value", type);
                Store(copy, LowerPlace(operand));
                return copy;

            case ConversionKind.LValueToRValue:
                return Convert(LowerLoad(operand), type);

            case ConversionKind.ArrayToPointer:
                C.GimplePlace array;
                if (operand.IsGLValue)
                    array = LowerPlace(operand);
                else
                    Initialize(array = CreateObject(operand.Type), operand);
                return AddressOf(array is C.GimpleIndirectExpression ? array : new C.GimpleElementAccessExpression(array, CreateInteger(0, IntType), ((C.ArrayType)array.Type.Type).ElementType), type);

            case ConversionKind.FunctionToPointer:
                return AddressOf(LowerPlace(operand), type);

            case ConversionKind.NullToPointer:
                LowerEffect(operand);
                return expression.Type.Type is MemberPointerTypeSymbol member ? LowerNullMember(member) : CreateZero(type);

            case ConversionKind.MemberToDerived or ConversionKind.MemberToBase:
                return ConvertMemberPointer(LowerValue(operand), (MemberPointerTypeSymbol)operand.Type.Type, (MemberPointerTypeSymbol)expression.Type.Type, expression.Conversion == ConversionKind.MemberToDerived);

            case ConversionKind.ToBool when operand.Type.Type is MemberPointerTypeSymbol pointer:
                return TestMemberPointer(LowerValue(operand), pointer);

            case ConversionKind.ToBool:
                C.GimpleValue tested = LowerValue(operand);
                return ReferenceEquals(tested.Type.Type, type.Type) ? tested : EmitBinary(C.GimpleTreeCode.NeExpr, tested, CreateZero(tested.Type), type);

            case ConversionKind.DerivedToBase or ConversionKind.BaseToDerived:
                var from = (ClassSymbol)((PointerTypeSymbol)operand.Type.Type).PointeeType.Type;
                var to = (ClassSymbol)((PointerTypeSymbol)expression.Type.Type).PointeeType.Type;
                bool isNullChecked = !IsNeverNull(operand);
                return expression.Conversion == ConversionKind.DerivedToBase
                    ? ConvertPointerToBase(LowerValue(operand), from, to, type, isNullChecked)
                    : ConvertPointer(LowerValue(operand), -FindBase(to, from).Offset, type, isNullChecked);

            default:
                return Convert(LowerValue(operand), type);
        }
    }

    private static bool IsNeverNull(BoundExpression pointer) => pointer is BoundThis || (pointer is BoundUnaryExpression unary && unary.Operator == UnaryOperatorKind.AddressOf);

    // Type information

    /// <summary>Gives the pointer or, for a reference, the address that the runtime finds an object of the wanted class at</summary>
    private C.GimpleValue LowerDynamicCast(BoundDynamicCast expression, C.QualifiedType type)
    {
        BoundExpression operand = expression.Operand;
        bool isReference = expression.IsGLValue;
        C.GimpleValue source = isReference ? AddressOf(LowerPlace(operand), VoidPointerType) : LowerValue(operand);
        var from = (ClassSymbol)(isReference ? operand.Type : ((PointerTypeSymbol)operand.Type.Type).PointeeType).Type;
        TypeSymbol to = (isReference ? expression.Type : ((PointerTypeSymbol)expression.Type.Type).PointeeType).Type;
        C.GimpleValue result = MovePointer(source, type, isNullChecked: !isReference && !IsNeverNull(operand), () => to is ClassSymbol target
            ? EmitRuntimeCall(
                GetRuntimeFunction("__dynamic_cast", VoidPointerType, VoidPointerType, VoidPointerType, VoidPointerType, DifferenceType),
                Convert(source, VoidPointerType),
                GetAddress(GetTypeInfo(from)),
                GetAddress(GetTypeInfo(target)),
                CreateInteger(GetCastHint(target, from), DifferenceType))!
            : AddTableEntry(Convert(source, BytePointerType), -2 * _target.PointerSize));
        if (isReference)
            CheckNotNull(result, "__cxa_bad_cast");
        return result;
    }

    // The distance back to the wanted class where that is the same in all its objects, or that there is no way back at all
    private static long GetCastHint(ClassSymbol derived, ClassSymbol @base)
    {
        const int Unknown = -1, NotDerived = -2;

        if (!derived.IsDerivedFrom(@base))
            return NotDerived;
        if (derived.CountSubobjects(@base) > 1)
            return Unknown;

        (ClassSymbol? virtualBase, long offset) = FindBase(derived, @base);
        for (ClassSymbol current = derived; !ReferenceEquals(current, @base);)
        {
            BaseClass next = current.FindNextBase(@base)!;
            if (next.Accessibility != Accessibility.Public)
                return Unknown;
            current = next.Type;
        }

        return virtualBase is null ? offset : Unknown;
    }

    private void CheckNotNull(C.GimpleValue pointer, string handler)
    {
        C.GimpleLabel missing = CreateLabel("missing"), found = CreateLabel("found");
        Emit(new C.GimpleCondStatement(C.GimpleTreeCode.NeExpr, pointer, CreateZero(pointer.Type), found, missing));
        StartBlock(missing);
        C.FunctionSymbol function = GetRuntimeFunction(handler, VoidType);
        EmitCall(CreateSymbolValue(function), function.FunctionType!, [], isNoReturn: true);
        StartBlock(found);
    }

    private C.GimplePlace LowerTypeInfo(BoundTypeInfo expression)
    {
        C.QualifiedType type = Translate(expression.Type);
        if (expression.Operand is not BoundExpression operand)
            return Reinterpret(CreateSymbolValue(GetTypeInfo(expression.OperandType)), type);

        C.GimpleValue address = AddressOf(LowerPlace(operand), PointerTo(PointerTo(PointerTo(type))));
        if (operand is BoundUnaryExpression unary && unary.Operator == UnaryOperatorKind.Dereference && !IsNeverNull(unary.Operand))
            CheckNotNull(address, "__cxa_bad_typeid");
        C.GimpleValue table = Load(Dereference(address, PointerTo(PointerTo(type))));
        return Dereference(Load(new C.GimpleElementAccessExpression(table, CreateInteger(-1, IntType), PointerTo(type))), type);
    }

    // Conditions

    /// <summary>Evaluates a condition as a full expression and gives the labels to start its two outcomes with</summary>
    private (C.GimpleLabel WhenTrue, C.GimpleLabel WhenFalse) LowerCondition(BoundExpression condition)
    {
        C.GimpleLabel whenTrue = CreateLabel("when_true"), whenFalse = CreateLabel("when_false");
        int depth = _state.Cleanups.Count;
        OpenFullExpression();
        LowerBranch(condition, whenTrue, whenFalse);
        if (_state.Cleanups.Count == depth)
            return (whenTrue, whenFalse);

        C.GimpleLabel cleanTrue = CreateLabel("when_true"), cleanFalse = CreateLabel("when_false");
        StartBlock(whenTrue);
        EmitCleanups(depth);
        Jump(cleanTrue);
        StartBlock(whenFalse);
        CloseCleanups(depth);
        Jump(cleanFalse);
        return (cleanTrue, cleanFalse);
    }

    private void LowerBranch(BoundExpression condition, C.GimpleLabel whenTrue, C.GimpleLabel whenFalse)
    {
        if (condition.ConstantValue is ConstantValue constant)
        {
            Jump(constant.IsZero ? whenFalse : whenTrue);
            return;
        }

        switch (condition)
        {
            case BoundUnaryExpression not when not.Operator == UnaryOperatorKind.Not:
                LowerBranch(not.Operand, whenFalse, whenTrue);
                return;

            case BoundBinaryExpression logical when logical.Operator is BinaryOperatorKind.LogicalAnd or BinaryOperatorKind.LogicalOr:
                C.GimpleLabel right = CreateLabel("logical_right");
                if (logical.Operator == BinaryOperatorKind.LogicalAnd)
                    LowerBranch(logical.Left, right, whenFalse);
                else
                    LowerBranch(logical.Left, whenTrue, right);
                StartBlock(right);
                _state.ConditionalDepth++;
                LowerBranch(logical.Right, whenTrue, whenFalse);
                _state.ConditionalDepth--;
                return;

            case BoundBinaryExpression comparison when comparison.Operator is >= BinaryOperatorKind.Equal and <= BinaryOperatorKind.GreaterOrEqual && !IsMemberFunctionPointer(comparison.Left.Type.Type):
                C.GimpleValue left = LowerValue(comparison.Left);
                Emit(new C.GimpleCondStatement(GetTreeCode(comparison.Operator, false), left, LowerValue(comparison.Right), whenTrue, whenFalse));
                return;

            default:
                C.GimpleValue value = LowerValue(condition is BoundConversion conversion && conversion.Conversion == ConversionKind.ToBool && conversion.Operand.Type.Type is not MemberPointerTypeSymbol ? conversion.Operand : condition);
                Emit(new C.GimpleCondStatement(C.GimpleTreeCode.NeExpr, value, CreateZero(value.Type), whenTrue, whenFalse));
                return;
        }
    }

    // Initialization

    /// <summary>Gives a new object or reference its first value</summary>
    private void InitializeObject(C.GimplePlace target, QualifiedType type, BoundExpression value)
    {
        if (type.Type is ReferenceTypeSymbol)
            Store(target, AddressOf(LowerPlace(value), WithoutQualifiers(target.Type)));
        else
            Initialize(target, value);
    }

    /// <summary>Evaluates a prvalue into the object it initializes</summary>
    private void Initialize(C.GimplePlace target, BoundExpression value)
    {
        if (!IsAggregate(value.Type.Type))
        {
            Store(target, Convert(LowerValue(value), target.Type));
            return;
        }

        // The only byte of an empty object can belong to something else
        bool isEmpty = value.Type.Type is ClassSymbol @class && @class.IsEmpty;
        switch (value)
        {
            case BoundConstruction construction:
                Construct(target, construction);
                break;

            case BoundZeroInitialization when isEmpty:
                break;

            case BoundZeroInitialization:
                ZeroObject(target, value.Type.Type);
                break;

            case BoundAggregate aggregate:
                InitializeAggregate(target, aggregate, isZeroed: false);
                break;

            case BoundStringLiteral text:
                Emit(C.GimpleAssignStatement.Single(target, CreateSymbolValue(GetStringLiteral(text))));
                break;

            case BoundArrayCopy copy:
                CopyArray(target, copy, isAssignment: false);
                break;

            case BoundConditionalExpression conditional:
                LowerConditional(conditional, branch => Initialize(target, branch));
                break;

            case BoundBinaryExpression comma when comma.Operator == BinaryOperatorKind.Comma:
                LowerEffect(comma.Left);
                Initialize(target, comma.Right);
                break;

            case BoundCall call:
                LowerCall(call, isEmpty ? CreateTemporary(WithoutQualifiers(target.Type)) : target);
                break;

            case BoundDefaultArgument argument:
                Initialize(target, argument.Value!);
                break;

            case BoundDefaultMemberInitializer initializer:
                Initialize(target, initializer.Value!);
                break;

            default:
                throw new LoweringException($"An expression of the kind '{value.Kind}' cannot initialize an object.", value.Syntax);
        }
    }

    private void Construct(C.GimplePlace target, BoundConstruction construction, C.GimpleValue? tables = null)
    {
        FunctionSymbol constructor = construction.Constructor;
        if (construction.IsZeroedFirst && !constructor.ContainingClass!.IsEmpty)
            ZeroObject(target, constructor.ContainingClass);
        if (constructor.IsTrivial)
        {
            if (constructor.SpecialMember != SpecialMember.DefaultConstructor)
                Copy(target, LowerPlace(construction.Arguments[0]), constructor.ContainingClass!, isAssignment: false);
            return;
        }

        C.GimpleValue receiver = GetReceiver(target, constructor);
        ImmutableArray<C.GimpleValue> arguments = LowerArguments(constructor.FunctionType, construction.Arguments);
        if (tables is null)
            EmitCall(constructor, [receiver, .. arguments]);
        else
            EmitCall(constructor, FunctionVariant.Base, [receiver, tables, .. arguments]);
    }

    // Clearing the whole object once is cheaper than storing the zeros one by one
    private void InitializeAggregate(C.GimplePlace target, BoundAggregate aggregate, bool isZeroed)
    {
        bool isEmpty = aggregate.Type.Type is ClassSymbol type && type.IsEmpty;
        if (!isZeroed && !isEmpty && (aggregate.Elements.Any(element => IsZero(element.Value)) || (aggregate.Filler is not null && IsZero(aggregate.Filler))))
        {
            Zero(target);
            isZeroed = true;
        }

        if (aggregate.Type.Type is ClassSymbol @class)
        {
            // Default member initializers refer to the object under construction
            C.GimpleValue? previous = _state.This;
            C.GimpleValue? receiver = null;
            var finished = new HashSet<Cleanup>();
            foreach (BoundAggregateElement element in aggregate.Elements)
            {
                if (isZeroed && IsZero(element.Value))
                    continue;

                if (element.Value is BoundDefaultMemberInitializer)
                    _state.This = receiver ??= AddressOf(target, PointerTo(GetClass(@class).Type));
                QualifiedType memberType = element.Member is FieldSymbol field ? field.Type : element.Value.Type;
                C.GimplePlace place = element.Member is ClassSymbol @base ? BaseMember(target, @class, @base) : Member(target, element.Member);
                InitializeElement(place, memberType, element.Value, isZeroed);
                _state.This = previous;
                if (NeedsDestruction(memberType.Type) && !@class.IsUnion)
                {
                    AddDestruction(place, memberType.Type, CleanupKind.Exception);
                    finished.Add(_state.Cleanups[^1]);
                }
            }

            _state.Cleanups.RemoveAll(finished.Contains);
            return;
        }

        var array = (ArrayTypeSymbol)aggregate.Type.Type;
        C.QualifiedType elementType = Translate(array.ElementType);
        PartialArray? partial = NeedsDestruction(array.ElementType.Type) ? OpenPartialArray(AddressOf(target, PointerTo(elementType)), array.ElementType.Type) : null;
        foreach (BoundAggregateElement element in aggregate.Elements)
        {
            if (!isZeroed || !IsZero(element.Value))
                InitializeElement(new C.GimpleElementAccessExpression(target, CreateInteger(element.Index, DifferenceType), elementType), array.ElementType, element.Value, isZeroed);
            Advance(partial, CreateInteger(element.Index + 1, SizeType));
        }

        if (aggregate.Filler is BoundExpression filler && !(isZeroed && IsZero(filler)))
        {
            C.GimpleValue start = AddressOf(target, PointerTo(elementType));
            FillElements(start, array.ElementType, aggregate, CreateInteger(array.Length ?? 0, SizeType), partial);
        }

        ClosePartialArray(partial);
    }

    // The elements an array has got so far, which are destroyed again when the next one throws
    private sealed record PartialArray(C.GimpleTemporaryValue Count, Cleanup Cleanup);

    private PartialArray OpenPartialArray(C.GimpleValue start, TypeSymbol element)
    {
        C.GimpleTemporaryValue count = CreateTemporary(SizeType);
        Store(count, CreateInteger(0, SizeType));
        var partial = new PartialArray(count, new Cleanup(CleanupKind.Exception, () => DestroyElements(start, count, element)));
        _state.Cleanups.Add(partial.Cleanup);
        return partial;
    }

    private void Advance(PartialArray? partial, C.GimpleValue count)
    {
        if (partial is not null)
            Store(partial.Count, count);
    }

    private void ClosePartialArray(PartialArray? partial)
    {
        if (partial is not null)
            _state.Cleanups.Remove(partial.Cleanup);
    }

    private void InitializeElement(C.GimplePlace place, QualifiedType type, BoundExpression value, bool isZeroed)
    {
        if (value is BoundAggregate nested)
            InitializeAggregate(place, nested, isZeroed);
        else
            InitializeObject(place, type, value);
    }

    /// <summary>Initializes the elements of an array that its list does not mention</summary>
    private void FillElements(C.GimpleValue start, QualifiedType type, BoundAggregate aggregate, C.GimpleValue count, PartialArray? partial)
    {
        long next = 0;
        foreach (BoundAggregateElement element in aggregate.Elements)
        {
            for (; next < element.Index; next++)
            {
                C.GimplePlace skipped = Element(start, CreateInteger(next, SizeType), Translate(type));
                LowerFullExpression(() => Initialize(skipped, aggregate.Filler!));
            }

            next = element.Index + 1;
        }

        if (count is C.GimpleConstantValue constant && System.Convert.ToInt64(constant.Value) <= next)
            return;
        ForEachElement(start, CreateInteger(next, SizeType), count, Translate(type), isReversed: false, (place, index) =>
        {
            Advance(partial, index);
            LowerFullExpression(() => Initialize(place, aggregate.Filler!));
        });
    }

    private bool IsZero(BoundExpression value)
        => (value is BoundZeroInitialization || (value.ConstantValue is ConstantValue constant && constant.IsZero && !(constant.IsFloating && double.IsNegative(constant.Floating))))
            && !HasMemberPointer(value.Type.Type);

    private void CopyArray(C.GimplePlace target, BoundArrayCopy copy, bool isAssignment)
    {
        C.GimplePlace source = LowerPlace(copy.Source);
        if (copy.ElementFunction is not FunctionSymbol function)
        {
            Emit(C.GimpleAssignStatement.Single(target, Reinterpret(source, WithoutQualifiers(target.Type))));
            return;
        }

        (QualifiedType element, long count) = Flatten((ArrayTypeSymbol)copy.Type.Type);
        C.QualifiedType type = GetClass((ClassSymbol)element.Type).Type;
        C.GimpleValue from = AddressOf(source, PointerTo(type)), to = AddressOf(target, PointerTo(type));
        PartialArray? partial = !isAssignment && NeedsDestruction(element.Type) ? OpenPartialArray(to, element.Type) : null;
        ForEachElement(to, CreateInteger(0, SizeType), CreateInteger(count, SizeType), type, isReversed: false, (place, index) =>
        {
            Advance(partial, index);
            EmitCall(function, GetReceiver(place, function), AddressOf(Element(from, index, type), Translate(function.FunctionType.ParameterTypes[0])));
        });
        ClosePartialArray(partial);
    }

    // Calls

    /// <summary>Lowers a call, whose result goes into the target if it is an object of a class</summary>
    private C.GimplePlace? LowerCall(BoundCall call, C.GimplePlace? target)
    {
        FunctionSymbol? function = call.Function;
        if (function is null)
            return LowerPointerCall(call, target);
        if (function.IsVectorIntrinsic)
            return EmitCall(function, [.. call.Arguments.Select((argument, index) => Convert(LowerValue(argument), Translate(function.FunctionType.ParameterTypes[index])))]);

        C.GimplePlace? receiver = null;
        ImmutableArray<C.GimpleValue> arguments;
        if (IsAssignmentOperator(function) && function.HasThis)
        {
            // The right side is evaluated first
            if (function.IsTrivial)
            {
                C.GimplePlace source = LowerPlace(call.Arguments[0]);
                receiver = LowerPlace(call.Receiver!);
                Copy(receiver, source, function.ContainingClass!, isAssignment: true);
                return receiver;
            }

            arguments = LowerArguments(function.FunctionType, call.Arguments);
            receiver = LowerPlace(call.Receiver!);
        }
        else
        {
            if (call.Receiver is not null)
                receiver = LowerPlace(call.Receiver);
            arguments = LowerArguments(function.FunctionType, call.Arguments, isReversed: IsAssignmentOperator(function));
        }

        if (function.IsDestructor && function.IsTrivial)
            return null;

        if (!function.HasThis)
            return FinishCall(function.FunctionType, target, arguments, final => EmitCall(function, final));

        arguments = arguments.Insert(0, GetReceiver(receiver!, function));
        return FinishCall(function.FunctionType, target, arguments, final => call.IsVirtual
            ? EmitVirtualCall(function, receiver!, isDeleting: false, final)
            : EmitCall(function, final));
    }

    private C.GimplePlace? LowerPointerCall(BoundCall call, C.GimplePlace? target)
    {
        BoundExpression callee = call.Callee!;
        if (callee.Type.Type is MemberPointerTypeSymbol)
            return LowerMemberPointerCall(call, target);

        var type = (FunctionTypeSymbol)((PointerTypeSymbol)callee.Type.Type).PointeeType.Type;
        C.FunctionType signature = GetSignature(type, null, []);
        C.GimpleValue code = callee is BoundConversion conversion && conversion.Conversion == ConversionKind.FunctionToPointer && conversion.Operand is BoundSymbolExpression symbol && symbol.Symbol is FunctionSymbol function
            ? CreateSymbolValue(GetFunction(function))
            : LowerValue(callee);
        return FinishCall(type, target, LowerArguments(type, call.Arguments), final => EmitCall(code, signature, final, isNothrow: type.IsNoexcept));
    }

    /// <summary>Emits a call and turns what it returns into the object, reference or value the expression stands for</summary>
    private C.GimplePlace? FinishCall(FunctionTypeSymbol type, C.GimplePlace? target, ImmutableArray<C.GimpleValue> arguments, Func<ImmutableArray<C.GimpleValue>, C.GimplePlace?> emit)
    {
        if (PassesByAddress(type.ReturnType.Type))
        {
            target ??= CreateObject(type.ReturnType);
            emit(arguments.Insert(0, AddressOf(target, PointerTo(WithoutQualifiers(Translate(type.ReturnType))))));
            return target;
        }

        C.GimplePlace? result = emit(arguments);
        if (type.ReturnType.Type is ReferenceTypeSymbol reference)
            return Dereference(result!, Translate(reference.ReferredType));
        if (target is not null && type.ReturnType.Type is ClassSymbol @class)
            Copy(target, result!, @class, isAssignment: !IsSameStorage(target.Type.Type, GetClass(@class).Type.Type));
        return target ?? result;
    }

    private static bool IsAssignmentOperator(FunctionSymbol function)
        => function.OperatorKind is SyntaxKind.EqualsToken or SyntaxKind.PlusEqualsToken or SyntaxKind.MinusEqualsToken or SyntaxKind.StarEqualsToken
            or SyntaxKind.SlashEqualsToken or SyntaxKind.PercentEqualsToken or SyntaxKind.AmpersandEqualsToken or SyntaxKind.PipeEqualsToken
            or SyntaxKind.HatEqualsToken or SyntaxKind.LessThanLessThanEqualsToken or SyntaxKind.GreaterThanGreaterThanEqualsToken;

    private ImmutableArray<C.GimpleValue> LowerArguments(FunctionTypeSymbol type, ImmutableArray<BoundExpression> arguments, bool isReversed = false)
    {
        var values = new C.GimpleValue[arguments.Length];
        for (int i = 0; i < arguments.Length; i++)
        {
            int index = isReversed ? arguments.Length - 1 - i : i;
            values[index] = LowerArgument(index < type.ParameterTypes.Length ? type.ParameterTypes[index] : arguments[index].Type.Unqualified, arguments[index]);
        }

        return [.. values];
    }

    private C.GimpleValue LowerArgument(QualifiedType type, BoundExpression argument)
    {
        if (type.Type is ReferenceTypeSymbol)
            return AddressOf(LowerPlace(argument), Translate(type));
        if (type.Type is not (ClassSymbol or VectorTypeSymbol))
            return Convert(LowerValue(argument), Translate(type.Unqualified));

        C.GimplePlace copy = CreateObject(type, "argument");
        Initialize(copy, argument);
        if (!PassesByAddress(type.Type))
            return copy;

        AddCleanup(copy, type.Type, isExtended: false);
        return AddressOf(copy, PointerTo(copy.Type));
    }

    // Allocation

    // An array whose elements need destruction, or whose memory is freed by size, stores its length in front
    private long GetCookieSize(TypeSymbol element, FunctionSymbol? deallocator)
        => NeedsDestruction(element) || deallocator?.TakesSize == true
            ? Math.Max(_facts.SizeOf(_facts.SizeType.Type), _facts.AlignOf(element))
            : 0;

    private static bool IsPlacementForm(FunctionSymbol allocator)
        => allocator.ContainingClass is null && allocator.Parameters is [_, ParameterSymbol place] && place.Type.Type is PointerTypeSymbol pointer && pointer.PointeeType.Type.IsVoid;

    private C.GimpleValue LowerNew(BoundNewExpression expression)
    {
        QualifiedType elementType = expression.AllocatedType;
        C.QualifiedType element = Translate(elementType.Unqualified);
        C.GimpleValue? count = expression.Count is null ? null : LowerValue(expression.Count);
        long cookie = count is null || IsPlacementForm(expression.Allocator) ? 0 : GetCookieSize(elementType.Type, expression.HasPlacement ? null : expression.Deallocator);
        C.GimpleValue size = count is null ? CreateInteger(_facts.SizeOf(elementType.Type), SizeType) : GetArraySize(count, _facts.SizeOf(elementType.Type), cookie);

        FunctionTypeSymbol type = expression.Allocator.FunctionType;
        ImmutableArray<C.GimpleValue> arguments = [size, .. expression.PlacementArguments.Select((argument, index) => LowerArgument(index + 1 < type.ParameterTypes.Length ? type.ParameterTypes[index + 1] : argument.Type.Unqualified, argument))];
        C.GimpleValue memory = EmitCall(expression.Allocator, arguments)!;
        C.QualifiedType resultType = PointerTo(element);

        // Only a function that promises not to throw reports failure by a null pointer
        C.GimpleTemporaryValue result = CreateTemporary(resultType);
        C.GimpleLabel? end = null;
        if (type.IsNoexcept && !IsPlacementForm(expression.Allocator))
        {
            C.GimpleLabel create = CreateLabel("allocated");
            end = CreateLabel("new_end");
            Store(result, CreateZero(resultType));
            Emit(new C.GimpleCondStatement(C.GimpleTreeCode.NeExpr, memory, CreateZero(memory.Type), create, end));
            StartBlock(create);
            _state.ConditionalDepth++;
        }

        Cleanup? release = null;
        if (expression.Initializer is not null && expression.Deallocator is FunctionSymbol deallocator && !IsPlacementForm(expression.Allocator))
        {
            C.GimpleValue allocated = memory;
            release = new Cleanup(CleanupKind.Exception, () =>
            {
                if (expression.HasPlacement)
                    EmitCall(deallocator, [Convert(allocated, GetFunction(deallocator).FunctionType!.Parameters[0].Type), .. arguments.Skip(1)]);
                else
                    Deallocate(deallocator, allocated, size, elementType.Type);
            });
            _state.Cleanups.Add(release);
        }

        if (cookie != 0)
        {
            memory = EmitBinary(C.GimpleTreeCode.PointerPlusExpr, Convert(memory, BytePointerType), CreateInteger(cookie, DifferenceType), BytePointerType);
            Store(new C.GimpleElementAccessExpression(Convert(memory, PointerTo(SizeType)), CreateInteger(-1, DifferenceType), SizeType), Convert(count!, SizeType));
        }

        Store(result, Convert(memory, resultType));
        if (expression.Initializer is BoundExpression initializer)
        {
            if (count is null)
                Initialize(Dereference(result, element), initializer);
            else
                InitializeAllocatedArray(result, elementType.Unqualified, count, initializer);
        }

        if (release is not null)
            _state.Cleanups.Remove(release);
        if (end is not null)
        {
            _state.ConditionalDepth--;
            StartBlock(end);
        }

        return result;
    }

    // A size that does not fit becomes one that no allocator can satisfy
    private C.GimpleValue GetArraySize(C.GimpleValue count, long size, long cookie)
    {
        UInt128 limit = (UInt128.One << _target.PointerSize * 8) - 1;
        UInt128 maximum = (limit - (UInt128)cookie) / (UInt128)size;
        if (count is C.GimpleConstantValue constant)
        {
            UInt128 value = _target.PointerSize == 8 ? unchecked((ulong)System.Convert.ToInt64(constant.Value)) : unchecked((uint)System.Convert.ToInt64(constant.Value));
            return CreateInteger((Int128)(value > maximum ? limit : value * (UInt128)size + (UInt128)cookie), SizeType);
        }

        C.GimpleTemporaryValue result = CreateTemporary(SizeType);
        C.GimpleLabel fits = CreateLabel("size_fits"), end = CreateLabel("size_end");
        Store(result, CreateInteger((Int128)limit, SizeType));
        Emit(new C.GimpleCondStatement(C.GimpleTreeCode.LeExpr, count, CreateInteger((Int128)maximum, SizeType), fits, end));
        StartBlock(fits);
        C.GimpleValue bytes = EmitBinary(C.GimpleTreeCode.MultExpr, count, CreateInteger(size, SizeType), SizeType);
        Store(result, cookie == 0 ? bytes : EmitBinary(C.GimpleTreeCode.PlusExpr, bytes, CreateInteger(cookie, SizeType), SizeType));
        StartBlock(end);
        return result;
    }

    private void InitializeAllocatedArray(C.GimpleValue start, QualifiedType type, C.GimpleValue count, BoundExpression initializer)
    {
        C.QualifiedType element = Translate(type);
        switch (initializer)
        {
            case BoundZeroInitialization:
                ForEachElement(start, CreateInteger(0, SizeType), count, element, isReversed: false, (place, _) => ZeroObject(place, type.Type));
                break;

            case BoundAggregate aggregate:
                PartialArray? partial = NeedsDestruction(type.Type) ? OpenPartialArray(start, type.Type) : null;
                foreach (BoundAggregateElement item in aggregate.Elements)
                {
                    InitializeObject(new C.GimpleElementAccessExpression(start, CreateInteger(item.Index, DifferenceType), element), type, item.Value);
                    Advance(partial, CreateInteger(item.Index + 1, SizeType));
                }

                if (aggregate.Filler is not null)
                    FillElements(start, type, aggregate, count, partial);
                ClosePartialArray(partial);
                break;

            case BoundStringLiteral text:
                C.QualifiedType array = WithoutQualifiers(Translate(text.Type));
                Emit(C.GimpleAssignStatement.Single(Dereference(start, array), CreateSymbolValue(GetStringLiteral(text))));
                break;

            default:
                throw new LoweringException($"An expression of the kind '{initializer.Kind}' cannot initialize an allocated array.", initializer.Syntax);
        }
    }

    private void LowerDelete(BoundDeleteExpression expression)
    {
        TypeSymbol type = ((PointerTypeSymbol)expression.Operand.Type.Type).PointeeType.Type;
        C.QualifiedType objectType = Translate(new QualifiedType(type));
        C.GimpleValue pointer = Convert(LowerValue(expression.Operand), PointerTo(objectType));
        C.GimpleLabel delete = CreateLabel("delete"), end = CreateLabel("deleted");
        Emit(new C.GimpleCondStatement(C.GimpleTreeCode.NeExpr, pointer, CreateZero(pointer.Type), delete, end));
        StartBlock(delete);
        if (expression.IsArray)
        {
            LowerArrayDelete(expression, pointer, type);
        }
        else if (expression.Destructor is FunctionSymbol destructor && destructor.IsVirtual)
        {
            C.GimplePlace place = Dereference(pointer, objectType);
            EmitVirtualCall(destructor, place, isDeleting: true, [GetReceiver(place, destructor)]);
        }
        else
        {
            int depth = _state.Cleanups.Count;
            _state.Cleanups.Add(new Cleanup(CleanupKind.Scope, () => Deallocate(expression.Deallocator, pointer, CreateInteger(_facts.SizeOf(type), SizeType), type)));
            if (expression.Destructor is not null)
                Destroy(Dereference(pointer, objectType), type);
            CloseCleanups(depth);
        }

        StartBlock(end);
    }

    private void LowerArrayDelete(BoundDeleteExpression expression, C.GimpleValue pointer, TypeSymbol type)
    {
        QualifiedType element = new(type);
        long nested = 1;
        if (type is ArrayTypeSymbol array)
            (element, nested) = Flatten(array);

        long cookie = GetCookieSize(type, expression.Deallocator);
        if (cookie == 0)
        {
            Deallocate(expression.Deallocator, pointer, CreateZero(SizeType), type);
            return;
        }

        C.GimpleValue count = Load(new C.GimpleElementAccessExpression(Convert(pointer, PointerTo(SizeType)), CreateInteger(-1, DifferenceType), SizeType));
        if (expression.Destructor is not null)
        {
            C.GimpleValue objects = nested == 1 ? count : EmitBinary(C.GimpleTreeCode.MultExpr, count, CreateInteger(nested, SizeType), SizeType);
            DestroyElements(Convert(pointer, PointerTo(Translate(element))), objects, element.Type);
        }

        C.GimpleValue size = EmitBinary(C.GimpleTreeCode.PlusExpr, EmitBinary(C.GimpleTreeCode.MultExpr, count, CreateInteger(_facts.SizeOf(type), SizeType), SizeType), CreateInteger(cookie, SizeType), SizeType);
        Deallocate(expression.Deallocator, EmitBinary(C.GimpleTreeCode.PointerPlusExpr, Convert(pointer, BytePointerType), CreateInteger(-cookie, DifferenceType), BytePointerType), size, type);
    }
}
