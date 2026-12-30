using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Cnidaria.Cs;

namespace Cnidaria.Java;

internal sealed partial class LocalScopeBinder
{
    // Promotion

    ///<summary>Returns the type of an operand after unary promotion, or null when it is not numeric</summary>
    private TypeSymbol? GetPromotedType(TypeSymbol type)
    {
        if (KnownTypes.Unbox(type) is not TypeSymbol primitive || !TypeFacts.IsNumeric(primitive))
            return null;

        return TypeFacts.IntegerBits(primitive) is 8 or 16 ? KnownTypes.Int : primitive;
    }

    ///<summary>Returns the type that both operands are converted to, or null when there is none</summary>
    ///<remarks>
    ///A signed operand meets an unsigned one in a type that holds both, unless a constant shows that the unsigned type is enough.
    ///No type holds both long and unsigned long
    ///</remarks>
    private TypeSymbol? GetPromotedType(BoundExpression left, BoundExpression right)
    {
        if (GetPromotedType(left.Type) is not TypeSymbol leftType || GetPromotedType(right.Type) is not TypeSymbol rightType)
            return null;
        if (leftType == KnownTypes.Double || rightType == KnownTypes.Double)
            return KnownTypes.Double;
        if (leftType == KnownTypes.Float || rightType == KnownTypes.Float)
            return KnownTypes.Float;
        if (leftType == rightType)
            return leftType;

        if (leftType == KnownTypes.UnsignedLong)
            return MeetUnsignedLong(left, right);
        if (rightType == KnownTypes.UnsignedLong)
            return MeetUnsignedLong(right, left);
        if (leftType == KnownTypes.Long || rightType == KnownTypes.Long)
            return KnownTypes.Long;

        BoundExpression signed = leftType == KnownTypes.Int ? left : right;
        return IsNeverNegative(signed) ? KnownTypes.UnsignedInt : KnownTypes.Long;

        TypeSymbol? MeetUnsignedLong(BoundExpression unsignedLong, BoundExpression other)
        {
            if (IsNeverNegative(other))
                return KnownTypes.UnsignedLong;

            return unsignedLong.ConstantValueOpt.HasValue && ConstantFolder.IsInRange(unsignedLong.ConstantValueOpt.Value, KnownTypes.Long) ? KnownTypes.Long : null;
        }
    }

    private static bool IsNeverNegative(BoundExpression operand)
    {
        if (KnownTypes.Unbox(operand.Type) is TypeSymbol primitive && TypeFacts.IsUnsigned(primitive))
            return true;

        return operand.ConstantValueOpt.HasValue && operand.ConstantValueOpt.Value switch
        {
            sbyte value => value >= 0,
            short value => value >= 0,
            int value => value >= 0,
            long value => value >= 0,
            _ => false,
        };
    }

    ///<summary>Converts an operand to the type of the operation, after that type was found to hold its value</summary>
    private BoundExpression ConvertOperand(BoundExpression operand, TypeSymbol type)
    {
        Conversion conversion = Conversions.Classify(operand.Type, type, allowBoxing: true);
        return ApplyConversion(operand, conversion.Exists ? conversion : new Conversion(ConversionKind.ConstantNarrowing), type, isExplicit: false);
    }

    // Unary operators

    private BoundExpression BindUnary(PrefixUnaryExpressionSyntax syntax)
    {
        BoundExpression operand = BindValue(syntax.Operand);
        if (syntax.Kind == SyntaxKind.LogicalNotExpression)
            SetPatternScope(syntax, GetPatternScope(syntax.Operand).Negate());
        if (operand.HasErrors)
            return Bad(syntax);

        BoundUnaryOperatorKind operatorKind = syntax.Kind switch
        {
            SyntaxKind.UnaryPlusExpression => BoundUnaryOperatorKind.UnaryPlus,
            SyntaxKind.UnaryMinusExpression => BoundUnaryOperatorKind.UnaryMinus,
            SyntaxKind.BitwiseNotExpression => BoundUnaryOperatorKind.BitwiseNot,
            _ => BoundUnaryOperatorKind.LogicalNot,
        };
        TypeSymbol? type;
        if (operatorKind == BoundUnaryOperatorKind.LogicalNot)
            type = KnownTypes.Unbox(operand.Type) == KnownTypes.Boolean ? KnownTypes.Boolean : null;
        else
        {
            type = operatorKind == BoundUnaryOperatorKind.BitwiseNot && TypeFacts.IsSystemEnum(operand.Type) ? operand.Type : GetPromotedType(operand.Type);
            if (operatorKind == BoundUnaryOperatorKind.BitwiseNot && type is not null && !TypeFacts.IsIntegral(type) && !TypeFacts.IsSystemEnum(type))
                type = null;
            // The negative of an unsigned int needs a long, and nothing is left for an unsigned long
            else if (operatorKind == BoundUnaryOperatorKind.UnaryMinus && type is not null && TypeFacts.IsUnsigned(type))
                type = type == KnownTypes.UnsignedInt ? KnownTypes.Long : null;
        }

        if (type is null)
        {
            if (SelectOperator(GetOperatorName(operatorKind), [operand]) is MethodSymbol method)
                return CreateCall(syntax, receiver: null, method, [operand], isExpanded: false);

            Report("CNJ_OPER001", $"The operator '{syntax.OperatorToken.GetText(File.SyntaxTree.Text)}' cannot be applied to '{TypeFacts.Display(operand.Type)}'.", syntax.OperatorToken.Span);
            return Bad(syntax);
        }

        operand = ConvertOperand(operand, type);
        return new BoundUnaryExpression(syntax, operatorKind, operand, type, ConstantFolder.Unary(operatorKind, operand.ConstantValueOpt));
    }

    private BoundExpression BindIncrement(ExpressionSyntax syntax, ExpressionSyntax operand, SyntaxToken operatorToken, bool isPrefix)
    {
        BoundExpression target = BindTarget(operand, isSimpleAssignment: false);
        if (target.HasErrors)
            return Bad(syntax);
        if (GetPromotedType(target.Type) is not TypeSymbol operationType)
        {
            bool isIncrement = operatorToken.Kind == SyntaxKind.PlusPlusToken;
            if (SelectOperator(isIncrement ? "op_Increment" : "op_Decrement", [target]) is MethodSymbol method && Conversions.IsSubtype(method.ReturnType, target.Type))
            {
                return new BoundIncrementExpression(
                    syntax, target, isIncrement, isPrefix, method.ReturnType,
                    Conversions.Classify(target.Type, method.Parameters[0].Type, allowBoxing: true), Conversions.Classify(method.ReturnType, target.Type, allowBoxing: true), method);
            }

            Report("CNJ_OPER001", $"The operator '{operatorToken.GetText(File.SyntaxTree.Text)}' cannot be applied to '{TypeFacts.Display(target.Type)}'.", operatorToken.Span);
            return Bad(syntax);
        }

        // A small wrapper goes through its own primitive type, no cast leads from int to it
        TypeSymbol primitive = KnownTypes.Unbox(target.Type)!;
        Conversion resultConversion = Conversions.ClassifyCast(operationType, target.Type);
        if (!resultConversion.Exists)
            resultConversion = new Conversion(ConversionKind.Boxing, ConversionKind.NarrowingPrimitive, primitive);

        return new BoundIncrementExpression(
            syntax, target, operatorToken.Kind == SyntaxKind.PlusPlusToken, isPrefix, operationType,
            Conversions.Classify(target.Type, operationType, allowBoxing: true), resultConversion);
    }

    // Binary operators

    // Long chains of operators nest on the left, so the left operands are bound in a loop
    private BoundExpression BindBinary(BinaryExpressionSyntax syntax)
    {
        Stack<BinaryExpressionSyntax> chain = new();
        ExpressionSyntax first = syntax;
        while (first is BinaryExpressionSyntax binary)
        {
            chain.Push(binary);
            first = binary.Left;
        }

        BoundExpression left = BindValue(first);
        PatternScope scope = GetPatternScope(first);
        while (chain.TryPop(out BinaryExpressionSyntax? node))
        {
            // The right operand is evaluated only for one value of the left one
            bool isAnd = node.Kind == SyntaxKind.LogicalAndExpression;
            bool isOr = node.Kind == SyntaxKind.LogicalOrExpression;
            BoundExpression right = BindValue(node.Right, isAnd ? scope.WhenTrue : isOr ? scope.WhenFalse : []);
            scope = isAnd || isOr ? CombineScopes(scope, GetPatternScope(node.Right), isAnd, node.OperatorToken.Span) : PatternScope.Empty;
            left = Record(node, BindBinaryOperator(node, GetOperatorKind(node.Kind), left, right, node.OperatorToken));
        }

        SetPatternScope(syntax, scope);
        return left;
    }

    private static BoundBinaryOperatorKind GetOperatorKind(SyntaxKind kind) => kind switch
    {
        SyntaxKind.MultiplyExpression or SyntaxKind.MultiplyAssignmentExpression => BoundBinaryOperatorKind.Multiply,
        SyntaxKind.DivideExpression or SyntaxKind.DivideAssignmentExpression => BoundBinaryOperatorKind.Divide,
        SyntaxKind.ModuloExpression or SyntaxKind.ModuloAssignmentExpression => BoundBinaryOperatorKind.Modulo,
        SyntaxKind.AddExpression or SyntaxKind.AddAssignmentExpression => BoundBinaryOperatorKind.Add,
        SyntaxKind.SubtractExpression or SyntaxKind.SubtractAssignmentExpression => BoundBinaryOperatorKind.Subtract,
        SyntaxKind.LeftShiftExpression or SyntaxKind.LeftShiftAssignmentExpression => BoundBinaryOperatorKind.LeftShift,
        SyntaxKind.RightShiftExpression or SyntaxKind.RightShiftAssignmentExpression => BoundBinaryOperatorKind.RightShift,
        SyntaxKind.UnsignedRightShiftExpression or SyntaxKind.UnsignedRightShiftAssignmentExpression => BoundBinaryOperatorKind.UnsignedRightShift,
        SyntaxKind.BitwiseAndExpression or SyntaxKind.AndAssignmentExpression => BoundBinaryOperatorKind.BitwiseAnd,
        SyntaxKind.ExclusiveOrExpression or SyntaxKind.ExclusiveOrAssignmentExpression => BoundBinaryOperatorKind.ExclusiveOr,
        SyntaxKind.BitwiseOrExpression or SyntaxKind.OrAssignmentExpression => BoundBinaryOperatorKind.BitwiseOr,
        SyntaxKind.LessThanExpression => BoundBinaryOperatorKind.LessThan,
        SyntaxKind.LessThanOrEqualExpression => BoundBinaryOperatorKind.LessThanOrEqual,
        SyntaxKind.GreaterThanExpression => BoundBinaryOperatorKind.GreaterThan,
        SyntaxKind.GreaterThanOrEqualExpression => BoundBinaryOperatorKind.GreaterThanOrEqual,
        SyntaxKind.EqualsExpression => BoundBinaryOperatorKind.Equals,
        SyntaxKind.NotEqualsExpression => BoundBinaryOperatorKind.NotEquals,
        SyntaxKind.LogicalAndExpression => BoundBinaryOperatorKind.LogicalAnd,
        SyntaxKind.LogicalOrExpression => BoundBinaryOperatorKind.LogicalOr,
        _ => throw new InvalidOperationException($"Unexpected operator: {kind}"),
    };

    private static bool IsShift(BoundBinaryOperatorKind kind)
        => kind is BoundBinaryOperatorKind.LeftShift or BoundBinaryOperatorKind.RightShift or BoundBinaryOperatorKind.UnsignedRightShift;

    private BoundExpression BindBinaryOperator(
        SyntaxNode syntax, BoundBinaryOperatorKind kind, BoundExpression left, BoundExpression right, SyntaxToken operatorToken)
    {
        if (left.HasErrors || right.HasErrors)
            return Bad(syntax);

        if (kind == BoundBinaryOperatorKind.Add && (TypeFacts.IsString(left.Type) || TypeFacts.IsString(right.Type)))
        {
            const BoundBinaryOperatorKind Concatenation = BoundBinaryOperatorKind.StringConcatenation;
            Optional<object> text = ConstantFolder.Binary(Concatenation, left.ConstantValueOpt, right.ConstantValueOpt);
            return new BoundBinaryExpression(syntax, Concatenation, left, right, KnownTypes.String, text);
        }

        left = ConvertZero(left, right.Type);
        right = ConvertZero(right, left.Type);
        // Nothing but a reference comparison finds out whether a value is null
        bool isEquality = kind is BoundBinaryOperatorKind.Equals or BoundBinaryOperatorKind.NotEquals;
        if (isEquality && !TypeFacts.IsNull(left.Type) && !TypeFacts.IsNull(right.Type) && SelectOperator(GetOperatorName(kind), [left, right]) is MethodSymbol equality)
            return CreateCall(syntax, receiver: null, equality, [left, right], isExpanded: false);
        if (isEquality && IsReferenceComparison(left, right))
        {
            // The operands keep their types, two wrappers of the same type are compared by value
            Optional<object> result = ConstantFolder.Binary(kind, left.ConstantValueOpt, right.ConstantValueOpt);
            return new BoundBinaryExpression(syntax, kind, left, right, KnownTypes.Boolean, result);
        }

        TypeSymbol? operationType = GetOperationType(kind, left, right);
        if (operationType is null)
        {
            if (SelectOperator(GetOperatorName(kind), [left, right]) is MethodSymbol method)
                return CreateCall(syntax, receiver: null, method, [left, right], isExpanded: false);

            ReportBadOperands(left.Type, right.Type, operatorToken);
            return Bad(syntax);
        }

        left = ConvertOperand(left, operationType);
        right = IsShift(kind) ? ConvertDistance(right) : ConvertOperand(right, operationType);
        TypeSymbol type = IsComparison(kind) ? KnownTypes.Boolean : operationType;
        return new BoundBinaryExpression(syntax, kind, left, right, type, ConstantFolder.Binary(kind, left.ConstantValueOpt, right.ConstantValueOpt));
    }

    // C# compares flags with a plain zero
    private static BoundExpression ConvertZero(BoundExpression operand, TypeSymbol type)
        => TypeFacts.IsSystemEnum(type) && operand.ConstantValueOpt.HasValue && operand.ConstantValueOpt.Value is 0
            ? new BoundConversionExpression(operand.Syntax, operand, ConversionKind.Enumeration, type, isExplicit: false, constantValue: default)
            : operand;

    private void ReportBadOperands(TypeSymbol left, TypeSymbol right, SyntaxToken operatorToken)
        => Report("CNJ_OPER001",
            $"The operator '{operatorToken.GetText(File.SyntaxTree.Text)}' cannot be applied to '{TypeFacts.Display(left)}' and '{TypeFacts.Display(right)}'.", operatorToken.Span);

    private static bool IsComparison(BoundBinaryOperatorKind kind) => kind is
        BoundBinaryOperatorKind.Equals or BoundBinaryOperatorKind.NotEquals or BoundBinaryOperatorKind.LessThan or
        BoundBinaryOperatorKind.LessThanOrEqual or BoundBinaryOperatorKind.GreaterThan or BoundBinaryOperatorKind.GreaterThanOrEqual;

    // One primitive operand makes it a comparison of values, otherwise one operand must be castable to the type of the other
    private bool IsReferenceComparison(BoundExpression left, BoundExpression right)
    {
        bool isLeftReference = TypeFacts.IsReference(left.Type);
        bool isRightReference = TypeFacts.IsReference(right.Type);
        if (isLeftReference && isRightReference)
            return TypeFacts.IsNull(left.Type) || TypeFacts.IsNull(right.Type) || Conversions.IsCastable(left.Type, right.Type);

        // An Object can hold the wrapper of a primitive value
        if (isLeftReference)
            return KnownTypes.Unbox(left.Type) is null && Conversions.ClassifyCast(left.Type, right.Type).Exists;

        return isRightReference && KnownTypes.Unbox(right.Type) is null && Conversions.ClassifyCast(right.Type, left.Type).Exists;
    }

    ///<summary>Returns the type in which an operator works, or null when the operands do not fit</summary>
    private TypeSymbol? GetOperationType(BoundBinaryOperatorKind kind, BoundExpression left, BoundExpression right)
    {
        if (TypeFacts.IsSystemEnum(left.Type) && left.Type == right.Type)
            return IsComparison(kind) || kind is BoundBinaryOperatorKind.BitwiseAnd or BoundBinaryOperatorKind.BitwiseOr or BoundBinaryOperatorKind.ExclusiveOr ? left.Type : null;

        TypeSymbol? leftType = KnownTypes.Unbox(left.Type);
        TypeSymbol? rightType = KnownTypes.Unbox(right.Type);
        if (leftType is null || rightType is null || TypeFacts.IsReference(left.Type) && TypeFacts.IsReference(right.Type) && kind is BoundBinaryOperatorKind.Equals or BoundBinaryOperatorKind.NotEquals)
            return null;

        bool isBoolean = leftType == KnownTypes.Boolean && rightType == KnownTypes.Boolean;
        switch (kind)
        {
            case BoundBinaryOperatorKind.LogicalAnd or BoundBinaryOperatorKind.LogicalOr:
                return isBoolean ? KnownTypes.Boolean : null;
            case BoundBinaryOperatorKind.LeftShift or BoundBinaryOperatorKind.RightShift or BoundBinaryOperatorKind.UnsignedRightShift:
                return TypeFacts.IsIntegral(leftType) && TypeFacts.IsIntegral(rightType) ? GetPromotedType(leftType) : null;
            case BoundBinaryOperatorKind.BitwiseAnd or BoundBinaryOperatorKind.BitwiseOr or BoundBinaryOperatorKind.ExclusiveOr:
                if (isBoolean)
                    return KnownTypes.Boolean;

                return TypeFacts.IsIntegral(leftType) && TypeFacts.IsIntegral(rightType) ? GetPromotedType(left, right) : null;
            case BoundBinaryOperatorKind.Equals or BoundBinaryOperatorKind.NotEquals when isBoolean:
                return KnownTypes.Boolean;
            default:
                return GetPromotedType(left, right);
        }
    }

    // Only the lowest bits of a distance count, so an int is enough for all types
    private BoundExpression ConvertDistance(BoundExpression distance)
    {
        TypeSymbol primitive = KnownTypes.Unbox(distance.Type)!;
        distance = ConvertOperand(distance, primitive);
        Conversion conversion = Conversions.ClassifyCast(primitive, KnownTypes.Int);
        return ApplyConversion(distance, conversion, KnownTypes.Int, isExplicit: false);
    }

    // User-defined operators

    private static string? GetOperatorName(BoundUnaryOperatorKind kind) => kind switch
    {
        BoundUnaryOperatorKind.UnaryPlus => "op_UnaryPlus",
        BoundUnaryOperatorKind.UnaryMinus => "op_UnaryNegation",
        BoundUnaryOperatorKind.LogicalNot => "op_LogicalNot",
        BoundUnaryOperatorKind.BitwiseNot => "op_OnesComplement",
        _ => null,
    };

    private static string? GetOperatorName(BoundBinaryOperatorKind kind) => kind switch
    {
        BoundBinaryOperatorKind.Add => "op_Addition",
        BoundBinaryOperatorKind.Subtract => "op_Subtraction",
        BoundBinaryOperatorKind.Multiply => "op_Multiply",
        BoundBinaryOperatorKind.Divide => "op_Division",
        BoundBinaryOperatorKind.Modulo => "op_Modulus",
        BoundBinaryOperatorKind.BitwiseAnd => "op_BitwiseAnd",
        BoundBinaryOperatorKind.BitwiseOr => "op_BitwiseOr",
        BoundBinaryOperatorKind.ExclusiveOr => "op_ExclusiveOr",
        BoundBinaryOperatorKind.LeftShift => "op_LeftShift",
        BoundBinaryOperatorKind.RightShift => "op_RightShift",
        BoundBinaryOperatorKind.UnsignedRightShift => "op_UnsignedRightShift",
        BoundBinaryOperatorKind.Equals => "op_Equality",
        BoundBinaryOperatorKind.NotEquals => "op_Inequality",
        BoundBinaryOperatorKind.LessThan => "op_LessThan",
        BoundBinaryOperatorKind.LessThanOrEqual => "op_LessThanOrEqual",
        BoundBinaryOperatorKind.GreaterThan => "op_GreaterThan",
        BoundBinaryOperatorKind.GreaterThanOrEqual => "op_GreaterThanOrEqual",
        _ => null,
    };

    ///<summary>Finds the operator that a C# type declares for the operands</summary>
    ///<returns>Null without a single best operator</returns>
    private MethodSymbol? SelectOperator(string? name, ImmutableArray<BoundExpression> operands)
        => name is null ? null : _overloadResolution.Resolve([.. operands.Select(static o => o.Type).Distinct().SelectMany(t => FindOperators(t, name)).Distinct()], operands).Method;

    // Only their results tell the conversions of a type apart, so none of them hides another one
    private IEnumerable<MethodSymbol> FindOperators(TypeSymbol type, string name)
        => TypeFacts.IsPrimitive(type) || TypeFacts.IsNull(type) ? [] : MemberLookup.GetContainers(Relations.Capture(type)).Where(static c => !TypeFacts.IsInterface(c))
            .SelectMany(c => MemberLookup.GetMembers(c, name)).OfType<MethodSymbol>().Where(m =>
                m.IsStatic && !m.IsAbstract && m.OriginalDefinition is not SourceMethodSymbol && IsAccessible(m, receiverType: null) && MemberLookup.IsExpressible(m));

    ///<returns>Null without a conversion between exactly these types</returns>
    private BoundExpression? BindUserDefinedCast(CastExpressionSyntax syntax, BoundExpression operand, TypeSymbol type)
    {
        IEnumerable<MethodSymbol> operators = new[] { operand.Type, type }.SelectMany(t => FindOperators(t, "op_Explicit").Concat(FindOperators(t, "op_Implicit")));
        return _overloadResolution.Resolve([.. operators.Where(m => m.ReturnType == type)], [operand]).Method is MethodSymbol method
            ? CreateCall(syntax, receiver: null, method, [operand], isExpanded: false)
            : null;
    }

    // Assignments

    private BoundExpression BindAssignment(AssignmentExpressionSyntax syntax)
    {
        BoundExpression target = BindTarget(syntax.Left, isSimpleAssignment: true);
        BoundExpression value = BindConverted(syntax.Right, target.HasErrors ? BoundBadExpression.ErrorType : target.Type);
        return target.HasErrors || value.HasErrors ? Bad(syntax) : new BoundAssignmentExpression(syntax, target, value);
    }

    private BoundExpression BindCompoundAssignment(AssignmentExpressionSyntax syntax)
    {
        BoundExpression target = BindTarget(syntax.Left, isSimpleAssignment: false);
        BoundExpression value = BindValue(syntax.Right);
        if (target.HasErrors || value.HasErrors)
            return Bad(syntax);

        BoundBinaryOperatorKind kind = GetOperatorKind(syntax.Kind);
        TypeSymbol? operationType;
        MethodSymbol? method = null;
        if (kind == BoundBinaryOperatorKind.Add && (TypeFacts.IsString(target.Type) || TypeFacts.IsString(value.Type)))
        {
            kind = BoundBinaryOperatorKind.StringConcatenation;
            operationType = KnownTypes.String;
        }
        else
        {
            operationType = GetOperationType(kind, target, value);
            if (operationType is null)
            {
                method = SelectOperator(GetOperatorName(kind), [target, value]);
                operationType = method?.ReturnType;
            }
        }

        if (operationType is null)
        {
            ReportBadOperands(target.Type, value.Type, syntax.OperatorToken);
            return Bad(syntax);
        }

        // The result is cast back without the cast being written
        Conversion resultConversion = Conversions.ClassifyCast(operationType, target.Type);
        if (!resultConversion.Exists || resultConversion.Kind == ConversionKind.NarrowingReference)
        {
            ReportNoConversion(operationType, target.Type, syntax.Right.Span);
            return Bad(syntax);
        }

        var operandConversion = new Conversion(ConversionKind.Identity);
        if (method is not null)
        {
            operandConversion = Conversions.Classify(target.Type, method.Parameters[0].Type, allowBoxing: true);
            value = ConvertArgument(value, method.Parameters[1].Type);
        }
        else if (kind != BoundBinaryOperatorKind.StringConcatenation)
        {
            operandConversion = Conversions.Classify(target.Type, operationType, allowBoxing: true);
            value = IsShift(kind) ? ConvertDistance(value) : ConvertOperand(value, operationType);
        }

        return new BoundCompoundAssignmentExpression(syntax, target, kind, value, operationType, operandConversion, resultConversion, method);
    }

    ///<summary>Binds the variable that an operator writes</summary>
    private BoundExpression BindTarget(ExpressionSyntax syntax, bool isSimpleAssignment)
    {
        ExpressionSyntax inner = syntax;
        while (inner is ParenthesizedExpressionSyntax parenthesized)
            inner = parenthesized.Expression;

        // Reading the old value makes the difference to a simple assignment
        ExpressionSyntax? outerTarget = _assignmentTarget;
        _assignmentTarget = isSimpleAssignment ? inner : null;
        BoundExpression target = BindValue(syntax);
        _assignmentTarget = outerTarget;
        if (target.HasErrors)
            return target;

        // Changing a part of a C# value changes the variable that holds the value
        for (BoundExpression? variable = target; variable is not null; variable = GetContainingValue(variable))
        {
            if (!CheckVariable(variable, ReferenceEquals(variable, target) ? syntax.Span : variable.Syntax.Span, isPart: !ReferenceEquals(variable, target)))
                return Bad(syntax);
        }

        return target;
    }

    private static BoundExpression? GetContainingValue(BoundExpression target)
    {
        BoundExpression? receiver = (target as BoundFieldExpression)?.ReceiverOpt ?? (target as BoundPropertyExpression)?.ReceiverOpt;
        return receiver is not null and not (BoundThisExpression or BoundSuperExpression) && receiver.Type.IsValueType ? receiver : null;
    }

    ///<param name="isPart">Whether the assignment only changes a part of the value</param>
    private bool CheckVariable(BoundExpression target, TextSpan position, bool isPart)
    {
        Symbol? variable = (target as BoundLocalExpression)?.Local ?? (Symbol?)(target as BoundParameterExpression)?.Parameter;
        if (variable is not null && _variables.IndexOf(variable) is int index && index >= 0 && index < _guardStart)
        {
            Report("CNJ_PATTERN004", $"A guard cannot assign the variable '{variable.Name}', which is declared outside of it.", position);
            return false;
        }

        if (target is BoundCapturedVariableExpression captured || _lambda is not null && variable is not null && variable.ContainingSymbol != _owner)
        {
            variable ??= ((BoundCapturedVariableExpression)target).Variable;
            Report("CNJ_LOCAL007", $"The variable '{variable.Name}' belongs to the code around the lambda expression or the class, so it cannot be assigned here.", position);
            return false;
        }

        switch (target)
        {
            case BoundLocalExpression local when !local.Local.IsFinal || local.Local.IsBlankFinal:
            case BoundParameterExpression parameter when !_finalParameters.Contains(parameter.Parameter):
            case BoundFieldExpression field when !field.Field.IsReadOnly && !field.Field.IsConst || IsBlankFinalTarget(field):
            case BoundArrayAccessExpression:
            case BoundPropertyExpression property when property.SetterOpt is not null && !isPart:
                return true;
            case BoundPropertyExpression property when !isPart:
                Report("CNJ_INTEROP002", $"The property '{property.Property.Name}' cannot be assigned from here.", position);
                break;
            case BoundLocalExpression local:
                ReportFinal(local.Local.Name);
                break;
            case BoundParameterExpression parameter:
                ReportFinal(parameter.Parameter.Name);
                break;
            case BoundFieldExpression field:
                ReportFinal(field.Field.Name);
                break;
            case BoundArrayLengthExpression:
                ReportFinal("length");
                break;
            default:
                Report("CNJ_EXPR008", isPart ? "This is a copy of a value, so its parts cannot be assigned." : "Only a variable can be assigned.", position);
                break;
        }

        return false;

        void ReportFinal(string name) => Report("CNJ_EXPR009", $"The final variable '{name}' cannot be assigned.", position);
    }

    // The constructors and initializers of a class assign its blank final fields, always through a simple name or 'this'
    private bool IsBlankFinalTarget(BoundFieldExpression target)
        => target.Field is SourceFieldSymbol field && field.IsBlankFinal && field.DeclaringType == Type && field.IsStatic == _isStatic &&
            _lambda is null && (_owner is not SourceMethodSymbol method || method.IsConstructor && !method.AssignsComponents) &&
            (field.IsStatic ? target.Syntax is IdentifierNameSyntax : target.ReceiverOpt is BoundThisExpression);
}
