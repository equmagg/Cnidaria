using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Cnidaria.Cs;

namespace Cnidaria.Java;

internal sealed partial class LocalScopeBinder
{
    ///<summary>Binds an expression that must have a value</summary>
    ///<param name="target">The type that the context converts the value to, decides the type of conditional and switch expressions</param>
    private BoundExpression BindValue(ExpressionSyntax syntax, TypeSymbol? target = null)
    {
        return CheckValue(syntax, BindExpression(syntax, target));
    }

    private BoundExpression CheckValue(ExpressionSyntax syntax, BoundExpression expression)
    {
        switch (expression)
        {
            case BoundTypeExpression type:
                Report("CNJ_NAME003", $"Cannot find variable '{TypeFacts.Display(type.Type)}'.", syntax.Span);
                return Bad(syntax);
            case BoundNamespaceExpression package:
                Report("CNJ_NAME003", $"Cannot find variable '{TypeFacts.GetFullName(package.Namespace)}'.", syntax.Span);
                return Bad(syntax);
            case BoundSuperExpression:
                Report("CNJ_EXPR001", "'super' is not a value, only its members can be used.", syntax.Span);
                return Bad(syntax);
        }

        if (!TypeFacts.IsVoid(expression.Type))
            return expression;

        Report("CNJ_EXPR002", "A call without a result cannot be used as a value.", syntax.Span);
        return Bad(syntax);
    }

    private BoundExpression BindExpression(ExpressionSyntax syntax, TypeSymbol? target = null)
    {
        BoundExpression expression = BindExpressionCore(syntax, target);
        if (expression is BoundUnboundFunction function)
        {
            if (target is not null)
                return BindFunction(function, target);

            Report("CNJ_LAMBDA001", "The context of a lambda expression or a method reference must need a functional interface.", syntax.Span);
            return Bad(syntax);
        }

        return Record(syntax, expression is BoundPendingCall call ? CompleteCall(call, target) : expression);
    }

    private BoundExpression BindExpressionCore(ExpressionSyntax syntax, TypeSymbol? target)
    {
        switch (syntax)
        {
            case LiteralExpressionSyntax literal:
                return BindLiteral(literal);
            case ParenthesizedExpressionSyntax parenthesized:
                BoundExpression inner = BindValue(parenthesized.Expression, target);
                SetPatternScope(syntax, GetPatternScope(parenthesized.Expression));
                return inner;
            case IdentifierNameSyntax name:
                return BindName(name);
            case MemberAccessExpressionSyntax memberAccess:
                return BindMemberAccess(memberAccess);
            case ThisExpressionSyntax thisExpression:
                return BindThis(thisExpression);
            case SuperExpressionSyntax superExpression:
                return BindSuper(superExpression);
            case InvocationExpressionSyntax invocation:
                return BindInvocation(invocation);
            case ObjectCreationExpressionSyntax creation:
                return BindObjectCreation(creation);
            case ArrayCreationExpressionSyntax arrayCreation:
                return BindArrayCreation(arrayCreation);
            case ElementAccessExpressionSyntax elementAccess:
                return BindElementAccess(elementAccess);
            case PrefixUnaryExpressionSyntax prefix:
                return prefix.Kind is SyntaxKind.PreIncrementExpression or SyntaxKind.PreDecrementExpression
                    ? BindIncrement(syntax, prefix.Operand, prefix.OperatorToken, isPrefix: true)
                    : BindUnary(prefix);
            case PostfixUnaryExpressionSyntax postfix:
                return BindIncrement(syntax, postfix.Operand, postfix.OperatorToken, isPrefix: false);
            case BinaryExpressionSyntax binary:
                return BindBinary(binary);
            case AssignmentExpressionSyntax assignment:
                return assignment.Kind == SyntaxKind.SimpleAssignmentExpression ? BindAssignment(assignment) : BindCompoundAssignment(assignment);
            case CastExpressionSyntax cast:
                return BindCast(cast);
            case InstanceOfExpressionSyntax instanceOf:
                return BindInstanceOf(instanceOf);
            case ConditionalExpressionSyntax conditional:
                return BindConditional(conditional, target);
            case SwitchExpressionSyntax switchExpression:
                return BindSwitchExpression(switchExpression, target);
            case ArrayInitializerExpressionSyntax:
                Report("CNJ_EXPR003", "An array initializer is not allowed here.", syntax.Span);
                return Bad(syntax);
            case ClassLiteralExpressionSyntax:
                return BadUnsupported(syntax, "Class literals");
            case LambdaExpressionSyntax lambda:
                return BindLambda(lambda);
            case MethodReferenceExpressionSyntax reference:
                return BindMethodReference(reference);
            case GenericNameSyntax:
                Report("CNJ_GENERIC002", "A type with type arguments cannot be used in an expression.", syntax.Span);
                return Bad(syntax);
            default:
                Report("CNJ_EXPR004", "An expression is expected here.", syntax.Span);
                return Bad(syntax);
        }
    }

    private BoundExpression BindLiteral(LiteralExpressionSyntax syntax)
    {
        if (syntax.Kind == SyntaxKind.NullLiteralExpression)
            return new BoundLiteralExpression(syntax, NullTypeSymbol.Instance, value: null);
        if (syntax.Kind is SyntaxKind.TrueLiteralExpression or SyntaxKind.FalseLiteralExpression)
            return new BoundLiteralExpression(syntax, KnownTypes.Boolean, syntax.Kind == SyntaxKind.TrueLiteralExpression);

        TypeSymbol? type = syntax.LiteralToken.Value switch
        {
            int => KnownTypes.Int,
            uint => KnownTypes.UnsignedInt,
            long => KnownTypes.Long,
            ulong => KnownTypes.UnsignedLong,
            float => KnownTypes.Float,
            double => KnownTypes.Double,
            char => KnownTypes.Char,
            string => KnownTypes.String,
            _ => null,
        };
        // The lexer has already reported a malformed literal
        return type is null ? Bad(syntax) : new BoundLiteralExpression(syntax, type, syntax.LiteralToken.Value);
    }

    // Arrays

    private BoundExpression BindArrayCreation(ArrayCreationExpressionSyntax syntax)
    {
        TypeSymbol type = BindType(syntax.Type);
        if (syntax.Initializer is not null)
            return BindArrayInitializer(syntax.Initializer, type);

        ImmutableArray<BoundExpression>.Builder sizes = ImmutableArray.CreateBuilder<BoundExpression>();
        foreach (ArrayRankSpecifierSyntax rank in syntax.Type.RankSpecifiers)
        {
            if (rank.Size is not null)
                sizes.Add(BindIndex(rank.Size));
        }

        return type is ArrayTypeSymbol arrayType && !sizes.Any(static s => s.HasErrors) && CheckElementType(arrayType, syntax.Type.Span)
            ? new BoundArrayCreationExpression(syntax, arrayType, sizes.ToImmutable(), elements: default)
            : Bad(syntax);
    }

    // Java cannot create an array of a type parameter either, but here the parameter can stand for a primitive type
    private bool CheckElementType(ArrayTypeSymbol type, TextSpan position)
    {
        TypeSymbol element = type.ElementType;
        while (element is ArrayTypeSymbol nested)
            element = nested.ElementType;
        if (element is TypeParameterSymbol || TypeRelations.IsReifiable(element))
            return true;

        Report("CNJ_GENERIC011", $"An array of '{TypeFacts.Display(element)}' cannot be created, because it could not check its elements.", position);
        return false;
    }

    private BoundExpression BindArrayInitializer(ArrayInitializerExpressionSyntax syntax, TypeSymbol type)
    {
        if (type is not ArrayTypeSymbol arrayType)
        {
            if (!TypeFacts.IsError(type))
                Report("CNJ_EXPR003", $"An array initializer cannot be converted to '{TypeFacts.Display(type)}'.", syntax.Span);

            return Bad(syntax);
        }

        ImmutableArray<BoundExpression>.Builder elements = ImmutableArray.CreateBuilder<BoundExpression>(syntax.Expressions.Count);
        foreach (ExpressionSyntax element in syntax.Expressions)
            elements.Add(BindInitializerValue(element, arrayType.ElementType));
        if (!CheckElementType(arrayType, syntax.Span))
            return Bad(syntax);

        return Record(syntax, new BoundArrayCreationExpression(syntax, arrayType, sizes: [], elements.MoveToImmutable()));
    }

    // Sizes and indexes are promoted to int
    private BoundExpression BindIndex(ExpressionSyntax syntax)
    {
        BoundExpression index = BindValue(syntax);
        if (index.HasErrors)
            return index;
        if (KnownTypes.Unbox(index.Type) is TypeSymbol primitive && TypeFacts.IsIntegral(primitive) &&
            (Conversions.IsWideningPrimitive(primitive, KnownTypes.Int) || primitive == KnownTypes.Int || index.ConstantValueOpt.HasValue && primitive == KnownTypes.UnsignedInt && ConstantFolder.IsInRange(index.ConstantValueOpt.Value, KnownTypes.Int)))
        {
            return ConvertOperand(index, KnownTypes.Int);
        }

        ReportNoConversion(index.Type, KnownTypes.Int, syntax.Span);
        return Bad(syntax);
    }

    private BoundExpression BindElementAccess(ElementAccessExpressionSyntax syntax)
    {
        BoundExpression array = BindValue(syntax.Expression);
        if (!array.HasErrors && array.Type is not ArrayTypeSymbol)
            return BindIndexer(syntax, array);

        BoundExpression index = BindIndex(syntax.Index);
        if (array.HasErrors || index.HasErrors)
            return Bad(syntax);

        return new BoundArrayAccessExpression(syntax, array, index, ((ArrayTypeSymbol)array.Type).ElementType);
    }

    // Conversions and type tests

    private BoundExpression BindCast(CastExpressionSyntax syntax)
    {
        TypeSymbol type = BindType(syntax.Type);
        ExpressionSyntax inner = syntax.Expression;
        while (inner is ParenthesizedExpressionSyntax parenthesized)
            inner = parenthesized.Expression;

        // Only a lambda expression gets its type from a cast
        BoundExpression operand = BindValue(syntax.Expression, inner is LambdaExpressionSyntax or MethodReferenceExpressionSyntax ? type : null);
        if (TypeFacts.IsError(type) || operand.HasErrors)
            return Bad(syntax);

        // A null cast to any reference type is not a cast at run time
        Conversion conversion = Conversions.ClassifyCast(operand.Type, type);
        if (!conversion.Exists)
        {
            if (TypeFacts.IsSystemEnum(operand.Type) && (TypeFacts.IsIntegral(type) || TypeFacts.IsSystemEnum(type)) || TypeFacts.IsIntegral(operand.Type) && TypeFacts.IsSystemEnum(type))
                return new BoundConversionExpression(syntax, operand, ConversionKind.Enumeration, type, isExplicit: true, constantValue: default);
            if (BindUserDefinedCast(syntax, operand, type) is BoundExpression converted)
                return converted;

            Report("CNJ_CONV001", $"'{TypeFacts.Display(operand.Type)}' cannot be converted to '{TypeFacts.Display(type)}'.", syntax.Span);
            return Bad(syntax);
        }

        // Keeps the result apart from a variable that could be assigned
        return conversion.IsIdentity
            ? new BoundConversionExpression(syntax, operand, ConversionKind.Identity, type, isExplicit: true, operand.ConstantValueOpt)
            : ApplyConversion(operand, conversion, type, isExplicit: true);
    }

    private BoundExpression BindInstanceOf(InstanceOfExpressionSyntax syntax)
    {
        BoundExpression operand = BindValue(syntax.Expression);
        bool isPrimitive = !operand.HasErrors && !TypeFacts.IsReference(operand.Type);
        if (isPrimitive)
            ReportUnsupported("Type tests of primitive values", syntax.Expression.Span);

        List<LocalVariableSymbol> variables = [];
        BoundPattern? pattern = BindPattern(syntax.Pattern, isPrimitive ? BoundBadExpression.ErrorType : operand.Type, isNested: false, variables);
        SetPatternScope(syntax, new PatternScope([.. variables], []));
        return operand.HasErrors || pattern is null ? Bad(syntax) : new BoundInstanceOfExpression(syntax, operand, pattern, KnownTypes.Boolean);
    }

    // Conditional and switch expressions

    private BoundExpression BindConditional(ConditionalExpressionSyntax syntax, TypeSymbol? target)
    {
        BoundExpression condition = BindCondition(syntax.Condition);
        PatternScope scope = GetPatternScope(syntax.Condition);
        BoundExpression whenTrue = BindValue(syntax.WhenTrue, scope.WhenTrue, target);
        BoundExpression whenFalse = BindValue(syntax.WhenFalse, scope.WhenFalse, target);
        CheckConditionalScopes(scope, GetPatternScope(syntax.WhenTrue), GetPatternScope(syntax.WhenFalse), syntax.QuestionToken.Span);
        if (condition.HasErrors || whenTrue.HasErrors || whenFalse.HasErrors)
            return Bad(syntax);

        // Numeric and boolean operands decide the type themselves, the other ones leave it to the context
        TypeSymbol? type = GetPrimitiveResultType([whenTrue, whenFalse], syntax.Span) ?? target ?? GetReferenceResultType([whenTrue, whenFalse]);
        whenTrue = Convert(whenTrue, type);
        whenFalse = Convert(whenFalse, type);
        if (TypeFacts.IsError(type) || whenTrue.HasErrors || whenFalse.HasErrors)
            return Bad(syntax);

        Optional<object> constant = default;
        if (condition.ConstantValueOpt.HasValue && whenTrue.ConstantValueOpt.HasValue && whenFalse.ConstantValueOpt.HasValue)
            constant = (bool)condition.ConstantValueOpt.Value ? whenTrue.ConstantValueOpt : whenFalse.ConstantValueOpt;

        return new BoundConditionalExpression(syntax, condition, whenTrue, whenFalse, type, constant);
    }

    ///<summary>Returns the type of alternative results that are all numeric or all boolean, wrappers included</summary>
    ///<returns>Null for other results, an error type after an error was reported</returns>
    private TypeSymbol? GetPrimitiveResultType(ImmutableArray<BoundExpression> results, TextSpan position)
    {
        if (results.IsEmpty)
            return null;
        if (results.All(r => r.Type == results[0].Type) && KnownTypes.Unbox(results[0].Type) is not null)
            return results[0].Type;

        List<TypeSymbol> types = [];
        foreach (BoundExpression result in results)
        {
            if (KnownTypes.Unbox(result.Type) is not TypeSymbol type)
                return null;

            types.Add(type);
        }

        if (types.TrueForAll(TypeFacts.IsBoolean))
            return types[0];
        if (!types.TrueForAll(TypeFacts.IsNumeric))
            return null;

        // A small type is kept when it can hold the other results
        foreach (TypeSymbol type in types)
        {
            if (TypeFacts.IntegerBits(type) is not (8 or 16))
                continue;

            bool holdsAll = true;
            for (int i = 0; i < types.Count; i++)
            {
                Optional<object> constant = results[i].ConstantValueOpt;
                holdsAll &= types[i] == type || types[i] == KnownTypes.Byte && type == KnownTypes.Short ||
                    types[i] == KnownTypes.Int && constant.HasValue && ConstantFolder.IsInRange(constant.Value, type);
            }

            if (holdsAll)
                return type;
        }

        BoundExpression promoted = results[0];
        TypeSymbol? resultType = types[0];
        for (int i = 1; i < results.Length; i++)
        {
            resultType = GetPromotedType(promoted, results[i]);
            if (resultType is null)
            {
                Report("CNJ_OPER002", $"'{TypeFacts.Display(promoted.Type)}' and '{TypeFacts.Display(results[i].Type)}' have no common type, a cast is needed.", position);
                return BoundBadExpression.ErrorType;
            }

            promoted = resultType == results[i].Type ? results[i] : ConvertOperand(promoted, resultType);
        }

        return resultType;
    }

    private TypeSymbol GetReferenceResultType(ImmutableArray<BoundExpression> results)
        => Relations.GetLeastUpperBound(results.Select(r => KnownTypes.ToReference(r.Type)));
}
