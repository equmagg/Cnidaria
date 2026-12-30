using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Cnidaria.Cs;

namespace Cnidaria.Java;

///<summary>Moves try statements out of expressions, because the evaluation stack must be empty where one starts</summary>
///<remarks>Every value computed before the statement is stored in a local variable</remarks>
internal sealed class ExpressionSpiller
{
    private readonly BoundNodeFactory _factory;
    private readonly MethodSymbol _method;

    private ExpressionSpiller(BoundNodeFactory factory, MethodSymbol method)
    {
        _factory = factory;
        _method = method;
    }

    public static ImmutableArray<Cs.BoundStatement> Spill(BoundNodeFactory factory, MethodSymbol method, ImmutableArray<Cs.BoundStatement> statements)
        => new ExpressionSpiller(factory, method).Rewrite(statements);

    private ImmutableArray<Cs.BoundStatement> Rewrite(ImmutableArray<Cs.BoundStatement> statements)
    {
        var output = new List<Cs.BoundStatement>();
        foreach (Cs.BoundStatement statement in statements)
            Rewrite(statement, output);

        return [.. output];
    }

    private void Rewrite(Cs.BoundStatement statement, List<Cs.BoundStatement> output)
    {
        switch (statement)
        {
            case Cs.BoundBlockStatement block:
                output.Add(RewriteBlock(block));
                break;
            case Cs.BoundExpressionStatement expression:
                output.Add(_factory.Evaluate(Spill(expression.Expression, output)));
                break;
            case Cs.BoundConditionalGotoStatement branch:
                output.Add(_factory.GotoIf(Spill(branch.Condition, output), branch.TargetLabel, branch.JumpIfTrue));
                break;
            case Cs.BoundReturnStatement returnStatement when returnStatement.Expression is not null:
                output.Add(_factory.Return(Spill(returnStatement.Expression, output)));
                break;
            case Cs.BoundThrowStatement throwStatement:
                output.Add(_factory.Throw(Spill(throwStatement.ExpressionOpt!, output)));
                break;
            case Cs.BoundTryStatement tryStatement:
                output.Add(_factory.Try(
                    RewriteBlock(tryStatement.TryBlock),
                    [.. tryStatement.CatchBlocks.Select(c => _factory.Catch(c.ExceptionType, c.ExceptionLocalOpt!, c.FilterOpt, RewriteBlock(c.Body)))],
                    tryStatement.FinallyBlockOpt is null ? null : RewriteBlock(tryStatement.FinallyBlockOpt)));
                break;
            default:
                output.Add(statement);
                break;
        }
    }

    private Cs.BoundBlockStatement RewriteBlock(Cs.BoundBlockStatement block) => _factory.Block(Rewrite(block.Statements));

    private Cs.BoundExpression Spill(Cs.BoundExpression expression, List<Cs.BoundStatement> output)
    {
        if (!ContainsTry(expression))
            return expression;

        switch (expression)
        {
            case Cs.BoundSequenceExpression sequence:
                foreach (Cs.BoundStatement sideEffect in sequence.SideEffects)
                    Rewrite(sideEffect, output);

                return Spill(sequence.Value, output);
            case Cs.BoundConditionalExpression conditional:
                return SpillConditional(conditional.Type, conditional.Condition, conditional.WhenTrue, conditional.WhenFalse, output);
            case Cs.BoundBinaryExpression binary when binary.OperatorKind == BoundBinaryOperatorKind.LogicalAnd:
                return SpillConditional(binary.Type, binary.Left, binary.Right, _factory.Literal(binary.Type, false), output);
            case Cs.BoundBinaryExpression binary when binary.OperatorKind == BoundBinaryOperatorKind.LogicalOr:
                return SpillConditional(binary.Type, binary.Left, _factory.Literal(binary.Type, true), binary.Right, output);
        }

        ImmutableArray<Cs.BoundExpression> operands = GetOperands(expression);
        ImmutableArray<Cs.BoundExpression>.Builder spilled = operands.ToBuilder();
        int last = operands.Length - 1;
        while (!ContainsTry(operands[last]))
            last--;

        for (int i = 0; i <= last; i++)
        {
            spilled[i] = Spill(operands[i], output);
            if (i != last)
                spilled[i] = Capture(spilled[i], output);
        }

        return WithOperands(expression, spilled.ToImmutable());
    }

    private Cs.BoundExpression SpillConditional(
        TypeSymbol type, Cs.BoundExpression condition, Cs.BoundExpression whenTrue, Cs.BoundExpression whenFalse, List<Cs.BoundStatement> output)
    {
        var result = new LocalSymbol("spilled", _method, type, []);
        LabelSymbol otherwise = LabelSymbol.CreateGenerated("else", _method);
        LabelSymbol end = LabelSymbol.CreateGenerated("end", _method);
        output.Add(_factory.GotoIf(Spill(condition, output), otherwise, jumpIfTrue: false));
        output.Add(_factory.Store(result, Spill(whenTrue, output)));
        output.Add(_factory.Goto(end));
        output.Add(_factory.Label(otherwise));
        output.Add(_factory.Store(result, Spill(whenFalse, output)));
        output.Add(_factory.Label(end));
        return _factory.Local(result);
    }

    private Cs.BoundExpression Capture(Cs.BoundExpression value, List<Cs.BoundStatement> output)
    {
        if (value is Cs.BoundLiteralExpression or Cs.BoundThisExpression or Cs.BoundBaseExpression)
            return value;

        var local = new LocalSymbol("spilled", _method, value.Type, []);
        output.Add(_factory.Store(local, value));
        return _factory.Local(local);
    }

    // Search

    private static bool ContainsTry(Cs.BoundExpression expression) => expression switch
    {
        Cs.BoundSequenceExpression sequence => sequence.SideEffects.Any(ContainsTry) || ContainsTry(sequence.Value),
        Cs.BoundConditionalExpression conditional =>
            ContainsTry(conditional.Condition) || ContainsTry(conditional.WhenTrue) || ContainsTry(conditional.WhenFalse),
        _ => GetOperands(expression).Any(ContainsTry),
    };

    private static bool ContainsTry(Cs.BoundStatement statement) => statement switch
    {
        Cs.BoundTryStatement => true,
        Cs.BoundBlockStatement block => block.Statements.Any(ContainsTry),
        Cs.BoundExpressionStatement expression => ContainsTry(expression.Expression),
        Cs.BoundConditionalGotoStatement branch => ContainsTry(branch.Condition),
        Cs.BoundThrowStatement throwStatement => ContainsTry(throwStatement.ExpressionOpt!),
        _ => false,
    };

    // Operands

    ///<summary>Returns the parts of an expression that are always evaluated, in the order of their evaluation</summary>
    private static ImmutableArray<Cs.BoundExpression> GetOperands(Cs.BoundExpression expression) => expression switch
    {
        Cs.BoundUnaryExpression unary => [unary.Operand],
        Cs.BoundBinaryExpression binary => [binary.Left, binary.Right],
        Cs.BoundConversionExpression conversion => [conversion.Operand],
        Cs.BoundIsPatternExpression test => [test.Operand],
        Cs.BoundCallExpression call => call.ReceiverOpt is null ? call.Arguments : call.Arguments.InsertRange(0, GetReceiverOperands(call.ReceiverOpt)),
        Cs.BoundObjectCreationExpression creation => creation.Arguments,
        Cs.BoundArrayCreationExpression array => array.InitializerOpt is null ? array.DimensionSizes : array.InitializerOpt.Elements,
        Cs.BoundMemberAccessExpression field => field.ReceiverOpt is null ? [] : GetReceiverOperands(field.ReceiverOpt),
        Cs.BoundArrayElementAccessExpression element => [element.Expression, element.Indices[0]],
        Cs.BoundAssignmentExpression assignment => GetOperands(assignment.Left).Add(assignment.Right),
        _ => [],
    };

    // The member of a value can change it, so a variable with a value is not copied
    private static bool IsValueVariable(Cs.BoundExpression receiver)
        => receiver.Type.IsValueType && receiver is Cs.BoundLocalExpression or Cs.BoundParameterExpression or Cs.BoundMemberAccessExpression or Cs.BoundArrayElementAccessExpression;

    private static ImmutableArray<Cs.BoundExpression> GetReceiverOperands(Cs.BoundExpression receiver) => IsValueVariable(receiver) ? GetOperands(receiver) : [receiver];

    private Cs.BoundExpression WithReceiverOperands(Cs.BoundExpression receiver, ImmutableArray<Cs.BoundExpression> operands)
        => !IsValueVariable(receiver) ? operands[0] : operands.IsEmpty ? receiver : WithOperands(receiver, operands);

    private Cs.BoundExpression WithOperands(Cs.BoundExpression expression, ImmutableArray<Cs.BoundExpression> operands) => expression switch
    {
        Cs.BoundUnaryExpression unary => _factory.Unary(unary.OperatorKind, operands[0]),
        Cs.BoundBinaryExpression binary => _factory.Binary(binary.OperatorKind, binary.Type, operands[0], operands[1]),
        Cs.BoundConversionExpression conversion => _factory.Convert(operands[0], conversion.Type, conversion.Conversion.Kind),
        Cs.BoundIsPatternExpression test when test.PatternTypeOpt is not null => _factory.IsType(operands[0], test.PatternTypeOpt, test.DeclaredLocalOpt),
        Cs.BoundIsPatternExpression => _factory.IsNull(operands[0]),
        Cs.BoundCallExpression call when call.ReceiverOpt is null => _factory.Call(null, call.Method, operands),
        Cs.BoundCallExpression call => _factory.Call(
            WithReceiverOperands(call.ReceiverOpt!, operands[..^call.Arguments.Length]), call.Method, operands[^call.Arguments.Length..]),
        Cs.BoundObjectCreationExpression creation => _factory.New((NamedTypeSymbol)creation.Type, creation.ConstructorOpt!, operands),
        Cs.BoundArrayCreationExpression array when array.InitializerOpt is null => _factory.NewArray(array.ElementType, operands[0]),
        Cs.BoundArrayCreationExpression array => _factory.NewArray(array.ElementType, operands),
        Cs.BoundMemberAccessExpression field => _factory.Field(WithReceiverOperands(field.ReceiverOpt!, operands), (FieldSymbol)field.Member),
        Cs.BoundArrayElementAccessExpression => _factory.Element(operands[0], operands[1]),
        Cs.BoundAssignmentExpression assignment => _factory.Assign(
            operands.Length == 1 ? assignment.Left : WithOperands(assignment.Left, operands.RemoveAt(operands.Length - 1)), operands[^1]),
        _ => throw new InvalidOperationException($"Unexpected expression: {expression.GetType().Name}"),
    };
}
