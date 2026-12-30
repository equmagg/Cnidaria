using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Cnidaria.Cs;

namespace Cnidaria.Java;

///<summary>Finds out whether a statement can be left by a return or a jump</summary>
///<remarks>The jumps inside of a switch expression never leave it, so expressions need no look</remarks>
internal sealed class JumpFinder
{
    private readonly HashSet<LabelSymbol> _innerLabels = new(ReferenceEqualityComparer.Instance);

    public static bool CanLeave(BoundStatement statement) => new JumpFinder().Visit(statement);

    private bool Visit(BoundStatement? statement)
    {
        switch (statement)
        {
            case BoundReturnStatement:
                return true;
            case BoundJumpStatement jump:
                return !_innerLabels.Contains(jump.Label);
            case BoundYieldStatement yield:
                return !_innerLabels.Contains(yield.Label);
            case BoundBlockStatement block:
                return VisitAll(block.Statements);
            case BoundIfStatement ifStatement:
                return Visit(ifStatement.WhenTrue) || Visit(ifStatement.WhenFalseOpt);
            case BoundLoopStatement loop:
                _innerLabels.Add(loop.BreakLabel);
                _innerLabels.Add(loop.ContinueLabel);
                return Visit(loop.Body);
            case BoundLabeledStatement labeled:
                _innerLabels.Add(labeled.BreakLabel);
                return Visit(labeled.Statement);
            case BoundSwitchStatement switchStatement:
                _innerLabels.Add(switchStatement.BreakLabel);
                return switchStatement.Sections.Any(s => VisitAll(s.Statements));
            case BoundTryStatement tryStatement:
                return Visit(tryStatement.Body) || tryStatement.Catches.Any(c => Visit(c.Body)) || Visit(tryStatement.FinallyOpt);
            default:
                return false;
        }
    }

    private bool VisitAll(ImmutableArray<BoundStatement> statements) => statements.Any(Visit);
}
