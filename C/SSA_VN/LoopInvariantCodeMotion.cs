using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Linq;

namespace Cnidaria.C;

internal static class LoopInvariantCodeMotion
{
    // Inversion pays for duplicating a short test only in a loop small enough for the test to matter
    private const int MaxInvertedTestNodes = 24;
    private const int MaxInvertedLoopNodes = 100;
    private const int MaxComparedDefinitions = 8;

    private static bool Enabled(SsaOptimizationOptions options)
        => options.EnableLoopInvariantCodeMotion && options.MaxLoopHoistsPerLoop > 0 && options.MaxLoopAnalysisWork > 0;

    private const int MaxUnrollTripCount = 4;
    private const int MaxUnrollLoopBlocks = 8;
    // Past this the straight-line body needs more registers than the loop overhead it saves
    private const int MaxUnrollStatements = 32;

    private sealed class UnrollPlan
    {
        public NaturalLoop Loop = null!;
        public int TripCount;
        public GimpleLabel InLoopTarget = null!;
        public GimpleLabel ExitTarget = null!;
    }

    private static GimpleFunctionDefinition Unroll(ControlFlowFunction flow, int budget, TargetInfo target)
    {
        var analysis = new NaturalLoopAnalysis(flow, budget);
        if (analysis.Remaining <= 0 || flow.Problems.Length != 0)
            return flow.Function;

        var headers = new HashSet<ControlFlowBlock>();
        foreach (var loop in analysis.Loops)
            headers.Add(loop.Header);

        var plans = new Dictionary<ControlFlowBlock, UnrollPlan>();
        var claimed = new HashSet<ControlFlowBlock>();
        foreach (var loop in analysis.Loops)
        {
            if (!TryPlanUnroll(flow, analysis, loop, headers, target, out var plan))
                continue;
            var overlaps = false;
            foreach (var block in loop.Blocks)
                overlaps |= claimed.Contains(block);
            if (overlaps)
                continue;
            foreach (var block in loop.Blocks)
                claimed.Add(block);
            plans.Add(loop.Header, plan);
        }

        return plans.Count == 0 ? flow.Function : RewriteUnrolled(flow, plans, claimed);
    }

    private static bool TryPlanUnroll(
        ControlFlowFunction flow,
        NaturalLoopAnalysis analysis,
        NaturalLoop loop,
        HashSet<ControlFlowBlock> headers,
        TargetInfo target,
        out UnrollPlan plan)
    {
        plan = null!;
        if (loop.Blocks.Count > MaxUnrollLoopBlocks)
            return false;

        // Innermost loops only: cloning an outer loop would clone the labels of the inner one as well
        var statements = 0;
        foreach (var block in loop.Blocks)
        {
            if (!ReferenceEquals(block, loop.Header) && headers.Contains(block))
                return false;
            if (!block.IsReachable || block.Label is null)
                return false;

            // Only the header may be reached from outside, or a clone would leave a dangling label
            if (!ReferenceEquals(block, loop.Header))
            {
                foreach (var predecessor in block.UniquePredecessors)
                {
                    if (predecessor.IsReachable && !loop.Blocks.Contains(predecessor))
                        return false;
                }
            }

            foreach (var statement in block.Statements)
            {
                if (statement is GimpleAsmStatement or GimpleIndirectGotoStatement)
                    return false;
                statements++;
            }
        }

        if (loop.Header.Terminator is not GimpleCondStatement condition)
            return false;

        var whenTrueInside = ContainsLabel(loop, condition.WhenTrue);
        var whenFalseInside = ContainsLabel(loop, condition.WhenFalse);
        if (whenTrueInside == whenFalseInside)
            return false;

        if (!TryDescribeInductionVariable(loop.Header.Statements, condition, target, out var variable, out var limit, out var comparison, out var variableOnLeft))
            return false;
        if (!TryFindInductionStep(loop, variable, target, out var step))
            return false;
        if (!TryFindInductionStart(flow, loop, variable, target, out var start))
            return false;
        if (IsInductionVariableEscaped(flow, variable))
            return false;

        if (!TrySimulateTripCount(variable, start, step, limit, comparison, variableOnLeft, target, out var trips))
            return false;
        if (checked(trips * statements) > MaxUnrollStatements)
            return false;
        if (!analysis.Spend())
            return false;

        plan = new UnrollPlan
        {
            Loop = loop,
            TripCount = trips,
            InLoopTarget = whenTrueInside ? condition.WhenTrue : condition.WhenFalse,
            ExitTarget = whenTrueInside ? condition.WhenFalse : condition.WhenTrue,
        };
        return true;
    }

    private static bool ContainsLabel(NaturalLoop loop, GimpleLabel label)
    {
        foreach (var block in loop.Blocks)
        {
            if (block.Label is not null && block.Label.Name == label.Name)
                return true;
        }

        return false;
    }

    private static bool TryDescribeInductionVariable(
        ImmutableArray<GimpleStatement> statements,
        GimpleCondStatement condition,
        TargetInfo target,
        out VariableSymbol variable,
        out long limit,
        out GimpleTreeCode comparison,
        out bool variableOnLeft)
    {
        variable = null!;
        limit = 0;
        comparison = condition.Code;
        variableOnLeft = true;
        if (!IsCountedComparison(condition.Code))
            return false;

        var before = statements.Length == 0 ? 0 : statements.Length - 1;
        if (TryResolveVariable(statements, before, condition.Lhs, target, out variable) &&
            TryResolveConstant(statements, before, condition.Rhs, target, out limit))
        {
            return true;
        }

        if (TryResolveVariable(statements, before, condition.Rhs, target, out variable) &&
            TryResolveConstant(statements, before, condition.Lhs, target, out limit))
        {
            variableOnLeft = false;
            return true;
        }

        return false;
    }

    private const int MaxResolveDepth = 8;

    // Looks back through the block for the assignment that produced a temporary
    private static bool TryFindDefinition(
        ImmutableArray<GimpleStatement> statements,
        int before,
        GimpleValue value,
        out GimpleAssignStatement definition)
    {
        definition = null!;
        if (value is not GimpleTemporaryValue temporary)
            return false;

        for (var i = Math.Min(before, statements.Length) - 1; i >= 0; i--)
        {
            if (statements[i] is not GimpleAssignStatement assign)
            {
                if (statements[i] is GimpleCallStatement call && call.Lhs is GimpleTemporaryValue other &&
                    other.Ordinal == temporary.Ordinal)
                {
                    return false;
                }
                continue;
            }

            if (assign.Lhs is not GimpleTemporaryValue target || target.Ordinal != temporary.Ordinal)
                continue;
            definition = assign;
            return true;
        }

        return false;
    }

    private static bool TryResolveConstant(ImmutableArray<GimpleStatement> statements, int before, GimpleValue value, TargetInfo target, out long constant)
        => TryResolveConstant(statements, before, value, MaxResolveDepth, target, out constant);

    private static bool TryResolveConstant(ImmutableArray<GimpleStatement> statements, int before, GimpleValue value, int depth, TargetInfo target, out long constant)
    {
        constant = 0;
        if (TryGetIntegerConstant(value, out constant))
            return true;
        if (depth == 0 || !TryFindDefinition(statements, before, value, out var definition))
            return false;
        if (!IsMove(definition))
            return false;
        if (!TryResolveConstant(statements, before, definition.Operands[0], depth - 1, target, out constant))
            return false;

        // A constant only survives the conversion when the target can still hold it
        return TryGetIntegerRange(definition.Lhs.Type, target, out var minimum, out var maximum) &&
               constant >= minimum && constant <= maximum;
    }

    private static bool TryResolveVariable(ImmutableArray<GimpleStatement> statements, int before, GimpleValue value, TargetInfo target, out VariableSymbol variable)
        => TryResolveVariable(statements, before, value, MaxResolveDepth, target, out variable);

    private static bool TryResolveVariable(ImmutableArray<GimpleStatement> statements, int before, GimpleValue value, int depth, TargetInfo target, out VariableSymbol variable)
    {
        if (TryGetLocalVariable(value, out variable))
            return true;
        variable = null!;
        if (depth == 0 || !TryFindDefinition(statements, before, value, out var definition))
            return false;
        if (!IsValuePreservingMove(definition, target))
            return false;
        if (!TryResolveVariable(statements, before, definition.Operands[0], depth - 1, target, out variable))
            return false;

        // A widening that keeps every value of the source lets the trip count be counted in the source
        return RangeContains(definition.Lhs.Type, variable.Type, target);
    }

    // A copy or an integer conversion, which may or may not keep the value
    private static bool IsMove(GimpleAssignStatement assign)
        => assign.Operands.Length == 1 &&
           (assign.RhsClass == GimpleRhsClass.Single ||
            assign.Subcode is GimpleTreeCode.NopExpr or GimpleTreeCode.ConvertExpr);

    // A copy, or a conversion that cannot change the value it carries
    private static bool IsValuePreservingMove(GimpleAssignStatement assign, TargetInfo target)
        => IsMove(assign) &&
           (assign.RhsClass == GimpleRhsClass.Single || RangeContains(assign.Lhs.Type, assign.Operands[0].Type, target));

    private static bool RangeContains(QualifiedType outer, QualifiedType inner, TargetInfo target)
        => TryGetIntegerRange(outer, target, out var outerMinimum, out var outerMaximum) &&
           TryGetIntegerRange(inner, target, out var innerMinimum, out var innerMaximum) &&
           outerMinimum <= innerMinimum && outerMaximum >= innerMaximum;

    private static bool IsCountedComparison(GimpleTreeCode code)
        => code is GimpleTreeCode.LtExpr or GimpleTreeCode.LeExpr or GimpleTreeCode.GtExpr
            or GimpleTreeCode.GeExpr or GimpleTreeCode.EqExpr or GimpleTreeCode.NeExpr;

    // The step has to be the one and only write to the variable inside the loop
    private static bool TryFindInductionStep(NaturalLoop loop, VariableSymbol variable, TargetInfo target, out long step)
    {
        step = 0;
        var found = false;
        foreach (var block in loop.Blocks)
        {
            for (var index = 0; index < block.Statements.Length; index++)
            {
                var statement = block.Statements[index];
                if (statement is GimpleCallStatement call)
                {
                    if (call.Lhs is not null && WritesVariable(call.Lhs, variable))
                        return false;
                    continue;
                }

                if (statement is not GimpleAssignStatement assign)
                    continue;
                if (!WritesVariable(assign.Lhs, variable))
                    continue;
                if (found)
                    return false;
                if (assign.Subcode is not (GimpleTreeCode.PlusExpr or GimpleTreeCode.MinusExpr))
                    return false;
                if (assign.Operands.Length != 2)
                    return false;
                if (!TryResolveVariable(block.Statements, index, assign.Operands[0], target, out var operand) ||
                    !ReferenceEquals(operand, variable))
                {
                    return false;
                }
                if (!TryResolveConstant(block.Statements, index, assign.Operands[1], target, out var amount) || amount == 0)
                    return false;

                step = assign.Subcode == GimpleTreeCode.PlusExpr ? amount : -amount;
                found = true;
            }
        }

        return found;
    }

    // The single entry into the loop has to leave a known constant behind
    private static bool TryFindInductionStart(ControlFlowFunction flow, NaturalLoop loop, VariableSymbol variable, TargetInfo target, out long start)
    {
        start = 0;
        ControlFlowBlock? entry = null;
        foreach (var predecessor in loop.Header.UniquePredecessors)
        {
            if (loop.Blocks.Contains(predecessor) || !predecessor.IsReachable)
                continue;
            if (entry is not null)
                return false;
            entry = predecessor;
        }

        if (entry is null)
            return false;

        var found = false;
        for (var index = 0; index < entry.Statements.Length; index++)
        {
            var statement = entry.Statements[index];
            if (statement is GimpleCallStatement call)
            {
                if (call.Lhs is not null && WritesVariable(call.Lhs, variable))
                    return false;
                continue;
            }

            if (statement is not GimpleAssignStatement assign || !WritesVariable(assign.Lhs, variable))
                continue;
            if (!IsMove(assign))
                return false;
            if (!TryResolveConstant(entry.Statements, index, assign.Operands[0], target, out start))
                return false;
            found = true;
        }

        return found;
    }

    // Anything that can reach the variable through memory puts the trip count out of reach
    private static bool IsInductionVariableEscaped(ControlFlowFunction flow, VariableSymbol variable)
    {
        if (variable.StorageClass is StorageClass.Static or StorageClass.Extern)
            return true;
        if ((GimpleTypeHelpers.Normalize(variable.Type).Qualifiers & (TypeQualifiers.Volatile | TypeQualifiers.Atomic)) != 0)
            return true;

        foreach (var block in flow.RealBlocks)
        {
            foreach (var statement in block.Statements)
            {
                if (statement is GimpleAsmStatement)
                    return true;
                if (statement is GimpleAssignStatement assign)
                {
                    foreach (var operand in assign.Operands)
                    {
                        if (operand is GimpleAddressOfExpression address && WritesVariable(address.Target, variable))
                            return true;
                    }
                }
                else if (statement is GimpleCallStatement call)
                {
                    foreach (var argument in call.Arguments)
                    {
                        if (argument is GimpleAddressOfExpression address && WritesVariable(address.Target, variable))
                            return true;
                    }
                }
            }
        }

        return false;
    }

    private static bool TrySimulateTripCount(
        VariableSymbol variable,
        long start,
        long step,
        long limit,
        GimpleTreeCode comparison,
        bool variableOnLeft,
        TargetInfo target,
        out int trips)
    {
        trips = 0;
        if (!TryGetIntegerRange(variable.Type, target, out var minimum, out var maximum))
            return false;
        if (start < minimum || start > maximum)
            return false;

        var value = start;
        while (Holds(value))
        {
            if (trips == MaxUnrollTripCount)
                return false;
            trips++;
            value = checked(value + step);
            if (value < minimum || value > maximum)
                return false;
        }

        return true;

        bool Holds(long current)
        {
            var left = variableOnLeft ? current : limit;
            var right = variableOnLeft ? limit : current;
            return comparison switch
            {
                GimpleTreeCode.LtExpr => left < right,
                GimpleTreeCode.LeExpr => left <= right,
                GimpleTreeCode.GtExpr => left > right,
                GimpleTreeCode.GeExpr => left >= right,
                GimpleTreeCode.EqExpr => left == right,
                _ => left != right,
            };
        }
    }

    private static bool TryGetIntegerRange(QualifiedType type, TargetInfo target, out long minimum, out long maximum)
    {
        minimum = 0;
        maximum = 0;
        if (type.Type is not BuiltinType { BuiltinKind: not BuiltinTypeKind.Bool } || !GimpleTypes.IsIntegerLike(type))
            return false;

        var bits = target.SizeOf(type) * 8;
        if (GimpleTypes.IsSigned(type, target))
        {
            maximum = bits >= 64 ? long.MaxValue : (1L << (bits - 1)) - 1;
            minimum = -maximum - 1;
            return true;
        }

        if (bits >= 64)
            return false;
        maximum = (1L << bits) - 1;
        return true;
    }

    private static bool TryGetLocalVariable(GimpleValue value, out VariableSymbol variable)
    {
        variable = null!;
        if (value is not GimpleSymbolValue symbol || symbol.Symbol is not VariableSymbol candidate)
            return false;

        variable = candidate;
        return true;
    }

    private static bool WritesVariable(GimplePlace place, VariableSymbol variable)
        => place is GimpleSymbolValue symbol && ReferenceEquals(symbol.Symbol, variable);

    private static bool TryGetIntegerConstant(GimpleValue value, out long constant)
    {
        constant = 0;
        if (value is not GimpleConstantValue literal)
            return false;

        switch (literal.Value)
        {
            case int number: constant = number; return true;
            case long number: constant = number; return true;
            case short number: constant = number; return true;
            case sbyte number: constant = number; return true;
            case byte number: constant = number; return true;
            case ushort number: constant = number; return true;
            case uint number: constant = number; return true;
            case ulong number when number <= long.MaxValue: constant = (long)number; return true;
            case char number: constant = number; return true;
            case bool flag: constant = flag ? 1 : 0; return true;
            default: return false;
        }
    }

    private static GimpleFunctionDefinition RewriteUnrolled(
        ControlFlowFunction flow,
        Dictionary<ControlFlowBlock, UnrollPlan> plans,
        HashSet<ControlFlowBlock> claimed)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var block in flow.RealBlocks)
            names.Add(block.Label!.Name);

        // One label per loop block per copy, so every clone keeps its own control flow
        var copies = new Dictionary<UnrollPlan, List<Dictionary<string, GimpleLabel>>>();
        foreach (var plan in plans.Values)
        {
            var perCopy = new List<Dictionary<string, GimpleLabel>>(plan.TripCount);
            for (var copy = 0; copy < plan.TripCount; copy++)
            {
                var map = new Dictionary<string, GimpleLabel>(StringComparer.Ordinal);
                foreach (var block in OrderedLoopBlocks(flow, plan.Loop))
                {
                    var name = block.Label!.Name + "_u" + copy.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    while (!names.Add(name))
                        name += "_";
                    map.Add(block.Label!.Name, new GimpleLabel(name, block.Label!.Symbol, block.Label!.Syntax));
                }
                perCopy.Add(map);
            }
            copies.Add(plan, perCopy);
        }

        var blocks = ImmutableArray.CreateBuilder<GimpleBasicBlock>();
        foreach (var block in flow.RealBlocks)
        {
            if (plans.TryGetValue(block, out var plan))
            {
                EmitCopies(flow, plan, copies[plan], blocks);
                continue;
            }
            if (claimed.Contains(block))
                continue;

            blocks.Add(new GimpleBasicBlock(block.Label!, RedirectStatements(block.Statements, OutsideRedirect)));
        }

        var definition = flow.Function;
        return new GimpleFunctionDefinition(definition.Syntax, definition.Symbol, definition.Temporaries,
            blocks.ToImmutable(), definition.EntryLabel, definition.HasScalarReplacementApplied);

        GimpleLabel OutsideRedirect(GimpleLabel target)
        {
            foreach (var pair in plans)
            {
                if (pair.Key.Label!.Name != target.Name)
                    continue;
                return pair.Value.TripCount == 0
                    ? pair.Value.ExitTarget
                    : copies[pair.Value][0][target.Name];
            }

            return target;
        }
    }

    private static void EmitCopies(
        ControlFlowFunction flow,
        UnrollPlan plan,
        List<Dictionary<string, GimpleLabel>> copies,
        ImmutableArray<GimpleBasicBlock>.Builder blocks)
    {
        var ordered = OrderedLoopBlocks(flow, plan.Loop);
        for (var copy = 0; copy < plan.TripCount; copy++)
        {
            var map = copies[copy];
            var last = copy == plan.TripCount - 1;
            foreach (var block in ordered)
            {
                var statements = RedirectStatements(block.Statements, Redirect);
                if (ReferenceEquals(block, plan.Loop.Header))
                {
                    // The trip count is proven, so the test becomes a jump into the body
                    statements = statements.SetItem(statements.Length - 1,
                        new GimpleGotoStatement(Redirect(plan.InLoopTarget), plan.Loop.Header.Terminator!.Syntax));
                }

                blocks.Add(new GimpleBasicBlock(map[block.Label!.Name], statements));
            }

            GimpleLabel Redirect(GimpleLabel target)
            {
                if (!map.TryGetValue(target.Name, out var replacement))
                    return target;
                if (target.Name != plan.Loop.Header.Label!.Name)
                    return replacement;
                return last ? plan.ExitTarget : copies[copy + 1][target.Name];
            }
        }
    }

    private static List<ControlFlowBlock> OrderedLoopBlocks(ControlFlowFunction flow, NaturalLoop loop)
    {
        var ordered = new List<ControlFlowBlock>(loop.Blocks.Count);
        foreach (var block in flow.RealBlocks)
        {
            if (loop.Blocks.Contains(block))
                ordered.Add(block);
        }

        return ordered;
    }

    private static ImmutableArray<GimpleStatement> RedirectStatements(
        ImmutableArray<GimpleStatement> statements,
        Func<GimpleLabel, GimpleLabel> redirect)
    {
        var builder = ImmutableArray.CreateBuilder<GimpleStatement>(statements.Length);
        foreach (var statement in statements)
            builder.Add(CloneStatement(statement, redirect));
        return builder.MoveToImmutable();
    }

    private static GimpleStatement CloneStatement(GimpleStatement statement, Func<GimpleLabel, GimpleLabel> redirect)
        => statement switch
        {
            GimpleAssignStatement assign => new GimpleAssignStatement(assign.Lhs, assign.Subcode, assign.Operands, assign.Syntax),
            GimpleCallStatement call => call.WithOperands(call.Lhs, call.Function, call.Arguments).Redirect(redirect),
            GimpleLandingPadStatement landingPad => landingPad.WithResults(landingPad.Exception, landingPad.Selector),
            GimpleResumeStatement resume => new GimpleResumeStatement(resume.Function, resume.Exception, resume.Selector, resume.Terminates, resume.Syntax),
            GimpleGotoStatement jump => new GimpleGotoStatement(redirect(jump.Target), jump.Syntax),
            GimpleCondStatement branch => new GimpleCondStatement(branch.Code, branch.Lhs, branch.Rhs,
                redirect(branch.WhenTrue), redirect(branch.WhenFalse), branch.Syntax),
            GimpleSwitchStatement dispatch => RedirectSwitch(dispatch, redirect),
            GimpleReturnStatement @return => new GimpleReturnStatement(@return.Function, @return.Expression, @return.Syntax),
            GimpleNopStatement nop => new GimpleNopStatement(nop.Syntax),
            GimpleDeclarationStatement declaration => new GimpleDeclarationStatement(declaration.Declaration),
            _ => statement,
        };

    private static GimpleSwitchStatement RedirectSwitch(GimpleSwitchStatement dispatch, Func<GimpleLabel, GimpleLabel> redirect)
    {
        var cases = ImmutableArray.CreateBuilder<GimpleSwitchCase>(dispatch.Cases.Length);
        foreach (var entry in dispatch.Cases)
            cases.Add(new GimpleSwitchCase(entry.Value, redirect(entry.Target)));
        return new GimpleSwitchStatement(dispatch.Expression, cases.MoveToImmutable(), redirect(dispatch.DefaultLabel), dispatch.Syntax);
    }

    public static ControlFlowGraph CreatePreheaders(ControlFlowGraph graph, SsaOptimizationOptions options)
    {
        if (!Enabled(options))
            return graph;
        var replacements = new Dictionary<GimpleFunctionDefinition, GimpleFunctionDefinition>();
        var functions = ImmutableArray.CreateBuilder<ControlFlowFunction>(graph.Functions.Length);
        foreach (var flow in graph.Functions)
        {
            var current = flow;
            var unrolled = Unroll(current, options.MaxLoopAnalysisWork, graph.SemanticModel.Compilation.Options.Target);
            if (!ReferenceEquals(unrolled, current.Function))
                current = ControlFlowFunction.Build(unrolled);
            GimpleFunctionDefinition inverted = InvertLoops(current, options.MaxLoopAnalysisWork);
            if (!ReferenceEquals(inverted, current.Function))
                current = ControlFlowFunction.Build(inverted);
            var rewritten = CreatePreheaders(current, options.MaxLoopAnalysisWork);
            functions.Add(ReferenceEquals(rewritten, current.Function) ? current : ControlFlowFunction.Build(rewritten));
            replacements.Add(flow.Function, rewritten);
        }
        bool changed = false;
        var members = ImmutableArray.CreateBuilder<GimpleNode>(graph.GimpleTree.Members.Length);
        foreach (var member in graph.GimpleTree.Members)
        {
            if (member is GimpleFunctionDefinition function)
            {
                var replacement = replacements[function];
                changed |= !ReferenceEquals(function, replacement);
                members.Add(replacement);
            }
            else
                members.Add(member);
        }
        if (!changed)
            return graph;
        var tree = graph.GimpleTree;
        return graph.WithTrimmedMembers(
            new GimpleTree(tree.SemanticModel, members.ToImmutable(), tree.Diagnostics, tree.HasInliningApplied),
            functions.ToImmutable());
    }

    // A loop tested on entry runs that test once more ahead of it, so its body becomes a header run on every iteration
    private static GimpleFunctionDefinition InvertLoops(ControlFlowFunction flow, int budget)
    {
        var analysis = new NaturalLoopAnalysis(flow, budget);
        if (analysis.Remaining <= 0 || flow.Problems.Length != 0)
            return flow.Function;
        var guards = new Dictionary<GimpleLabel, (NaturalLoop Loop, GimpleLabel Label)>();
        // The guard goes where the layout reaches it without a jump, ahead of the body when nothing falls into either
        var placements = new Dictionary<GimpleLabel, ControlFlowBlock>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        var definitions = new Dictionary<GimpleTemporaryValue, GimpleAssignStatement?>();
        foreach (ControlFlowBlock block in flow.RealBlocks)
        {
            names.Add(block.Label!.Name);
            foreach (GimpleStatement statement in block.Statements)
            {
                if (statement is GimpleLandingPadStatement landingPad)
                {
                    definitions[(GimpleTemporaryValue)landingPad.Exception] = null;
                    definitions[(GimpleTemporaryValue)landingPad.Selector] = null;
                    continue;
                }

                GimplePlace? defined = statement switch
                {
                    GimpleAssignStatement assign => assign.Lhs,
                    GimpleCallStatement call => call.Lhs,
                    _ => null,
                };
                if (defined is GimpleTemporaryValue temporary)
                    definitions[temporary] = definitions.ContainsKey(temporary) ? null : statement as GimpleAssignStatement;
            }
        }
        foreach (NaturalLoop loop in analysis.Loops)
        {
            if (!CanInvert(flow, loop, definitions, out ControlFlowBlock? placement) || placements.ContainsKey(placement.Label!))
                continue;
            string name = loop.Header.Label!.Name + "_guard";
            while (!names.Add(name))
                name += "_";
            guards.Add(loop.Header.Label, (loop, new GimpleLabel(name)));
            placements.Add(placement.Label!, loop.Header);
        }
        if (guards.Count == 0)
            return flow.Function;

        var blocks = ImmutableArray.CreateBuilder<GimpleBasicBlock>();
        foreach (ControlFlowBlock block in flow.RealBlocks)
        {
            if (placements.TryGetValue(block.Label!, out ControlFlowBlock? header))
            {
                (NaturalLoop Loop, GimpleLabel Label) guard = guards[header.Label!];
                blocks.Add(new GimpleBasicBlock(guard.Label, RedirectStatements(header.Statements, target => Redirect(target, header, guard.Loop))));
            }
            ImmutableArray<GimpleStatement> statements = block.Statements;
            if (statements.Length != 0 && statements[^1].IsTerminator)
                statements = statements.SetItem(statements.Length - 1, CloneStatement(statements[^1], target => Redirect(target, block, null)));
            blocks.Add(new GimpleBasicBlock(block.Label!, statements));
        }
        GimpleFunctionDefinition function = flow.Function;
        return new GimpleFunctionDefinition(function.Syntax, function.Symbol, function.Temporaries,
            blocks.ToImmutable(), function.EntryLabel, function.HasScalarReplacementApplied);

        // An entry from outside a loop reaches its guard, and its own blocks still reach the header
        GimpleLabel Redirect(GimpleLabel target, ControlFlowBlock position, NaturalLoop? own)
            => guards.TryGetValue(target, out (NaturalLoop Loop, GimpleLabel Label) destination) && !ReferenceEquals(destination.Loop, own) &&
               !destination.Loop.Blocks.Contains(position)
                ? destination.Label
                : target;
    }

    private static bool CanInvert(ControlFlowFunction flow, NaturalLoop loop, Dictionary<GimpleTemporaryValue, GimpleAssignStatement?> definitions,
        [NotNullWhen(true)] out ControlFlowBlock? placement)
    {
        placement = null;
        ControlFlowBlock header = loop.Header;
        ImmutableArray<GimpleStatement> statements = header.Statements;
        if (ReferenceEquals(header, flow.Entry) || statements.Length == 0 || statements[^1] is not GimpleCondStatement test ||
            !flow.TryGetBlock(test.WhenTrue, out ControlFlowBlock? whenTrue) || !flow.TryGetBlock(test.WhenFalse, out ControlFlowBlock? whenFalse) ||
            whenTrue is null || whenFalse is null || loop.Blocks.Contains(whenTrue) == loop.Blocks.Contains(whenFalse) ||
            ReferenceEquals(loop.Blocks.Contains(whenTrue) ? whenTrue : whenFalse, header))
        {
            return false;
        }
        int testNodes = 0;
        foreach (GimpleStatement statement in statements)
        {
            if (statement is not (GimpleAssignStatement or GimpleCondStatement))
                return false;
            testNodes += CountNodes(statement);
        }
        if (testNodes > MaxInvertedTestNodes)
            return false;

        var tested = new List<GimpleValue>();
        foreach (GimpleStatement statement in statements)
            CollectReads(statement, tested);
        // A block reading what the test read would have to read it again once the test stops dominating it
        if (ReadsAny(loop.Blocks.Contains(whenTrue) ? whenFalse : whenTrue, tested, definitions))
            return false;

        int loopNodes = 0;
        foreach (ControlFlowBlock block in loop.Blocks)
        {
            if (!ReferenceEquals(block, header) && ReadsAny(block, tested, definitions))
                return false;
            // A latch that already tests and leaves makes the loop bottom tested
            if (!ReferenceEquals(block, header) && block.Terminator is GimpleCondStatement exit && block.UniqueSuccessors.Contains(header) &&
                (!flow.TryGetBlock(exit.WhenTrue, out ControlFlowBlock? first) || first is null || !loop.Blocks.Contains(first) ||
                 !flow.TryGetBlock(exit.WhenFalse, out ControlFlowBlock? second) || second is null || !loop.Blocks.Contains(second)))
            {
                return false;
            }
            foreach (GimpleStatement statement in block.Statements)
                loopNodes += CountNodes(statement);
            if (loopNodes > MaxInvertedLoopNodes)
                return false;
        }

        ControlFlowBlock body = loop.Blocks.Contains(whenTrue) ? whenTrue : whenFalse;
        ControlFlowBlock? beforeHeader = LayoutPredecessor(flow, header);
        ControlFlowBlock? beforeBody = LayoutPredecessor(flow, body);
        if (beforeHeader is not null && beforeHeader.Terminator is null)
        {
            // A block of the loop that falls into the header would fall into the guard instead
            if (loop.Blocks.Contains(beforeHeader))
                return false;
            placement = header;
            return true;
        }
        placement = beforeBody is null || beforeBody.Terminator is not null ? body : header;
        return true;
    }

    private static void CollectReads(GimpleStatement statement, List<GimpleValue> reads)
    {
        switch (statement)
        {
            case GimpleAssignStatement assign:
                foreach (GimpleValue operand in assign.Operands)
                    CollectReads(operand, reads);
                break;
            case GimpleCondStatement branch:
                CollectReads(branch.Lhs, reads);
                CollectReads(branch.Rhs, reads);
                break;
        }
    }

    private static void CollectReads(GimpleValue value, List<GimpleValue> reads)
    {
        if (value is GimpleIndirectExpression or GimpleMemberAccessExpression or GimpleElementAccessExpression)
            reads.Add(value);
    }

    private static bool ReadsAny(ControlFlowBlock block, List<GimpleValue> places, Dictionary<GimpleTemporaryValue, GimpleAssignStatement?> definitions)
    {
        if (places.Count == 0)
            return false;
        var reads = new List<GimpleValue>();
        foreach (GimpleStatement statement in block.Statements)
            CollectReads(statement, reads);
        foreach (GimpleValue read in reads)
        {
            foreach (GimpleValue place in places)
            {
                if (SameValue(read, place, definitions, MaxComparedDefinitions))
                    return true;
            }
        }
        return false;
    }

    // Temporaries made for the same expression compare by what they were computed from
    private static bool SameValue(GimpleValue left, GimpleValue right, Dictionary<GimpleTemporaryValue, GimpleAssignStatement?> definitions, int depth)
        => (left, right) switch
        {
            (GimpleSymbolValue a, GimpleSymbolValue b) => ReferenceEquals(a.Symbol, b.Symbol),
            (GimpleTemporaryValue a, GimpleTemporaryValue b) => ReferenceEquals(a, b) ||
                depth > 0 && definitions.GetValueOrDefault(a) is GimpleAssignStatement first &&
                definitions.GetValueOrDefault(b) is GimpleAssignStatement second && SameComputation(first, second, definitions, depth - 1),
            (GimpleConstantValue a, GimpleConstantValue b) => Equals(a.Value, b.Value),
            (GimpleIndirectExpression a, GimpleIndirectExpression b) => SameValue(a.Address, b.Address, definitions, depth),
            (GimpleMemberAccessExpression a, GimpleMemberAccessExpression b) =>
                ReferenceEquals(a.Field, b.Field) && a.ThroughPointer == b.ThroughPointer && SameValue(a.Expression, b.Expression, definitions, depth),
            (GimpleElementAccessExpression a, GimpleElementAccessExpression b) =>
                SameValue(a.Expression, b.Expression, definitions, depth) &&
                (a.Index is null ? b.Index is null : b.Index is not null && SameValue(a.Index, b.Index, definitions, depth)),
            _ => false,
        };

    private static bool SameComputation(GimpleAssignStatement left, GimpleAssignStatement right,
        Dictionary<GimpleTemporaryValue, GimpleAssignStatement?> definitions, int depth)
    {
        if (left.Subcode != right.Subcode || left.Operands.Length != right.Operands.Length ||
            GimpleTypeHelpers.Normalize(left.Lhs.Type).Type.ToDisplayString() != GimpleTypeHelpers.Normalize(right.Lhs.Type).Type.ToDisplayString())
        {
            return false;
        }
        for (var i = 0; i < left.Operands.Length; i++)
        {
            if (!SameValue(left.Operands[i], right.Operands[i], definitions, depth))
                return false;
        }
        return true;
    }

    private static int CountNodes(GimpleStatement statement)
    {
        int nodes = 1;
        switch (statement)
        {
            case GimpleAssignStatement assign:
                nodes += CountNodes(assign.Lhs);
                foreach (GimpleValue operand in assign.Operands)
                    nodes += CountNodes(operand);
                break;
            case GimpleCondStatement branch:
                nodes += CountNodes(branch.Lhs) + CountNodes(branch.Rhs);
                break;
            case GimpleCallStatement call:
                nodes += (call.Lhs is null ? 0 : CountNodes(call.Lhs)) + CountNodes(call.Function);
                foreach (GimpleValue argument in call.Arguments)
                    nodes += CountNodes(argument);
                break;
            case GimpleReturnStatement @return when @return.Expression is not null:
                nodes += CountNodes(@return.Expression);
                break;
            case GimpleSwitchStatement dispatch:
                nodes += CountNodes(dispatch.Expression);
                break;
            case GimpleIndirectGotoStatement indirectGoto:
                nodes += CountNodes(indirectGoto.Target);
                break;
            case GimpleResumeStatement resume:
                nodes += CountNodes(resume.Exception);
                break;
        }
        return nodes;
    }

    private static int CountNodes(GimpleValue value)
        => value switch
        {
            GimpleMemberAccessExpression member => 1 + CountNodes(member.Expression),
            GimpleElementAccessExpression element => 1 + CountNodes(element.Expression) + (element.Index is null ? 0 : CountNodes(element.Index)),
            GimpleIndirectExpression indirect => 1 + CountNodes(indirect.Address),
            GimpleAddressOfExpression address => 1 + CountNodes(address.Target),
            GimpleUnaryExpression unary => 1 + CountNodes(unary.Operand),
            GimpleBinaryExpression binary => 1 + CountNodes(binary.Left) + CountNodes(binary.Right),
            GimpleConversionExpression conversion => 1 + CountNodes(conversion.Operand),
            GimpleCastExpression cast => 1 + CountNodes(cast.Operand),
            _ => 1,
        };

    private static ControlFlowBlock? LayoutPredecessor(ControlFlowFunction flow, ControlFlowBlock target)
    {
        ControlFlowBlock? previous = null;
        foreach (ControlFlowBlock block in flow.RealBlocks)
        {
            if (ReferenceEquals(block, target))
                return previous;
            previous = block;
        }
        return null;
    }

    private static GimpleFunctionDefinition CreatePreheaders(ControlFlowFunction flow, int budget)
    {
        var analysis = new NaturalLoopAnalysis(flow, budget);
        if (analysis.Remaining <= 0 || flow.Problems.Length != 0)
            return flow.Function;
        var preheaders = new Dictionary<GimpleLabel, (NaturalLoop Loop, GimpleLabel Label)>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var block in flow.RealBlocks)
            names.Add(block.Label!.Name);
        foreach (var loop in analysis.Loops)
        {
            // An indirect goto or an exception lands at the address of the header itself, so no block can be put in front of that entry
            if (loop.Preheader is not null ||
                loop.Header.Predecessors.Any(edge => !loop.Blocks.Contains(edge.Source) && edge.Kind is ControlFlowEdgeKind.IndirectGoto or ControlFlowEdgeKind.Unwind))
                continue;
            string name = loop.Header.Label!.Name + "_licm";
            while (!names.Add(name))
                name += "_";
            preheaders.Add(loop.Header.Label, (loop, new GimpleLabel(name)));
        }
        if (preheaders.Count == 0)
            return flow.Function;

        // Split entries before SSA construction so scalar and memory phis are built once.
        var blocks = ImmutableArray.CreateBuilder<GimpleBasicBlock>();
        foreach (var block in flow.RealBlocks)
        {
            if (preheaders.TryGetValue(block.Label!, out var preheader))
                blocks.Add(new GimpleBasicBlock(preheader.Label,
                    ImmutableArray.Create<GimpleStatement>(new GimpleGotoStatement(block.Label!))));
            var statements = block.Statements;
            if (statements.Length != 0)
            {
                var terminator = statements[^1];
                GimpleStatement replacement = terminator switch
                {
                    GimpleGotoStatement jump => new GimpleGotoStatement(Redirect(jump.Target), jump.Syntax),
                    GimpleCondStatement branch => new GimpleCondStatement(branch.Code, branch.Lhs, branch.Rhs,
                        Redirect(branch.WhenTrue), Redirect(branch.WhenFalse), branch.Syntax),
                    GimpleSwitchStatement dispatch => RewriteSwitch(dispatch),
                    GimpleCallStatement call => call.Redirect(Redirect),
                    _ => terminator,
                };
                statements = statements.SetItem(statements.Length - 1, replacement);
            }
            blocks.Add(new GimpleBasicBlock(block.Label!, statements));

            GimpleLabel Redirect(GimpleLabel target)
                => preheaders.TryGetValue(target, out var destination) && !destination.Loop.Blocks.Contains(block)
                    ? destination.Label : target;

            GimpleSwitchStatement RewriteSwitch(GimpleSwitchStatement dispatch)
            {
                var cases = ImmutableArray.CreateBuilder<GimpleSwitchCase>(dispatch.Cases.Length);
                foreach (var item in dispatch.Cases)
                    cases.Add(new GimpleSwitchCase(item.Value, Redirect(item.Target)));
                return new GimpleSwitchStatement(dispatch.Expression, cases.ToImmutable(), Redirect(dispatch.DefaultLabel), dispatch.Syntax);
            }
        }
        var function = flow.Function;
        return new GimpleFunctionDefinition(function.Syntax, function.Symbol, function.Temporaries,
            blocks.ToImmutable(), function.EntryLabel, function.HasScalarReplacementApplied);
    }

    public static GimpleFunctionAnnotations Optimize(GimpleFunctionAnnotations function, TargetInfo target,
        SsaOptimizationOptions options, ValueNumberingOptions valueNumberingOptions)
    {
        if (!Enabled(options) || function.Problems.Length != 0)
            return function;
        var analysis = new NaturalLoopAnalysis(function.ControlFlowFunction, options.MaxLoopAnalysisWork);
        if (analysis.Remaining <= 0 || analysis.Loops.Count == 0)
            return function;
        return new Hoister(function, target, options, valueNumberingOptions, analysis).Run();
    }

    private sealed class Hoister
    {
        private const int MinimumHoistCost = 4;

        private readonly GimpleFunctionAnnotations _function;
        private readonly SsaOptimizationOptions _options;
        private readonly ValueNumberingOptions _valueNumberingOptions;
        private readonly NaturalLoopAnalysis _analysis;
        private readonly int _registers;
        private readonly Dictionary<ControlFlowBlock, List<GimpleStatementAnnotations>> _statements = new();
        private readonly Dictionary<GimpleName, ControlFlowBlock?> _locations = new();
        private readonly Dictionary<GimpleName, GimpleStatementAnnotations> _instructions = new();
        private readonly Dictionary<GimpleStatement, ControlFlowBlock> _instructionBlocks = new();
        private readonly Dictionary<GimpleStatementAnnotations, GimpleName> _entryMemory = new();
        private readonly List<GimpleStatementAnnotations> _loopStores = new();
        private GimpleName? _loopEntryMemory;
        private bool _loopCalls;
        private bool _changed;

        public Hoister(GimpleFunctionAnnotations function, TargetInfo target, SsaOptimizationOptions options,
            ValueNumberingOptions valueNumberingOptions, NaturalLoopAnalysis analysis)
        {
            _function = function;
            _options = options;
            _valueNumberingOptions = valueNumberingOptions;
            _analysis = analysis;
            _registers = TargetRegisterInfo.AllocatableGeneralRegisters(target).Length;
            foreach (var block in function.Blocks)
            {
                _statements.Add(block.ControlFlowBlock, new List<GimpleStatementAnnotations>(block.Statements));
                foreach (var instruction in block.Statements)
                {
                    _instructionBlocks[instruction.Statement] = block.ControlFlowBlock;
                    if (instruction.Definitions.Length == 1)
                        _instructions[instruction.Definitions[0].Name] = instruction;
                }
            }
            foreach (var definition in function.Definitions)
                _locations.Add(definition.Name, definition.Block);
        }

        public GimpleFunctionAnnotations Run()
        {
            foreach (var loop in _analysis.Loops)
            {
                if (_analysis.Remaining <= 0)
                    break;
                if (loop.Preheader is not null && _statements.ContainsKey(loop.Preheader))
                    Hoist(loop);
            }
            return _changed ? Rebuild() : _function;
        }

        private void Hoist(NaturalLoop loop)
        {
            bool writesMemory = false;
            bool containsCall = false;
            _loopStores.Clear();
            _loopEntryMemory = EntryMemory(loop);
            var live = new HashSet<GimpleName>();
            var useCounts = new Dictionary<GimpleName, int>();
            foreach (var block in loop.Blocks)
            {
                if (!_analysis.Spend() || !_statements.TryGetValue(block, out var statements))
                    return;
                if (_function.TryGetBlock(block, out var annotations) && annotations is not null)
                {
                    foreach (var phi in annotations.Phis)
                    {
                        if (!_analysis.Spend())
                            return;
                        if (IsScalar(phi.Result.Type))
                            live.Add(phi.Result);
                        foreach (var operand in phi.Operands)
                        {
                            if (!_analysis.Spend())
                                return;
                            if (loop.Blocks.Contains(operand.Predecessor) && operand.Name is GimpleName name)
                                CountUse(name, useCounts);
                        }
                    }
                }
                foreach (var instruction in statements)
                {
                    if (!_analysis.Spend())
                        return;
                    writesMemory |= (instruction.Flags & GimpleStatementFlags.WritesMemory) != 0;
                    containsCall |= (instruction.Flags & GimpleStatementFlags.ContainsCall) != 0;
                    if ((instruction.Flags & GimpleStatementFlags.WritesMemory) != 0)
                        _loopStores.Add(instruction);
                    foreach (var use in instruction.Uses)
                    {
                        if (!_analysis.Spend())
                            return;
                        CountUse(use.Name, useCounts);
                        if (IsScalar(use.Name.Type) && _locations.TryGetValue(use.Name, out var definition) &&
                            (definition is null || !loop.Blocks.Contains(definition)))
                            live.Add(use.Name);
                    }
                }
            }

            _loopCalls = containsCall;
            int hoists = 0;
            int livePressure = RegisterPressure(live);
            int temporaryPressure = EstimateTemporaryPressure(loop, live);
            var moved = new HashSet<GimpleStatementAnnotations>();
            var destination = _statements[loop.Preheader!];
            try
            {
                foreach (var block in _function.ControlFlowFunction.ReversePostOrder)
                {
                    if (!_analysis.Spend())
                        return;
                    if (!loop.Blocks.Contains(block))
                        continue;
                    bool guaranteed = ReferenceEquals(block, loop.Header);
                    foreach (var instruction in _statements[block])
                    {
                        if (_analysis.Remaining <= 0 || hoists >= _options.MaxLoopHoistsPerLoop)
                            return;
                        if (moved.Contains(instruction))
                            continue;
                        bool movable = Classify(instruction, out bool speculative, out _);
                        if (movable && (speculative || guaranteed) &&
                            TrySelectPlan(instruction, loop, writesMemory, _options.MaxLoopHoistsPerLoop,
                                out var plan, out int cost) &&
                            IsProfitable(plan, cost, loop, live, useCounts, livePressure, temporaryPressure, containsCall,
                                out var released, out var carried))
                        {
                            // Commit the dependency group only after its total cost and pressure pass.
                            foreach (var candidate in plan)
                            {
                                int insertion = destination.Count > 0 && destination[^1].Statement.IsTerminator
                                    ? destination.Count - 1 : destination.Count;
                                destination.Insert(insertion, candidate);
                                if (candidate.MemoryInput is GimpleName input && DefinedInLoop(input, loop) && _loopEntryMemory is not null)
                                    _entryMemory[candidate] = _loopEntryMemory;
                                _locations[candidate.Definitions[0].Name] = loop.Preheader;
                                _instructionBlocks[candidate.Statement] = loop.Preheader!;
                                moved.Add(candidate);
                                foreach (var use in candidate.Uses)
                                {
                                    if (useCounts.TryGetValue(use.Name, out int count))
                                        useCounts[use.Name] = count - 1;
                                }
                            }
                            live.ExceptWith(released);
                            live.UnionWith(carried);
                            livePressure += RegisterPressure(carried) - RegisterPressure(released);
                            hoists++;
                            _changed = true;
                        }
                        else if (!movable || !speculative)
                        {
                            // Retained effects and traps fence later non-speculative moves.
                            guaranteed = false;
                        }
                    }
                }
            }
            finally
            {
                if (moved.Count != 0)
                {
                    foreach (var block in loop.Blocks)
                        _statements[block].RemoveAll(moved.Contains);
                }
            }
        }

        private GimpleName? EntryMemory(NaturalLoop loop)
        {
            if (loop.Preheader is null || !_function.TryGetBlock(loop.Header, out GimpleBlockAnnotations? header) || header is null)
                return null;
            foreach (GimplePhi phi in header.Phis)
            {
                if (!ReferenceEquals(phi.Variable, _function.MemoryVariable))
                    continue;
                foreach (GimplePhiOperand operand in phi.Operands)
                {
                    if (ReferenceEquals(operand.Predecessor, loop.Preheader))
                        return operand.Name;
                }
            }
            return null;
        }

        private bool DefinedInLoop(GimpleName name, NaturalLoop loop)
            => _locations.TryGetValue(name, out ControlFlowBlock? block) && block is not null && loop.Blocks.Contains(block);

        // A load keeps its value through the loop when no call runs in it and no store in it writes what the load reads
        private bool SurvivesLoop(GimpleStatementAnnotations load)
        {
            if (_loopCalls || _loopEntryMemory is null || load.MemoryInput is null)
                return false;
            foreach (GimpleStatementAnnotations store in _loopStores)
            {
                if (store.MemoryOutput is not GimpleName output)
                    return false;
                foreach (GimpleOperandInfo operand in load.Operands)
                {
                    if (!ReadsApart(operand, output))
                        return false;
                }
            }
            return true;
        }

        private bool ReadsApart(GimpleOperandInfo node, GimpleName storedMemory)
        {
            if (!node.ReadsMemory)
                return true;
            if (node.Original is GimplePlace && !node.IsAddress)
                return !_function.ValueNumbering.MayOverlap(storedMemory, node);
            foreach (GimpleOperandInfo child in node.Children)
            {
                if (!ReadsApart(child, storedMemory))
                    return false;
            }
            return true;
        }

        private static bool ReadsOnlyDeclaredObjects(GimpleStatementAnnotations instruction)
        {
            foreach (GimpleOperandInfo operand in instruction.Operands)
            {
                if (operand.ReadsMemory && !CannotTrap(operand))
                    return false;
            }
            return true;
        }

        // A declared object read directly, or a member of one, is always there to read
        private static bool CannotTrap(GimpleOperandInfo node)
            => node.Original is GimpleSymbolValue ||
               node.Original is GimpleMemberAccessExpression member && !member.ThroughPointer && node.Children.Length == 1 && CannotTrap(node.Children[0]);

        private static void CountUse(GimpleName name, Dictionary<GimpleName, int> counts)
        {
            if (!IsScalar(name.Type))
                return;
            counts.TryGetValue(name, out int count);
            counts[name] = count + 1;
        }

        private ControlFlowBlock UseBlock(GimpleUse use)
            => use.Edge?.Source ?? (use.Statement is not null && _instructionBlocks.TryGetValue(use.Statement, out var block)
                ? block : use.Block);

        private int RegisterWeight(GimpleName name)
            => Math.Max(1, (_function.Target.SizeOf(name.Type) + _function.Target.RegisterSize - 1) /
                _function.Target.RegisterSize);

        private int RegisterPressure(HashSet<GimpleName> names)
        {
            int pressure = 0;
            foreach (var name in names)
                pressure += RegisterWeight(name);
            return pressure;
        }

        private int EstimateTemporaryPressure(NaturalLoop loop, HashSet<GimpleName> live)
        {
            int peak = 0;
            foreach (var block in loop.Blocks)
            {
                var active = new HashSet<GimpleName>();
                int pressure = 0;
                var statements = _statements[block];
                foreach (var instruction in statements)
                {
                    foreach (var definition in instruction.Definitions)
                    {
                        if (!IsScalar(definition.Name.Type) || live.Contains(definition.Name))
                            continue;
                        foreach (var use in _function.GetImmediateUses(definition.Name))
                        {
                            if (!_analysis.Spend())
                                return _registers;
                            if (!ReferenceEquals(UseBlock(use), block))
                            {
                                if (active.Add(definition.Name))
                                    pressure += RegisterWeight(definition.Name);
                                break;
                            }
                        }
                    }
                }
                peak = Math.Max(peak, pressure);
                for (int i = statements.Count - 1; i >= 0; i--)
                {
                    if (!_analysis.Spend())
                        return _registers;
                    foreach (var definition in statements[i].Definitions)
                    {
                        if (active.Remove(definition.Name))
                            pressure -= RegisterWeight(definition.Name);
                    }
                    foreach (var use in statements[i].Uses)
                    {
                        if (!_analysis.Spend())
                            return _registers;
                        if (IsScalar(use.Name.Type) && !live.Contains(use.Name) && active.Add(use.Name))
                            pressure += RegisterWeight(use.Name);
                    }
                    peak = Math.Max(peak, pressure);
                }
            }
            return peak;
        }

        private bool TrySelectPlan(GimpleStatementAnnotations root, NaturalLoop loop, bool writesMemory, int limit,
            out List<GimpleStatementAnnotations> plan, out int cost)
        {
            plan = new List<GimpleStatementAnnotations>();
            if (!TryBuildPlan(root, loop, writesMemory, limit, plan, out cost))
                return false;
            for (int depth = 0; depth < Math.Min(64, limit) && _analysis.Spend(); depth++)
            {
                if (!_function.TryGetSingleUse(root.Definitions[0].Name, out var use) || use is null ||
                    !loop.Blocks.Contains(UseBlock(use)) ||
                    use.Statement is not GimpleAssignStatement { Lhs: GimpleName name } ||
                    !_instructions.TryGetValue(name, out var consumer))
                    break;
                var extended = new List<GimpleStatementAnnotations>();
                if (!Classify(consumer, out bool speculative, out _) || !speculative ||
                    !TryBuildPlan(consumer, loop, writesMemory, limit, extended, out int extendedCost))
                    break;
                plan = extended;
                cost = extendedCost;
                root = consumer;
            }
            return true;
        }

        private bool TryBuildPlan(GimpleStatementAnnotations root, NaturalLoop loop, bool writesMemory, int limit,
            List<GimpleStatementAnnotations> plan, out int cost)
        {
            int totalCost = 0;
            var planned = new HashSet<GimpleName>();
            var visiting = new HashSet<GimpleName>();
            bool success = Collect(root, 0);
            cost = totalCost;
            return success;

            bool Collect(GimpleStatementAnnotations instruction, int depth)
            {
                if (!_analysis.Spend() || depth >= Math.Min(64, limit) ||
                    !Classify(instruction, out bool speculative, out int instructionCost) ||
                    depth != 0 && !speculative ||
                    (instruction.Flags & GimpleStatementFlags.ReadsMemory) != 0 &&
                        (instruction.MemoryInput is null || writesMemory && !SurvivesLoop(instruction)))
                    return false;
                var name = instruction.Definitions[0].Name;
                if (planned.Contains(name))
                    return true;
                if (!visiting.Add(name))
                    return false;
                foreach (var use in instruction.Uses)
                {
                    if (use.Kind == GimpleUseKind.Memory)
                        continue;
                    if (!_analysis.Spend() || use.Name.IsUndefined || !_locations.TryGetValue(use.Name, out var definition))
                        return false;
                    if (definition is null || _analysis.Dominates(definition, loop.Preheader!))
                        continue;
                    if (!loop.Blocks.Contains(definition) || !_instructions.TryGetValue(use.Name, out var dependency) ||
                        !Collect(dependency, depth + 1))
                        return false;
                }
                if (plan.Count >= limit)
                    return false;
                visiting.Remove(name);
                planned.Add(name);
                plan.Add(instruction);
                totalCost += instructionCost;
                return true;
            }
        }

        private bool IsProfitable(List<GimpleStatementAnnotations> plan, int cost, NaturalLoop loop,
            HashSet<GimpleName> live, Dictionary<GimpleName, int> useCounts, int livePressure, int temporaryPressure, bool containsCall,
            out HashSet<GimpleName> released, out HashSet<GimpleName> carried)
        {
            released = new HashSet<GimpleName>();
            carried = new HashSet<GimpleName>();
            var root = plan[^1];
            if (_function.HasZeroUses(root.Definitions[0].Name))
                return false;
            var removedUses = new Dictionary<GimpleName, int>();
            foreach (var instruction in plan)
            {
                foreach (var use in instruction.Uses)
                {
                    if (!_analysis.Spend())
                        return false;
                    CountUse(use.Name, removedUses);
                }
            }
            foreach (var pair in removedUses)
            {
                if (live.Contains(pair.Key) && useCounts.TryGetValue(pair.Key, out int count) && count == pair.Value &&
                    _locations.TryGetValue(pair.Key, out var definition) &&
                    (definition is null || _analysis.Dominates(definition, loop.Preheader!)) &&
                    !UsedBeyondLoop(pair.Key, loop))
                    released.Add(pair.Key);
            }
            foreach (var instruction in plan)
            {
                var name = instruction.Definitions[0].Name;
                removedUses.TryGetValue(name, out int removed);
                if (useCounts.TryGetValue(name, out int count) && count > removed || UsedBeyondLoop(name, loop))
                    carried.Add(name);
            }
            if (_analysis.Remaining <= 0)
                return false;
            int growth = RegisterPressure(carried) - RegisterPressure(released);
            if (cost == 0)
                return false;
            if (growth <= 0)
                return true;
            // A cheap value earns a register only while the loop leaves registers free, a load or an expensive one may take one of the last
            bool reads = plan.Exists(static instruction => (instruction.Flags & GimpleStatementFlags.ReadsMemory) != 0);
            int reserve = cost < MinimumHoistCost && !reads ? _registers / 2 : 2;
            return !containsCall && livePressure + temporaryPressure + growth <= Math.Max(1, _registers - reserve);
        }

        private bool UsedBeyondLoop(GimpleName name, NaturalLoop loop)
        {
            foreach (var use in _function.GetImmediateUses(name))
            {
                if (!_analysis.Spend())
                    return true;
                var block = UseBlock(use);
                if (use.Kind == GimpleUseKind.Phi && loop.Blocks.Contains(block) && !loop.Blocks.Contains(use.Block))
                    return true;
                if (!loop.Blocks.Contains(block) && !_analysis.Dominates(block, loop.Preheader!))
                    return true;
            }
            return false;
        }

        private bool Classify(GimpleStatementAnnotations instruction, out bool speculative, out int cost)
        {
            speculative = false;
            cost = 0;
            if (instruction.Statement is not GimpleAssignStatement assign || instruction.Definitions.Length != 1 ||
                assign.Lhs is not GimpleName result || !IsScalar(result.Type) || IsOrdered(result.Type) ||
                IsFixed(result) || instruction.MemoryOutput is not null ||
                (instruction.Flags & (GimpleStatementFlags.WritesMemory | GimpleStatementFlags.ContainsCall)) != 0)
                return false;
            if (!ClassifyCode(assign.Subcode, out speculative))
                return false;
            foreach (var operand in instruction.Operands)
            {
                if (!ClassifyOperand(operand, ref speculative))
                    return false;
            }
            bool load = (instruction.Flags & GimpleStatementFlags.ReadsMemory) != 0;
            speculative &= !load || ReadsOnlyDeclaredObjects(instruction);
            cost = load ? 1 : assign.Subcode switch
            {
                GimpleTreeCode.TruncDivExpr or GimpleTreeCode.TruncModExpr or GimpleTreeCode.ExactDivExpr => 12,
                GimpleTreeCode.MultExpr => 4,
                GimpleTreeCode.SsaName or GimpleTreeCode.IntegerCst => 0,
                _ => 1,
            };
            return true;
        }

        private bool ClassifyOperand(GimpleOperandInfo operand, ref bool speculative)
        {
            if (!_analysis.Spend() || operand.WritesMemory || operand.ContainsCall ||
                !operand.IsAddress && (!IsScalar(operand.Original.Type) || IsOrdered(operand.Original.Type)) ||
                operand.Name is not null && (operand.Name.IsUndefined || IsFixed(operand.Name)))
                return false;
            if (operand.Name is null && operand.Original is not GimpleConstantValue)
            {
                if (!ClassifyCode(GimpleOperators.CodeOf(operand.Original), out bool safe))
                    return false;
                if (!operand.IsAddress)
                    speculative &= safe || CannotTrap(operand);
            }
            speculative &= !operand.ReadsMemory || CannotTrap(operand);
            foreach (var child in operand.Children)
            {
                if (!ClassifyOperand(child, ref speculative))
                    return false;
            }
            return true;
        }

        private static bool ClassifyCode(GimpleTreeCode code, out bool speculative)
        {
            speculative = true;
            switch (code)
            {
                case GimpleTreeCode.MemRef:
                case GimpleTreeCode.ArrayRef:
                case GimpleTreeCode.ComponentRef:
                case GimpleTreeCode.TruncDivExpr:
                case GimpleTreeCode.TruncModExpr:
                case GimpleTreeCode.ExactDivExpr:
                    speculative = false;
                    return true;
                case GimpleTreeCode.SsaName:
                case GimpleTreeCode.VarDecl:
                case GimpleTreeCode.ParmDecl:
                case GimpleTreeCode.FunctionDecl:
                case GimpleTreeCode.IntegerCst:
                case GimpleTreeCode.StringCst:
                case GimpleTreeCode.AddrExpr:
                case GimpleTreeCode.NegateExpr:
                case GimpleTreeCode.BitNotExpr:
                case GimpleTreeCode.AbsExpr:
                case GimpleTreeCode.TruthNotExpr:
                case GimpleTreeCode.NopExpr:
                case GimpleTreeCode.ConvertExpr:
                case GimpleTreeCode.PlusExpr:
                case GimpleTreeCode.MinusExpr:
                case GimpleTreeCode.MultExpr:
                case GimpleTreeCode.PointerPlusExpr:
                case GimpleTreeCode.PointerDiffExpr:
                case GimpleTreeCode.BitAndExpr:
                case GimpleTreeCode.BitIorExpr:
                case GimpleTreeCode.BitXorExpr:
                case GimpleTreeCode.LshiftExpr:
                case GimpleTreeCode.RshiftExpr:
                case GimpleTreeCode.LrotateExpr:
                case GimpleTreeCode.RrotateExpr:
                case GimpleTreeCode.MinExpr:
                case GimpleTreeCode.MaxExpr:
                case GimpleTreeCode.TruthAndExpr:
                case GimpleTreeCode.TruthOrExpr:
                case GimpleTreeCode.TruthXorExpr:
                case GimpleTreeCode.LtExpr:
                case GimpleTreeCode.LeExpr:
                case GimpleTreeCode.GtExpr:
                case GimpleTreeCode.GeExpr:
                case GimpleTreeCode.EqExpr:
                case GimpleTreeCode.NeExpr:
                case GimpleTreeCode.CondExpr:
                    return true;
                default:
                    return false;
            }
        }

        private static bool IsFixed(GimpleName name)
            => name.Variable.Symbol is VariableSymbol { ExplicitRegisterName: not null };

        private static bool IsOrdered(QualifiedType type)
            => (type.Qualifiers & (TypeQualifiers.Volatile | TypeQualifiers.Atomic)) != 0;

        private static bool IsScalar(QualifiedType type)
            => type.Type.Kind is TypeKind.Pointer or TypeKind.Enum || type.Type is BuiltinType
            {
                BuiltinKind: BuiltinTypeKind.Bool or BuiltinTypeKind.Char or BuiltinTypeKind.SignedChar or
                    BuiltinTypeKind.UnsignedChar or BuiltinTypeKind.Short or BuiltinTypeKind.UnsignedShort or
                    BuiltinTypeKind.Int or BuiltinTypeKind.UnsignedInt or BuiltinTypeKind.Long or
                    BuiltinTypeKind.UnsignedLong or BuiltinTypeKind.LongLong or BuiltinTypeKind.UnsignedLongLong
            };

        private GimpleFunctionAnnotations Rebuild()
        {
            var blocks = ImmutableArray.CreateBuilder<GimpleBlockAnnotations>(_function.Blocks.Length);
            var uses = ImmutableArray.CreateBuilder<GimpleUse>();
            var replacements = new Dictionary<GimpleName, GimpleDefinition>();
            foreach (var block in _function.Blocks)
            {
                var statements = ImmutableArray.CreateBuilder<GimpleStatementAnnotations>();
                foreach (var instruction in _statements[block.ControlFlowBlock])
                {
                    var rewritten = instruction;
                    if (!ReferenceEquals(instruction.Block, block.ControlFlowBlock))
                    {
                        var definition = instruction.Definitions[0];
                        var moved = new GimpleDefinition(definition.Name, definition.Kind, block.ControlFlowBlock,
                            definition.Statement, definition.Target, definition.Parameter);
                        replacements[definition.Name] = moved;
                        GimpleName? memory = _entryMemory.TryGetValue(instruction, out GimpleName? entry) ? entry : instruction.MemoryInput;
                        var movedUses = ImmutableArray.CreateBuilder<GimpleUse>(instruction.Uses.Length);
                        foreach (var use in instruction.Uses)
                            movedUses.Add(new GimpleUse(use.Kind == GimpleUseKind.Memory && memory is not null ? memory : use.Name, use.Kind,
                                block.ControlFlowBlock, use.Statement, use.Value, use.Edge));
                        rewritten = new GimpleStatementAnnotations(instruction.Ordinal, block.ControlFlowBlock,
                            instruction.Statement, instruction.InputStatement, instruction.Operands, movedUses.ToImmutable(),
                            ImmutableArray.Create(moved), memory, instruction.MemoryOutput, instruction.Flags);
                    }
                    statements.Add(rewritten);
                    uses.AddRange(rewritten.Uses);
                }
                blocks.Add(new GimpleBlockAnnotations(block.ControlFlowBlock, block.Phis, statements.ToImmutable()));
            }
            var definitions = ImmutableArray.CreateBuilder<GimpleDefinition>(_function.Definitions.Length);
            foreach (var definition in _function.Definitions)
                definitions.Add(replacements.TryGetValue(definition.Name, out var replacement) ? replacement : definition);
            var undefined = new Dictionary<GimpleVariable, GimpleName>();
            foreach (var variable in _function.Variables)
                undefined.Add(variable, _function.GetUndefinedName(variable));
            return new GimpleFunctionAnnotations(_function.ControlFlowFunction, _function.MemoryVariable,
                _function.Variables, blocks.ToImmutable(), definitions.ToImmutable(), uses.ToImmutable(),
                _function.Problems, undefined, _valueNumberingOptions, _function.Target);
        }
    }
}
