using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Cnidaria.Cs;

namespace Cnidaria.Java;

///<summary>Decides whether a statement can complete normally, as in JLS 14.22</summary>
///<remarks>The scope of pattern variables depends on it, so it also runs on statements with errors</remarks>
internal sealed class CompletionAnalysis
{
    private readonly HashSet<LabelSymbol> _reachedLabels = new(ReferenceEqualityComparer.Instance);

    public static bool CanComplete(BoundStatement statement) => new CompletionAnalysis().Visit(statement);
    public static bool CanComplete(ImmutableArray<BoundStatement> statements) => new CompletionAnalysis().VisitAll(statements);

    ///<summary>Whether the statement contains a reachable jump to a label</summary>
    public static bool CanReach(BoundStatement statement, LabelSymbol label)
    {
        var analysis = new CompletionAnalysis();
        analysis.Visit(statement);
        return analysis._reachedLabels.Contains(label);
    }

    private bool VisitAll(ImmutableArray<BoundStatement> statements) => statements.All(Visit);

    private bool Visit(BoundStatement statement)
    {
        switch (statement)
        {
            case BoundReturnStatement or BoundThrowStatement:
                return false;
            case BoundJumpStatement jump:
                _reachedLabels.Add(jump.Label);
                return false;
            case BoundYieldStatement yield:
                _reachedLabels.Add(yield.Label);
                return false;
            case BoundBlockStatement block:
                return VisitAll(block.Statements);
            case BoundIfStatement ifStatement:
                return Visit(ifStatement.WhenTrue) | (ifStatement.WhenFalseOpt is null || Visit(ifStatement.WhenFalseOpt));
            case BoundLabeledStatement labeled:
                return Visit(labeled.Statement) | _reachedLabels.Contains(labeled.BreakLabel);
            case BoundLoopStatement loop:
                return VisitLoop(loop);
            case BoundSwitchStatement switchStatement:
                {
                    bool completes = !switchStatement.IsExhaustive || switchStatement.Sections.IsEmpty;
                    for (int i = 0; i < switchStatement.Sections.Length; i++)
                    {
                        BoundSwitchSection section = switchStatement.Sections[i];
                        completes |= VisitAll(section.Statements) && (section.IsRule || i == switchStatement.Sections.Length - 1);
                    }

                    return completes || _reachedLabels.Contains(switchStatement.BreakLabel);
                }

            case BoundTryStatement tryStatement:
                return VisitTry(tryStatement);
            default:
                return true;
        }
    }

    private bool VisitLoop(BoundLoopStatement loop)
    {
        bool bodyCompletes = Visit(loop.Body) || _reachedLabels.Contains(loop.ContinueLabel);
        bool conditionEnds = loop switch
        {
            BoundWhileStatement whileStatement => !FlowAnalysis.IsConstant(whileStatement.Condition, true),
            BoundDoStatement doStatement => bodyCompletes && !FlowAnalysis.IsConstant(doStatement.Condition, true),
            BoundForStatement forStatement => forStatement.ConditionOpt is not null && !FlowAnalysis.IsConstant(forStatement.ConditionOpt, true),
            _ => true,
        };
        return conditionEnds || _reachedLabels.Contains(loop.BreakLabel);
    }

    private bool VisitTry(BoundTryStatement statement)
    {
        LabelSymbol[] reachedBefore = [.. _reachedLabels];
        bool completes = Visit(statement.Body);
        foreach (BoundCatchClause clause in statement.Catches)
            completes |= Visit(clause.Body);
        if (statement.FinallyOpt is null)
            return completes;

        LabelSymbol[] reachedAfter = [.. _reachedLabels];
        _reachedLabels.Clear();
        bool finallyCompletes = Visit(statement.FinallyOpt);
        // Otherwise the finally block replaces the jumps that go through it
        _reachedLabels.UnionWith(finallyCompletes ? reachedAfter : reachedBefore);
        return completes && finallyCompletes;
    }
}
