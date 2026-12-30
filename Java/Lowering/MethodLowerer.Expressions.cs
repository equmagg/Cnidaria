using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Cnidaria.Cs;

namespace Cnidaria.Java;

internal sealed partial class MethodLowerer
{
    ///<summary>Returns a value of the type that its Java type is erased to</summary>
    private Cs.BoundExpression LowerExpression(BoundExpression expression) => _factory.Coerce(LowerUnchecked(expression), Erase(expression.Type));

    ///<summary>Returns a value whose type can be a less specific one, because no type says what a type parameter stands for</summary>
    private Cs.BoundExpression LowerUnchecked(BoundExpression expression)
    {
        bool hasDiscardedReceiver = expression is BoundFieldExpression access && access.Field.IsStatic && access.ReceiverOpt is not null;
        if (expression.ConstantValueOpt.HasValue && !hasDiscardedReceiver)
            return _factory.Literal(expression.Type, expression.ConstantValueOpt.Value);

        switch (expression)
        {
            case BoundLiteralExpression:
                return _factory.Null();
            case BoundLocalExpression local:
                return ReadVariable(local.Local);
            case BoundParameterExpression parameter:
                return ReadVariable(parameter.Parameter);
            case BoundCapturedVariableExpression captured:
                return ReadVariable(captured.Variable);
            case BoundThisExpression instance:
                return GetInstance(instance.Definition);
            case BoundSuperExpression super:
                Cs.BoundExpression current = GetInstance(super.EnclosingOpt ?? _type);
                return _factory.Base((NamedTypeSymbol)current.Type, (NamedTypeSymbol)Erase(super.Type), super.EnclosingOpt is null ? null : current);
            case BoundLambdaExpression lambda:
                return LowerLambda(lambda);
            case BoundFieldExpression field:
                return LowerField(field);
            case BoundPropertyExpression property:
                return LowerProperty(property);
            case BoundArrayLengthExpression length:
                return _factory.ArrayLength(LowerExpression(length.Array));
            case BoundArrayAccessExpression element:
                return _factory.Element(LowerExpression(element.Array), LowerExpression(element.Index));
            case BoundCallExpression call:
                return LowerCall(call);
            case BoundObjectCreationExpression creation:
                return LowerCreation(creation);
            case BoundArrayCreationExpression array:
                return LowerArrayCreation(array);
            case BoundConversionExpression conversion:
                return LowerConversion(conversion);
            case BoundUnaryExpression unary:
                return LowerUnary(unary);
            case BoundBinaryExpression binary:
                return LowerBinary(binary);
            case BoundAssignmentExpression assignment:
                return LowerAssignment(assignment, isValueUsed: true);
            case BoundCompoundAssignmentExpression assignment:
                return LowerCompoundAssignment(assignment, isValueUsed: true);
            case BoundIncrementExpression increment:
                return LowerIncrement(increment, isValueUsed: true);
            case BoundInstanceOfExpression instanceOf:
                return LowerInstanceOf(instanceOf);
            case BoundConditionalExpression conditional:
                return _factory.Conditional(
                    Erase(conditional.Type), LowerExpression(conditional.Condition), LowerExpression(conditional.WhenTrue), LowerExpression(conditional.WhenFalse));
            case BoundSwitchExpression switchExpression:
                return LowerSwitchExpression(switchExpression);
            default:
                throw new InvalidOperationException($"Unexpected expression: {expression.GetType().Name}");
        }
    }

    private ImmutableArray<Cs.BoundExpression> LowerExpressions(ImmutableArray<BoundExpression> expressions) => [.. expressions.Select(LowerExpression)];

    private Cs.BoundExpression LowerField(BoundFieldExpression field)
    {
        if (!field.Field.IsStatic)
            return _factory.Field(LowerExpression(field.ReceiverOpt!), Erasure.GetField(field.Field));

        Cs.BoundExpression access = field.ConstantValueOpt.HasValue
            ? _factory.Literal(field.Type, field.ConstantValueOpt.Value)
            : _factory.Field(null, Erasure.GetField(field.Field));
        return field.ReceiverOpt is null ? access : _factory.Sequence([_factory.Evaluate(LowerUnchecked(field.ReceiverOpt))], access);
    }

    private Cs.BoundExpression LowerProperty(BoundPropertyExpression property)
    {
        var sideEffects = new List<Cs.BoundStatement>();
        Cs.BoundExpression? receiver = LowerPropertyReceiver(property, sideEffects);
        return _factory.Sequence([.. sideEffects], CallAccessor(receiver, property.GetterOpt!, LowerExpressions(property.Arguments)));
    }

    ///<returns>Null for a static property, whose receiver is only evaluated</returns>
    private Cs.BoundExpression? LowerPropertyReceiver(BoundPropertyExpression property, List<Cs.BoundStatement> sideEffects)
    {
        if (!property.Property.IsStatic)
            return LowerUnchecked(property.ReceiverOpt!);
        if (property.ReceiverOpt is not null)
            sideEffects.Add(_factory.Evaluate(LowerUnchecked(property.ReceiverOpt)));

        return null;
    }

    private Cs.BoundExpression CallAccessor(Cs.BoundExpression? receiver, MethodSymbol accessor, ImmutableArray<Cs.BoundExpression> arguments)
        => receiver is null ? _factory.CallWithConversions(null, Erasure.GetMethod(accessor), arguments) : CallInstanceMethod(receiver, Erasure.GetMethod(accessor), arguments);

    private Cs.BoundExpression LowerCall(BoundCallExpression call)
    {
        if (call.Method.IsConstructor)
            return LowerConstructorCall(call);

        ImmutableArray<Cs.BoundExpression> arguments = LowerExpressions(call.Arguments);
        if (call.Method.OriginalDefinition.ContainingSymbol == KnownTypes.Comparable)
            return LowerComparison(LowerUnchecked(call.ReceiverOpt!), arguments[0]);

        MethodSymbol method = Erasure.GetMethod(call.Method);
        if (call.ReceiverOpt is null)
            return _factory.CallWithConversions(null, method, arguments);

        Cs.BoundExpression receiver = LowerUnchecked(call.ReceiverOpt);
        if (receiver is Cs.BoundBaseExpression baseReceiver && method.ContainingSymbol == KnownTypes.Object && GetDefaultMethod(method) is string name)
            return _factory.CallRuntime(name, [Box(baseReceiver.InstanceOpt ?? This()), .. arguments.Select(Box)]);
        if (!method.IsStatic)
            return CallInstanceMethod(receiver, method, arguments);

        return KnownTypes.IsCompanionInstanceMethod(call.Method)
            ? _factory.CallWithConversions(null, method, arguments.Insert(0, receiver))
            : _factory.Sequence([_factory.Evaluate(receiver)], _factory.CallWithConversions(null, method, arguments));
    }

    // What Object does depends on the identity, which the system also sees in a value object
    private static string? GetDefaultMethod(MethodSymbol method) => method.MetadataName switch
    {
        nameof(ToString) => "GetDefaultText",
        nameof(Equals) => "AreSame",
        nameof(GetHashCode) => "GetIdentityHash",
        _ => null,
    };

    private Cs.BoundExpression CallInstanceMethod(Cs.BoundExpression receiver, MethodSymbol method, ImmutableArray<Cs.BoundExpression> arguments)
    {
        // A call through a type parameter looks the method up in whatever takes its place
        if (receiver.Type is not TypeParameterSymbol && receiver is not Cs.BoundBaseExpression && !Erasure.IsSubtype(receiver.Type, (TypeSymbol)method.ContainingSymbol!))
            receiver = _factory.Coerce(receiver, (TypeSymbol)method.ContainingSymbol!);

        return _factory.CallWithConversions(receiver, method, arguments);
    }

    private Cs.BoundExpression LowerComparison(Cs.BoundExpression left, Cs.BoundExpression right)
        => left.Type == right.Type && left.Type is TypeParameterSymbol
            ? _factory.CallGenericRuntime("Compare", [left.Type], left, right)
            : _factory.CallRuntime("Compare", Box(left), Box(right));

    private Cs.BoundExpression LowerCreation(BoundObjectCreationExpression creation)
    {
        MethodSymbol constructor = Erasure.GetMethod(creation.Constructor);
        ImmutableArray<Cs.BoundExpression> arguments = AddOuterValues(creation.Constructor, creation.OuterInstanceOpt, creation.Arguments);
        return _factory.New((NamedTypeSymbol)Erase(creation.Type), constructor, _factory.CoerceArguments(constructor, arguments));
    }

    // Arrays

    private Cs.BoundExpression LowerArrayCreation(BoundArrayCreationExpression creation)
    {
        TypeSymbol elementType = ((ArrayTypeSymbol)Erase(creation.Type)).ElementType;
        if (!creation.Elements.IsDefault)
            return _factory.NewArray(elementType, [.. creation.Elements.Select(e => _factory.Coerce(LowerExpression(e), elementType))]);
        if (creation.Sizes.Length == 1)
            return CreateArray((ArrayTypeSymbol)creation.Type, CheckSize(LowerExpression(creation.Sizes[0])));

        // All sizes are evaluated and checked before the first array exists
        var sideEffects = new List<Cs.BoundStatement>();
        ImmutableArray<Cs.BoundExpression> sizes = [.. creation.Sizes.Select(s => Capture(LowerExpression(s), sideEffects))];
        foreach (Cs.BoundExpression check in sizes.Select(CheckSize).OfType<Cs.BoundCallExpression>())
            sideEffects.Add(_factory.Evaluate(check));

        return _factory.Sequence([.. sideEffects], CreateNestedArray((ArrayTypeSymbol)creation.Type, sizes, 0));
    }

    // Java code can expect that an array of a type parameter has its bound as the element type
    private Cs.BoundExpression CreateArray(ArrayTypeSymbol type, Cs.BoundExpression size)
    {
        TypeSymbol elementType = ((ArrayTypeSymbol)Erase(type)).ElementType;
        if (elementType is not TypeParameterSymbol)
            return _factory.NewArray(elementType, size);

        return _factory.CallGenericRuntime("CreateArray", [elementType, GetErasedBound(type.ElementType)], size);
    }

    private TypeSymbol GetErasedBound(TypeSymbol type)
    {
        while (type is TypeParameterSymbol parameter)
            type = KnownTypes.Relations.GetUpperBounds(parameter)[0];

        return Erase(type);
    }

    private Cs.BoundExpression CheckSize(Cs.BoundExpression size)
        => size is Cs.BoundLiteralExpression literal && literal.Value is >= 0 ? size : _factory.CallRuntime("CheckArraySize", size);

    private Cs.BoundExpression CreateNestedArray(ArrayTypeSymbol type, ImmutableArray<Cs.BoundExpression> sizes, int dimension)
    {
        Cs.BoundExpression creation = CreateArray(type, sizes[dimension]);
        if (dimension == sizes.Length - 1)
            return creation;

        Cs.BoundExpression array = _factory.Local(NewLocal("array", Erase(type)));
        Cs.BoundExpression index = _factory.Local(NewLocal("index", KnownTypes.Int));
        LabelSymbol check = NewLabel("array_check");
        LabelSymbol end = NewLabel("array_end");
        ImmutableArray<Cs.BoundStatement> fill =
        [
            _factory.Evaluate(_factory.Assign(array, creation)),
            _factory.Evaluate(_factory.Assign(index, _factory.Int(0))),
            _factory.Label(check),
            _factory.GotoIf(_factory.Compare(BoundBinaryOperatorKind.LessThan, index, sizes[dimension]), end, jumpIfTrue: false),
            _factory.Evaluate(_factory.Assign(_factory.Element(array, index), CreateNestedArray((ArrayTypeSymbol)type.ElementType, sizes, dimension + 1))),
            _factory.Evaluate(_factory.Assign(index, _factory.Binary(BoundBinaryOperatorKind.Add, KnownTypes.Int, index, _factory.Int(1)))),
            _factory.Goto(check),
            _factory.Label(end),
        ];
        return _factory.Sequence(fill, array);
    }

    // Conversions

    private Cs.BoundExpression LowerConversion(BoundConversionExpression conversion)
    {
        BoundExpression operand = conversion.Operand;
        // The usual way to create an array of a type parameter works for primitive types as well
        if (operand is BoundArrayCreationExpression creation && creation.Elements.IsDefault && creation.Sizes.Length == 1 &&
            conversion.ConversionKind == ConversionKind.NarrowingReference && Erase(conversion.Type) is ArrayTypeSymbol array && array.ElementType is TypeParameterSymbol &&
            GetErasedBound(((ArrayTypeSymbol)conversion.Type).ElementType) == Erase(((ArrayTypeSymbol)creation.Type).ElementType))
        {
            return CreateArray((ArrayTypeSymbol)conversion.Type, CheckSize(LowerExpression(creation.Sizes[0])));
        }

        bool isUnchecked = conversion.ConversionKind is ConversionKind.Identity or ConversionKind.WideningReference or ConversionKind.NarrowingReference;
        return LowerConversion(isUnchecked ? LowerUnchecked(operand) : LowerExpression(operand), operand.Type, conversion.ConversionKind, conversion.Type);
    }

    private Cs.BoundExpression ApplyConversion(Cs.BoundExpression operand, TypeSymbol source, Conversion conversion, TypeSymbol target)
    {
        if (conversion.FirstKind != ConversionKind.None)
        {
            operand = LowerConversion(operand, source, conversion.FirstKind, conversion.IntermediateType!);
            source = conversion.IntermediateType!;
        }

        return LowerConversion(operand, source, conversion.Kind, target);
    }

    private Cs.BoundExpression LowerConversion(Cs.BoundExpression operand, TypeSymbol source, ConversionKind kind, TypeSymbol target)
    {
        switch (kind)
        {
            case ConversionKind.Identity:
                return operand;
            case ConversionKind.NullLiteral:
                return _factory.Coerce(_factory.Null(), Erase(target));
            case ConversionKind.WideningPrimitive or ConversionKind.NarrowingPrimitive or ConversionKind.ConstantNarrowing:
                return ConvertPrimitive(operand, source, target);
            case ConversionKind.Enumeration:
                return _factory.Convert(operand, target, Cs.ConversionKind.ExplicitNumeric);
            case ConversionKind.Boxing when TypeFacts.UnderlyingValueType(target) == source:
                return _factory.New((NamedTypeSymbol)target, BoundNodeFactory.FindMethod(((NamedTypeSymbol)target), ".ctor", source), [operand]);
            case ConversionKind.Boxing:
                return _factory.Coerce(operand, Erase(target));
            case ConversionKind.Unboxing:
                return _factory.CallGenericRuntime("Unbox", [target], _factory.Coerce(operand, KnownTypes.ToReference(target)));
            case ConversionKind.WideningReference:
                return operand;
            case ConversionKind.NarrowingReference:
                return CastReference(operand, target);
            default:
                throw new InvalidOperationException($"Unexpected conversion: {kind}");
        }
    }

    private Cs.BoundExpression CastReference(Cs.BoundExpression operand, TypeSymbol target)
    {
        if (target is IntersectionTypeSymbol intersection)
            return intersection.Types.Reverse().Aggregate(operand, CastReference);

        // The run-time type of a type parameter does not tell a reference from another one, so its bound is checked
        TypeSymbol erased = Erase(target);
        if (erased is TypeParameterSymbol && operand.Type != erased)
            operand = _factory.Coerce(operand, GetErasedBound(target));

        return _factory.Coerce(operand, erased);
    }

    // The small integral types are reached through int
    private Cs.BoundExpression ConvertPrimitive(Cs.BoundExpression operand, TypeSymbol source, TypeSymbol target)
    {
        if (!TypeFacts.IsIntegral(source) && TypeFacts.IsIntegral(target))
        {
            string method = target.SpecialType switch
            {
                SpecialType.System_Int64 => "ToInt64",
                SpecialType.System_UInt32 => "ToUInt32",
                SpecialType.System_UInt64 => "ToUInt64",
                _ => "ToInt32",
            };
            operand = _factory.CallRuntime(method, _factory.Convert(operand, KnownTypes.Double, Cs.ConversionKind.ImplicitNumeric));
        }

        return _factory.Convert(operand, target, Cs.ConversionKind.ExplicitNumeric);
    }

    // Operators

    private Cs.BoundExpression LowerUnary(BoundUnaryExpression unary)
    {
        Cs.BoundExpression operand = LowerExpression(unary.Operand);
        if (!TypeFacts.IsSystemEnum(unary.Type))
            return _factory.Unary(unary.OperatorKind, operand);

        // The conversion back drops the bits that a smaller underlying type does not have
        bool isLong = TypeFacts.IntegerBits(((NamedTypeSymbol)unary.Type).EnumUnderlyingType!) == 64;
        operand = _factory.Convert(operand, isLong ? KnownTypes.Long : KnownTypes.Int, Cs.ConversionKind.ExplicitNumeric);
        return _factory.Convert(_factory.Unary(unary.OperatorKind, operand), unary.Type, Cs.ConversionKind.ExplicitNumeric);
    }

    private Cs.BoundExpression LowerBinary(BoundBinaryExpression binary)
    {
        if (binary.OperatorKind == BoundBinaryOperatorKind.StringConcatenation)
        {
            var parts = new List<Cs.BoundExpression>();
            AddTextParts(binary, parts);
            return Concatenate(parts);
        }

        if (binary.OperatorKind is BoundBinaryOperatorKind.Equals or BoundBinaryOperatorKind.NotEquals &&
            (TypeFacts.IsReference(binary.Left.Type) || TypeFacts.IsReference(binary.Right.Type)))
        {
            Cs.BoundExpression comparison = LowerReferenceComparison(binary.Left, binary.Right);
            return binary.OperatorKind == BoundBinaryOperatorKind.Equals ? comparison : _factory.Not(comparison);
        }

        // Long chains of operators nest on the left, so the left operands are lowered in a loop
        var chain = new Stack<BoundBinaryExpression>();
        BoundExpression first = binary;
        while (first is BoundBinaryExpression node && !node.ConstantValueOpt.HasValue && (node == binary || IsPlainOperator(node)))
        {
            chain.Push(node);
            first = node.Left;
        }

        Cs.BoundExpression left = LowerExpression(first);
        while (chain.TryPop(out BoundBinaryExpression? node))
            left = CreateOperation(node.OperatorKind, node.Type, left, LowerExpression(node.Right));

        return left;
    }

    private static bool IsPlainOperator(BoundBinaryExpression binary)
        => binary.OperatorKind != BoundBinaryOperatorKind.StringConcatenation && !TypeFacts.IsReference(binary.Left.Type) && !TypeFacts.IsReference(binary.Right.Type);

    private Cs.BoundExpression CreateOperation(BoundBinaryOperatorKind kind, TypeSymbol type, Cs.BoundExpression left, Cs.BoundExpression right)
    {
        bool isDivision = kind is BoundBinaryOperatorKind.Divide or BoundBinaryOperatorKind.Modulo;
        if (!isDivision || type.SpecialType is not (SpecialType.System_Int32 or SpecialType.System_Int64) || IsSafeDivisor(right))
            return _factory.Binary(kind, type, left, right);

        return _factory.CallRuntime(kind == BoundBinaryOperatorKind.Divide ? "Divide" : "Remainder", left, right);
    }

    private static bool IsSafeDivisor(Cs.BoundExpression divisor) => divisor is Cs.BoundLiteralExpression literal && literal.Value switch
    {
        int value => value is not (0 or -1),
        long value => value is not (0 or -1),
        _ => false,
    };

    // Values without an identity are compared by what they hold, and a variable of an open type can refer to one
    private Cs.BoundExpression LowerReferenceComparison(BoundExpression left, BoundExpression right)
    {
        if (TypeFacts.IsNull(left.Type) || TypeFacts.IsNull(right.Type))
        {
            BoundExpression other = TypeFacts.IsNull(left.Type) ? right : left;
            return _factory.IsNull(LowerUnchecked(other));
        }

        bool canHoldValue = Erasure.CanHoldValue(Erase(left.Type)) && Erasure.CanHoldValue(Erase(right.Type));
        return CompareReferences(LowerUnchecked(left), LowerUnchecked(right), canHoldValue);
    }

    private Cs.BoundExpression CompareReferences(Cs.BoundExpression left, Cs.BoundExpression right, bool canHoldValue)
        => canHoldValue ? _factory.CallRuntime("AreSame", Box(left), Box(right)) : _factory.Compare(BoundBinaryOperatorKind.Equals, Box(left), Box(right));

    private Cs.BoundExpression Box(Cs.BoundExpression operand) => _factory.Coerce(operand, KnownTypes.Object);

    // Strings

    private void AddTextParts(BoundExpression expression, List<Cs.BoundExpression> parts)
    {
        var operands = new Stack<BoundExpression>();
        BoundExpression first = expression;
        while (first is BoundBinaryExpression binary && binary.OperatorKind == BoundBinaryOperatorKind.StringConcatenation && !binary.ConstantValueOpt.HasValue)
        {
            operands.Push(binary.Right);
            first = binary.Left;
        }

        AddTextPart(first, parts);
        foreach (BoundExpression operand in operands)
            AddTextPart(operand, parts);
    }

    private void AddTextPart(BoundExpression operand, List<Cs.BoundExpression> parts)
    {
        string? text = operand.ConstantValueOpt.HasValue ? ConstantFolder.ToText(operand.ConstantValueOpt.Value) : TypeFacts.IsNull(operand.Type) ? "null" : null;
        if (text is null)
            parts.Add(ToText(TypeFacts.IsString(operand.Type) ? LowerExpression(operand) : LowerUnchecked(operand)));
        else if (parts.Count != 0 && parts[^1] is Cs.BoundLiteralExpression literal)
            parts[^1] = _factory.Literal(KnownTypes.String, (string)literal.Value! + text);
        else
            parts.Add(_factory.Literal(KnownTypes.String, text));
    }

    private Cs.BoundExpression ToText(Cs.BoundExpression value)
    {
        if (!TypeFacts.IsPrimitive(value.Type))
            return _factory.CallRuntime("ToText", TypeFacts.IsString(value.Type) ? value : Box(value));

        return _factory.CallRuntime("ToText", value.Type == KnownTypes.Char ? value : WidenToInt(value));
    }

    private Cs.BoundExpression Concatenate(List<Cs.BoundExpression> parts)
    {
        if (parts.Count == 1)
            return parts[0];
        if (parts.Count > 4)
            return _factory.CallRuntime("Concat", _factory.NewArray(KnownTypes.String, [.. parts]));

        TypeSymbol[] types = [.. parts.Select(static p => p.Type)];
        return _factory.Call(null, BoundNodeFactory.FindMethod(KnownTypes.String, "Concat", types), [.. parts]);
    }

    // Assignments

    ///<summary>Holds the evaluated parts of a variable or a property, which can be read and written repeatedly</summary>
    ///<param name="Value">Reads the variable, and is the variable itself without a setter</param>
    ///<param name="Receiver">Only present for an instance property</param>
    private readonly record struct Target(Cs.BoundExpression Value, MethodSymbol? Setter = null, Cs.BoundExpression? Receiver = null, ImmutableArray<Cs.BoundExpression> Arguments = default);

    private Target LowerTarget(BoundExpression target, List<Cs.BoundStatement> sideEffects)
    {
        switch (target)
        {
            case BoundFieldExpression field when !field.Field.IsStatic:
                Cs.BoundExpression instance = _factory.Coerce(LowerReceiver(field.ReceiverOpt!, sideEffects), Erase(field.ReceiverOpt!.Type));
                return new Target(_factory.Field(instance, Erasure.GetField(field.Field)));
            case BoundFieldExpression field when field.ReceiverOpt is not null:
                sideEffects.Add(_factory.Evaluate(LowerUnchecked(field.ReceiverOpt)));
                return new Target(_factory.Field(null, Erasure.GetField(field.Field)));
            case BoundPropertyExpression property:
                Cs.BoundExpression? receiver = property.Property.IsStatic ? LowerPropertyReceiver(property, sideEffects) : LowerReceiver(property.ReceiverOpt!, sideEffects);
                ImmutableArray<Cs.BoundExpression> arguments = [.. property.Arguments.Select(a => Capture(LowerExpression(a), sideEffects))];
                return new Target(CallAccessor(receiver, property.GetterOpt!, arguments), property.SetterOpt, receiver, arguments);
            case BoundArrayAccessExpression element:
                Cs.BoundExpression array = Capture(LowerExpression(element.Array), sideEffects);
                return new Target(_factory.Element(array, Capture(LowerExpression(element.Index), sideEffects)));
            default:
                return new Target(LowerUnchecked(target));
        }
    }

    // A copy of a value would keep the change to itself, so the variable with the value is used in place
    private Cs.BoundExpression LowerReceiver(BoundExpression receiver, List<Cs.BoundStatement> sideEffects)
        => Erase(receiver.Type) is TypeSymbol type && (type.IsValueType || type is TypeParameterSymbol) &&
            receiver is BoundLocalExpression or BoundParameterExpression or BoundFieldExpression or BoundArrayAccessExpression
            ? LowerTarget(receiver, sideEffects).Value
            : Capture(LowerUnchecked(receiver), sideEffects);

    private Cs.BoundExpression Write(Target target, Cs.BoundExpression value, bool isValueUsed)
        => target.Setter is null
            ? _factory.Assign(target.Value, _factory.Coerce(value, target.Value.Type))
            : CallSetter(target.Receiver, target.Setter, target.Arguments, value, isValueUsed);

    // An assignment has the assigned value, which the getter does not have to return
    private Cs.BoundExpression CallSetter(
        Cs.BoundExpression? receiver, MethodSymbol setter, ImmutableArray<Cs.BoundExpression> arguments, Cs.BoundExpression value, bool isValueUsed)
    {
        if (!isValueUsed)
            return CallAccessor(receiver, setter, arguments.Add(value));

        Cs.BoundExpression result = _factory.Local(NewLocal("value", value.Type));
        return _factory.Sequence([_factory.Evaluate(CallAccessor(receiver, setter, arguments.Add(_factory.Assign(result, value))))], result);
    }

    private Cs.BoundExpression LowerAssignment(BoundAssignmentExpression assignment, bool isValueUsed)
    {
        if (assignment.Target is not BoundPropertyExpression property)
        {
            Cs.BoundExpression target = LowerUnchecked(assignment.Target);
            return _factory.Assign(target, _factory.Coerce(LowerExpression(assignment.Value), target.Type));
        }

        var sideEffects = new List<Cs.BoundStatement>();
        Cs.BoundExpression? receiver = LowerPropertyReceiver(property, sideEffects);
        return _factory.Sequence([.. sideEffects], CallSetter(receiver, property.SetterOpt!, LowerExpressions(property.Arguments), LowerExpression(assignment.Value), isValueUsed));
    }

    private Cs.BoundExpression LowerCompoundAssignment(BoundCompoundAssignmentExpression assignment, bool isValueUsed)
    {
        var sideEffects = new List<Cs.BoundStatement>();
        Target target = LowerTarget(assignment.Target, sideEffects);
        Cs.BoundExpression result;
        if (assignment.OperatorKind == BoundBinaryOperatorKind.StringConcatenation)
        {
            var parts = new List<Cs.BoundExpression> { ToText(target.Value) };
            AddTextPart(assignment.Value, parts);
            result = Concatenate(parts);
        }
        else
        {
            TypeSymbol operandType = assignment.OperatorMethodOpt?.Parameters[0].Type ?? assignment.OperationType;
            Cs.BoundExpression oldValue = ApplyConversion(_factory.Coerce(target.Value, Erase(assignment.Target.Type)), assignment.Target.Type, assignment.OperandConversion, operandType);
            Cs.BoundExpression value = LowerExpression(assignment.Value);
            result = assignment.OperatorMethodOpt is null
                ? CreateOperation(assignment.OperatorKind, assignment.OperationType, oldValue, value)
                : _factory.CallWithConversions(null, Erasure.GetMethod(assignment.OperatorMethodOpt), [oldValue, value]);
        }

        result = ApplyConversion(result, assignment.OperationType, assignment.ResultConversion, assignment.Target.Type);
        return _factory.Sequence([.. sideEffects], Write(target, result, isValueUsed));
    }

    private Cs.BoundExpression LowerIncrement(BoundIncrementExpression increment, bool isValueUsed)
    {
        var sideEffects = new List<Cs.BoundStatement>();
        Target target = LowerTarget(increment.Target, sideEffects);
        Cs.BoundExpression oldValue = target.Value;
        bool needsOldValue = isValueUsed && !increment.IsPrefix;
        if (needsOldValue)
            oldValue = Capture(oldValue, sideEffects);

        TypeSymbol operandType = increment.OperatorMethodOpt?.Parameters[0].Type ?? increment.OperationType;
        Cs.BoundExpression operand = ApplyConversion(_factory.Coerce(oldValue, Erase(increment.Target.Type)), increment.Target.Type, increment.OperandConversion, operandType);
        Cs.BoundExpression result = increment.OperatorMethodOpt is null
            ? AddOne(operand, increment)
            : _factory.CallWithConversions(null, Erasure.GetMethod(increment.OperatorMethodOpt), [operand]);
        result = ApplyConversion(result, increment.OperationType, increment.ResultConversion, increment.Target.Type);
        Cs.BoundExpression assignment = Write(target, result, isValueUsed && !needsOldValue);
        if (!needsOldValue)
            return _factory.Sequence([.. sideEffects], assignment);

        sideEffects.Add(_factory.Evaluate(assignment));
        return _factory.Sequence([.. sideEffects], oldValue);
    }

    private Cs.BoundExpression AddOne(Cs.BoundExpression operand, BoundIncrementExpression increment)
    {
        object one = increment.OperationType.SpecialType switch
        {
            SpecialType.System_UInt32 => (object)1u,
            SpecialType.System_Int64 => 1L,
            SpecialType.System_UInt64 => 1UL,
            SpecialType.System_Single => 1f,
            SpecialType.System_Double => 1.0,
            _ => 1,
        };
        return _factory.Binary(
            increment.IsIncrement ? BoundBinaryOperatorKind.Add : BoundBinaryOperatorKind.Subtract, increment.OperationType, operand, _factory.Literal(increment.OperationType, one));
    }
}
