using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;

namespace Cnidaria.C;

internal static partial class SsaOptimizer
{
    public static GimpleFunctionAnnotations Optimize(
        GimpleFunctionAnnotations function,
        TargetInfo target,
        SsaOptimizationOptions options,
        ValueNumberingOptions valueNumberingOptions)
    {
        if (function is null)
            throw new ArgumentNullException(nameof(function));
        if (target is null)
            throw new ArgumentNullException(nameof(target));
        if (options is null)
            throw new ArgumentNullException(nameof(options));
        if (valueNumberingOptions is null)
            throw new ArgumentNullException(nameof(valueNumberingOptions));

        if (!options.EnableConstantFolding &&
            !options.EnableCopyPropagation &&
            !options.EnableBranchFolding &&
            !options.EnableDeadCodeElimination &&
            !options.EnableCommonSubexpressionElimination &&
            !options.EnableLoopInvariantCodeMotion &&
            !options.EnableInductionVariables &&
            !options.EnableAssertionPropagation &&
            !options.EnableRangeAnalysis &&
            !options.EnableAutoVectorization)
        {
            return function;
        }

        var current = function;
        for (var i = 0; i < options.MaxIterations; i++)
        {
            var pass = new Pass(current, target, options, valueNumberingOptions);
            var next = pass.Run();
            if (!pass.Changed)
                break;

            current = next;
        }

        var hoisted = LoopInvariantCodeMotion.Optimize(current, target, options, valueNumberingOptions);
        GimpleFunctionAnnotations branched = RedundantBranchOptimization.Optimize(hoisted, target, options, valueNumberingOptions);
        if (!ReferenceEquals(branched, current))
            current = new Pass(branched, target, options, valueNumberingOptions).Run();

        GimpleFunctionAnnotations asserted = AssertionPropagation.Optimize(current, options, valueNumberingOptions, out AssertionTable? assertions);
        GimpleFunctionAnnotations ranged = RangeAnalysis.Optimize(asserted, target, options, valueNumberingOptions, assertions, out ValueRangeTable? ranges);
        GimpleFunctionAnnotations vectorized = AutoVectorization.Optimize(ranged, target, options, valueNumberingOptions);
        GimpleFunctionAnnotations induced = InductionVariables.Optimize(vectorized, target, options, valueNumberingOptions,
            ReferenceEquals(vectorized, ranged) ? ranges : null);
        return ReferenceEquals(induced, current)
            ? current
            : new Pass(induced, target, options, valueNumberingOptions).Run();
    }

    private sealed partial class Pass
    {
        private readonly GimpleFunctionAnnotations _function;
        private readonly TargetInfo _target;
        private readonly SsaOptimizationOptions _options;
        private readonly ValueNumberingOptions _valueNumberingOptions;
        private readonly Dictionary<GimpleName, GimpleName> _copies = new();
        private readonly Dictionary<GimpleName, GimpleConstantValue> _constants = new();
        private readonly Dictionary<int, List<GimpleName>> _representativesByValueNumber = new();
        private readonly Dictionary<GimpleName, int> _useCounts = new();
        private readonly Dictionary<GimpleName, int> _phiUserCounts = new();
        private readonly Dictionary<GimpleName, int> _definitionOrder = new();
        private readonly Dictionary<ControlFlowBlock, int> _dominatorDepths = new();
        private readonly Dictionary<GimpleDefinition, GimpleDefinition> _definitionMap = new();
        private readonly HashSet<GimpleDefinition> _removedDefinitions = new();
        private readonly List<GimpleUse> _uses = new();

        public bool Changed { get; private set; }

        public Pass(
            GimpleFunctionAnnotations function,
            TargetInfo target,
            SsaOptimizationOptions options,
            ValueNumberingOptions valueNumberingOptions)
        {
            _function = function;
            _target = target;
            _options = options;
            _valueNumberingOptions = valueNumberingOptions;
            IndexUseCounts();
            IndexDefinitionOrder();
            IndexDominatorDepths();
            if (_options.EnableCommonSubexpressionElimination)
                FindCommonSubexpressions();
        }

        private void IndexUseCounts()
        {
            foreach (var use in _function.Uses)
            {
                if (use.Name.Variable.Kind == GimpleVariableKind.Memory)
                    continue;

                _useCounts.TryGetValue(use.Name, out var count);
                _useCounts[use.Name] = count + 1;
            }

            var phiInputs = new HashSet<GimpleName>();
            foreach (var block in _function.Blocks)
            {
                foreach (var phi in block.Phis)
                {
                    phiInputs.Clear();
                    foreach (var operand in phi.Operands)
                    {
                        if (operand.Name is not GimpleName name || name.Variable.Kind == GimpleVariableKind.Memory)
                            continue;

                        _useCounts.TryGetValue(name, out var count);
                        _useCounts[name] = count + 1;
                        if (phiInputs.Add(name))
                            _phiUserCounts[name] = _phiUserCounts.GetValueOrDefault(name) + 1;
                    }
                }
            }
        }

        private void IndexDefinitionOrder()
        {
            foreach (var definition in _function.Definitions)
            {
                if (definition.Kind == GimpleDefinitionKind.Entry)
                    _definitionOrder[definition.Name] = -2;
                else if (definition.Kind == GimpleDefinitionKind.Phi)
                    _definitionOrder[definition.Name] = -1;
            }

            foreach (var block in _function.Blocks)
            {
                for (var instructionIndex = 0; instructionIndex < block.Statements.Length; instructionIndex++)
                {
                    foreach (var definition in block.Statements[instructionIndex].Definitions)
                        _definitionOrder[definition.Name] = instructionIndex;
                }
            }
        }

        private void IndexDominatorDepths()
        {
            foreach (var block in _function.ControlFlowFunction.ReversePostOrder)
            {
                if (!block.IsReachable || block.IsExit)
                    continue;

                _dominatorDepths[block] = block.ImmediateDominator is null || ReferenceEquals(block.ImmediateDominator, block)
                    ? 0
                    : (_dominatorDepths.TryGetValue(block.ImmediateDominator, out var parentDepth) ? parentDepth + 1 : 0);
            }
        }

        public GimpleFunctionAnnotations Run()
        {
            var blocksByControlFlowBlock = new Dictionary<ControlFlowBlock, GimpleBlockAnnotations>();

            foreach (var controlFlowBlock in _function.ControlFlowFunction.ReversePostOrder)
            {
                if (controlFlowBlock.IsExit || !controlFlowBlock.IsReachable)
                    continue;

                if (!_function.TryGetBlock(controlFlowBlock, out var block) || block is null)
                    continue;

                var rewrittenPhis = RewritePhis(block);
                var rewrittenInstructions = RewriteInstructions(block);
                blocksByControlFlowBlock[controlFlowBlock] = new GimpleBlockAnnotations(controlFlowBlock, rewrittenPhis, rewrittenInstructions);
            }

            var blocks = ImmutableArray.CreateBuilder<GimpleBlockAnnotations>();
            foreach (var block in _function.Blocks)
            {
                if (blocksByControlFlowBlock.TryGetValue(block.ControlFlowBlock, out var rewritten))
                {
                    blocks.Add(rewritten);
                    continue;
                }

                blocks.Add(block);
            }

            var blockArray = blocks.ToImmutable();
            if (_options.EnableDeadCodeElimination)
                blockArray = EliminateDeadCode(blockArray);

            if (!Changed)
                return _function;

            RebuildUsesFromBlocks(blockArray);
            var definitions = RewriteDefinitionList();

            return new GimpleFunctionAnnotations(
                _function.ControlFlowFunction,
                _function.MemoryVariable,
                _function.Variables,
                blockArray,
                definitions,
                _uses.ToImmutableArray(),
                _function.Problems,
                CreateUndefinedNameMap(),
                _valueNumberingOptions,
                _target);
        }

        private ImmutableArray<GimpleDefinition> RewriteDefinitionList()
        {
            var definitions = ImmutableArray.CreateBuilder<GimpleDefinition>(_function.Definitions.Length);
            foreach (var definition in _function.Definitions)
            {
                if (_removedDefinitions.Contains(definition))
                    continue;

                if (_definitionMap.TryGetValue(definition, out var replacement))
                {
                    if (!_removedDefinitions.Contains(replacement))
                        definitions.Add(replacement);
                }
                else
                {
                    definitions.Add(definition);
                }
            }

            return definitions.ToImmutable();
        }

        private void RebuildUsesFromBlocks(ImmutableArray<GimpleBlockAnnotations> blocks)
        {
            _uses.Clear();
            foreach (var block in blocks)
            {
                foreach (var instruction in block.Statements)
                {
                    foreach (var use in instruction.Uses)
                        _uses.Add(use);
                }
            }
        }

        private ImmutableArray<GimpleBlockAnnotations> EliminateDeadCode(ImmutableArray<GimpleBlockAnnotations> blocks)
        {
            var instructionByDefinition = new Dictionary<GimpleName, GimpleStatementAnnotations>();
            var phiByResult = new Dictionary<GimpleName, GimplePhi>();
            var declarationsBySymbol = new Dictionary<Symbol, List<GimpleStatementAnnotations>>();

            foreach (var block in blocks)
            {
                foreach (var phi in block.Phis)
                    phiByResult[phi.Result] = phi;

                foreach (var instruction in block.Statements)
                {
                    foreach (var definition in instruction.Definitions)
                        instructionByDefinition[definition.Name] = instruction;

                    if (instruction.Statement is GimpleDeclarationStatement declaration && declaration.Symbol is not null)
                    {
                        if (!declarationsBySymbol.TryGetValue(declaration.Symbol, out var declarations))
                        {
                            declarations = new List<GimpleStatementAnnotations>();
                            declarationsBySymbol.Add(declaration.Symbol, declarations);
                        }

                        declarations.Add(instruction);
                    }
                }
            }

            var liveInstructions = new HashSet<GimpleStatementAnnotations>();
            var livePhis = new HashSet<GimplePhi>();
            var workList = new Queue<GimpleName>();

            foreach (var block in blocks)
            {
                foreach (var phi in block.Phis)
                {
                    if (phi.Result.Variable.Kind == GimpleVariableKind.Memory)
                        MarkPhiLive(phi, livePhis, workList);
                }

                foreach (var instruction in block.Statements)
                {
                    if (!IsRemovableInstruction(instruction))
                        MarkInstructionLive(instruction, liveInstructions, workList);
                }
            }

            while (workList.Count != 0)
            {
                var name = workList.Dequeue();
                if (name.IsUndefined)
                    continue;

                if (phiByResult.TryGetValue(name, out var phi))
                {
                    MarkPhiLive(phi, livePhis, workList);
                    continue;
                }

                if (instructionByDefinition.TryGetValue(name, out var instruction))
                    MarkInstructionLive(instruction, liveInstructions, workList);
            }

            var referencedSymbols = new HashSet<Symbol>();
            foreach (var instruction in liveInstructions)
                SymbolCollector.Collect(instruction.Statement, referencedSymbols);

            foreach (var symbol in referencedSymbols)
            {
                if (!declarationsBySymbol.TryGetValue(symbol, out var declarations))
                    continue;

                foreach (var declaration in declarations)
                    MarkInstructionLive(declaration, liveInstructions, workList);
            }

            var result = ImmutableArray.CreateBuilder<GimpleBlockAnnotations>(blocks.Length);
            foreach (var block in blocks)
            {
                var phisChanged = false;
                var phis = ImmutableArray.CreateBuilder<GimplePhi>(block.Phis.Length);
                foreach (var phi in block.Phis)
                {
                    if (phi.Result.Variable.Kind == GimpleVariableKind.Memory || livePhis.Contains(phi))
                    {
                        phis.Add(phi);
                        continue;
                    }

                    RemovePhiDefinition(phi);
                    phisChanged = true;
                }

                var instructionsChanged = false;
                var instructions = ImmutableArray.CreateBuilder<GimpleStatementAnnotations>(block.Statements.Length);
                foreach (var instruction in block.Statements)
                {
                    if (!IsRemovableInstruction(instruction) || liveInstructions.Contains(instruction))
                    {
                        instructions.Add(instruction);
                        continue;
                    }

                    RemoveInstructionDefinitions(instruction);
                    instructionsChanged = true;
                }

                if (phisChanged || instructionsChanged)
                {
                    Changed = true;
                    result.Add(new GimpleBlockAnnotations(block.ControlFlowBlock, phis.ToImmutable(), instructions.ToImmutable()));
                }
                else
                {
                    result.Add(block);
                }
            }

            return result.ToImmutable();
        }

        private static bool IsRemovableInstruction(GimpleStatementAnnotations instruction)
        {
            if (instruction.Statement.IsTerminator)
                return false;

            if ((instruction.Flags & (GimpleStatementFlags.ReadsMemory | GimpleStatementFlags.WritesMemory | GimpleStatementFlags.ContainsCall)) != 0)
                return false;

            if (instruction.Statement is GimpleDeclarationStatement or GimpleNopStatement)
                return true;

            if (instruction.Definitions.Length == 0 || instruction.Statement is GimpleLandingPadStatement)
                return false;

            if (instruction.MemoryInput is not null || instruction.MemoryOutput is not null)
                return false;

            foreach (var definition in instruction.Definitions)
            {
                if (definition.Name.Variable.Kind == GimpleVariableKind.Memory)
                    return false;
            }

            return true;
        }

        private static void MarkInstructionLive(
            GimpleStatementAnnotations instruction,
            HashSet<GimpleStatementAnnotations> liveInstructions,
            Queue<GimpleName> workList)
        {
            if (!liveInstructions.Add(instruction))
                return;

            foreach (var use in instruction.Uses)
            {
                if (use.Kind != GimpleUseKind.Memory && use.Name.Variable.Kind != GimpleVariableKind.Memory)
                    workList.Enqueue(use.Name);
            }
        }

        private static void MarkPhiLive(
            GimplePhi phi,
            HashSet<GimplePhi> livePhis,
            Queue<GimpleName> workList)
        {
            if (!livePhis.Add(phi))
                return;

            foreach (var operand in phi.Operands)
            {
                if (operand.Name is GimpleName name && name.Variable.Kind != GimpleVariableKind.Memory)
                    workList.Enqueue(name);
            }
        }

        private void RemoveInstructionDefinitions(GimpleStatementAnnotations instruction)
        {
            foreach (var definition in instruction.Definitions)
                _removedDefinitions.Add(definition);
        }

        private void RemovePhiDefinition(GimplePhi phi)
        {
            if (_function.TryGetDefinition(phi.Result, out var definition) && definition is not null)
                _removedDefinitions.Add(definition);
        }

        private static ImmutableArray<GimpleOperandInfo> PruneExpressionsForStatement(
            GimpleStatement statement,
            ImmutableArray<GimpleOperandInfo> expressions)
        {
            return statement switch
            {
                GimpleGotoStatement => ImmutableArray<GimpleOperandInfo>.Empty,
                GimpleReturnStatement gimpleReturn when gimpleReturn.Expression is null => ImmutableArray<GimpleOperandInfo>.Empty,
                _ => expressions,
            };
        }

        private Dictionary<GimpleVariable, GimpleName> CreateUndefinedNameMap()
        {
            var result = new Dictionary<GimpleVariable, GimpleName>();
            foreach (var variable in _function.Variables)
                result[variable] = _function.GetUndefinedName(variable);
            return result;
        }

        private ImmutableArray<GimplePhi> RewritePhis(GimpleBlockAnnotations block)
        {
            if (block.Phis.Length == 0)
                return ImmutableArray<GimplePhi>.Empty;

            var phis = ImmutableArray.CreateBuilder<GimplePhi>(block.Phis.Length);
            foreach (var phi in block.Phis)
            {
                var operands = ImmutableArray.CreateBuilder<GimplePhiOperand>(phi.Operands.Length);
                var changed = false;
                foreach (var operand in phi.Operands)
                {
                    var value = operand.Name is GimpleName name ? RewritePhiInput(name, operand.Predecessor) : operand.Value;
                    if (!ReferenceEquals(value, operand.Value))
                        changed = true;

                    operands.Add(new GimplePhiOperand(operand.Edge, value));
                }

                var rewritten = changed
                    ? new GimplePhi(phi.Ordinal, phi.Block, phi.Variable, phi.Result, operands.ToImmutable())
                    : phi;

                if (changed)
                    Changed = true;

                phis.Add(rewritten);

                if (_options.EnableConstantFolding && TryGetPhiConstant(rewritten, out var phiConstant))
                    AddConstant(phi.Result, phiConstant);

                if (_options.EnableCopyPropagation &&
                    (TryGetTrivialPhiCopy(rewritten, out var copy) || TryGetValueNumberPhiCopy(rewritten, out copy)))
                {
                    AddCopy(phi.Result, copy);
                }
                else if (_options.EnableCopyPropagation)
                {
                    TryAddValueNumberCopy(phi.Result, block.ControlFlowBlock);
                }
            }

            return phis.ToImmutable();
        }

        // A constant feeding one phi goes onto its edge and its definition dies, one feeding several stays a name serving their web
        private GimpleValue RewritePhiInput(GimpleName name, ControlFlowBlock predecessor)
        {
            var feedsOnePhi = _phiUserCounts.GetValueOrDefault(name) < 2;
            if (_options.EnableCopyPropagation)
                name = ResolveCopyForBlock(name, predecessor);

            if (feedsOnePhi && _phiUserCounts.GetValueOrDefault(name) < 2 && _options.EnableConstantFolding && CanReplaceNameWithConstant(name))
            {
                if (_constants.TryGetValue(name, out var constant) && GimplePhiOperand.CanCarry(constant.Value))
                    return constant;
                if (_function.ValueNumbering.TryGetConstantValue(name, out var numberedConstant) && GimplePhiOperand.CanCarry(numberedConstant))
                    return new GimpleConstantValue(numberedConstant, name.Type);
            }

            if (_options.EnableCopyPropagation && TryGetValueNumberRepresentative(name, predecessor, out var representative))
                name = representative;

            return name;
        }

        private ImmutableArray<GimpleStatementAnnotations> RewriteInstructions(GimpleBlockAnnotations block)
        {
            if (block.Statements.Length == 0)
                return ImmutableArray<GimpleStatementAnnotations>.Empty;

            var instructions = ImmutableArray.CreateBuilder<GimpleStatementAnnotations>(block.Statements.Length);
            foreach (var instruction in block.Statements)
            {
                var rewritten = RewriteInstruction(instruction);
                instructions.Add(rewritten);
                AnalyzeInstructionDefinition(rewritten);
            }

            return instructions.ToImmutable();
        }

        private GimpleStatementAnnotations RewriteInstruction(GimpleStatementAnnotations instruction)
        {
            var expressions = ImmutableArray.CreateBuilder<GimpleOperandInfo>(instruction.Operands.Length);
            foreach (var expression in instruction.Operands)
                expressions.Add(RewriteExpression(expression, instruction.Block, instruction.Statement));

            var rewrittenExpressions = expressions.ToImmutable();
            GimpleStatement newStatement;
            if (_commonAssignments.TryGetValue(instruction, out var replacement) && instruction.Statement is GimpleAssignStatement assign)
            {
                rewrittenExpressions = ImmutableArray.Create(RewriteExpression(replacement, instruction.Block, instruction.Statement));
                newStatement = GimpleAssignStatement.Single(assign.Lhs, GimpleNameMaterializer.MaterializeValue(rewrittenExpressions[0]), assign.Syntax);
            }
            else
            {
                newStatement = MaterializeStatement(instruction.Statement, instruction, ref rewrittenExpressions);
            }
            var expressionArray = PruneExpressionsForStatement(newStatement, rewrittenExpressions);
            var definitions = ImmutableArray.CreateBuilder<GimpleDefinition>(instruction.Definitions.Length);
            foreach (var definition in instruction.Definitions)
            {
                var rewrittenDefinition = ReferenceEquals(newStatement, definition.Statement)
                    ? definition
                    : new GimpleDefinition(
                        definition.Name,
                        definition.Kind,
                        definition.Block,
                        newStatement,
                        definition.Target,
                        definition.Parameter);

                definitions.Add(rewrittenDefinition);
                if (!ReferenceEquals(rewrittenDefinition, definition))
                {
                    _definitionMap[definition] = rewrittenDefinition;
                    Changed = true;
                }
            }

            var flags = TranslateFlags(expressionArray);
            if (instruction.MemoryOutput is not null)
                flags |= GimpleStatementFlags.WritesMemory;
            if ((instruction.Flags & GimpleStatementFlags.ContainsCall) != 0)
                flags |= GimpleStatementFlags.ContainsCall;
            if (newStatement is GimpleCallStatement)
                flags |= instruction.Flags & GimpleStatementFlags.ReadsMemory;
            if (newStatement is GimpleVectorStatement vector)
                flags |= vector.Operation is VectorOperation.Load or VectorOperation.MaskedLoad ? GimpleStatementFlags.ReadsMemory
                    : vector.Operation == VectorOperation.Store ? GimpleStatementFlags.WritesMemory : GimpleStatementFlags.None;
            if (newStatement is GimpleAsmStatement)
                flags |= GimpleStatementFlags.ReadsMemory | GimpleStatementFlags.WritesMemory | GimpleStatementFlags.ContainsCall;

            var uses = ImmutableArray.CreateBuilder<GimpleUse>();
            CollectUses(expressionArray, instruction.Block, newStatement, uses);

            var memoryInput = instruction.MemoryInput;
            if (memoryInput is not null && (flags & (GimpleStatementFlags.ReadsMemory | GimpleStatementFlags.WritesMemory)) != 0)
            {
                var memoryUse = new GimpleUse(memoryInput, GimpleUseKind.Memory, instruction.Block, newStatement, value: null);
                uses.Add(memoryUse);
                _uses.Add(memoryUse);
            }
            else if (memoryInput is not null)
            {
                Changed = true;
                memoryInput = null;
            }

            var memoryOutput = (flags & GimpleStatementFlags.WritesMemory) != 0 ? instruction.MemoryOutput : null;
            if (!ReferenceEquals(memoryOutput, instruction.MemoryOutput))
                Changed = true;

            var rewritten = new GimpleStatementAnnotations(
                instruction.Ordinal,
                instruction.Block,
                newStatement,
                instruction.InputStatement,
                expressionArray,
                uses.ToImmutable(),
                definitions.ToImmutable(),
                memoryInput,
                memoryOutput,
                flags);

            if (!ReferenceEquals(newStatement, instruction.Statement) ||
                !ReferenceEquals(memoryInput, instruction.MemoryInput) ||
                !ReferenceEquals(memoryOutput, instruction.MemoryOutput) ||
                flags != instruction.Flags ||
                !SameExpressions(instruction.Operands, expressionArray))
            {
                Changed = true;
            }

            return rewritten;
        }

        private GimpleOperandInfo RewriteExpression(
            GimpleOperandInfo expression,
            ControlFlowBlock useBlock,
            GimpleStatement statement)
        {
            if (_commonOperands.TryGetValue(expression, out var common))
            {
                Changed = true;
                expression = common;
            }
            if (expression.Name is not null)
            {
                if (expression.IsAddress)
                    return expression;

                var name = expression.Name;
                if (_options.EnableCopyPropagation)
                    name = ResolveCopyForBlock(name, useBlock);

                if (_options.EnableConstantFolding &&
                    CanReplaceNameWithConstant(name) &&
                    _constants.TryGetValue(name, out var constant))
                {
                    Changed = true;
                    return CreateConstantExpression(CloneConstant(constant, expression.Original.Syntax));
                }

                if (_options.EnableConstantFolding &&
                    CanReplaceNameWithConstant(name) &&
                    _function.ValueNumbering.TryGetConstantValue(name, out var numberedConstant))
                {
                    Changed = true;
                    return CreateConstantExpression(new GimpleConstantValue(numberedConstant, name.Type, expression.Original.Syntax));
                }

                if (_options.EnableCopyPropagation && TryGetValueNumberRepresentative(name, useBlock, out var representative))
                    name = representative;

                if (!ReferenceEquals(name, expression.Name))
                {
                    Changed = true;
                    return CreateNameExpression(name, name, expression.Role);
                }

                return expression;
            }

            if (expression.Children.Length == 0)
                return expression;

            var children = ImmutableArray.CreateBuilder<GimpleOperandInfo>(expression.Children.Length);
            var changed = false;
            foreach (var child in expression.Children)
            {
                var rewrittenChild = RewriteExpression(child, useBlock, statement);
                if (!ReferenceEquals(rewrittenChild, child))
                    changed = true;
                children.Add(rewrittenChild);
            }

            var childArray = children.ToImmutable();
            if (!changed)
                return expression;

            Changed = true;
            return CreateCompositeExpression(expression.Original, childArray, expression.Role);
        }

        private GimpleStatement MaterializeStatement(
            GimpleStatement statement,
            GimpleStatementAnnotations instruction,
            ref ImmutableArray<GimpleOperandInfo> expressions)
        {
            switch (statement)
            {
                case GimpleAssignStatement assign:
                    return MaterializeAssign(assign, instruction, ref expressions);

                case GimpleVectorStatement vector:
                    return GimpleNameMaterializer.MaterializeStatement(vector, expressions, instruction.Definitions);

                case GimpleCallStatement call:
                    return MaterializeCall(call, instruction, expressions);

                case GimpleCondStatement conditional:
                    return MaterializeCond(conditional, instruction.Block, ref expressions);

                case GimpleSwitchStatement switchStatement:
                    if (expressions.Length >= 1 && TryMaterializeValue(expressions[0], out var switchValue))
                    {
                        if (_options.EnableBranchFolding &&
                            TryGetConstant(expressions[0], out var switchConstant) &&
                            TryGetSwitchTarget(switchStatement, switchConstant, out var target))
                        {
                            return new GimpleGotoStatement(target, statement.Syntax);
                        }

                        return ReferenceEquals(switchValue, switchStatement.Expression)
                            ? statement
                            : new GimpleSwitchStatement(switchValue, switchStatement.Cases, switchStatement.DefaultLabel, statement.Syntax);
                    }
                    break;

                case GimpleIndirectGotoStatement indirectGoto:
                    if (expressions.Length >= 1 && TryMaterializeValue(expressions[0], out GimpleValue targetValue))
                    {
                        if (_options.EnableBranchFolding && TryGetConstant(expressions[0], out GimpleConstantValue targetConstant) &&
                            targetConstant.Value is GimpleLabelAddress address && indirectGoto.Targets.Contains(address.Label))
                            return new GimpleGotoStatement(address.Label, statement.Syntax);

                        return indirectGoto.WithTarget(targetValue);
                    }
                    break;

                case GimpleResumeStatement resume:
                    if (expressions.Length >= 1 && TryMaterializeValue(expressions[0], out GimpleValue exception))
                        return resume.WithException(exception);
                    break;

                case GimpleReturnStatement returnStatement when returnStatement.Expression is not null:
                    if (expressions.Length >= 1 && TryMaterializeValue(expressions[0], out var returnValue))
                    {
                        return ReferenceEquals(returnValue, returnStatement.Expression)
                            ? statement
                            : new GimpleReturnStatement(returnStatement.Function, returnValue, statement.Syntax);
                    }
                    break;
            }

            return statement;
        }

        /// <summary>Rebuilds an assignment from rewritten operands, folding the computation when possible</summary>
        private GimpleStatement MaterializeAssign(
            GimpleAssignStatement assign,
            GimpleStatementAnnotations instruction,
            ref ImmutableArray<GimpleOperandInfo> expressions)
        {
            var start = GetRhsOperandStart(instruction);
            if (assign.Operands.Length == 0 || start + assign.Operands.Length > expressions.Length)
                return assign;
            GimplePlace lhs = start == 1 ? MaterializeStoreTarget(assign.Lhs, expressions[0]) : assign.Lhs;

            var operands = ImmutableArray.CreateBuilder<GimpleOperandInfo>(assign.Operands.Length);
            for (var i = 0; i < assign.Operands.Length; i++)
                operands.Add(expressions[start + i]);

            var operandArray = operands.ToImmutable();
            if (_options.EnableConstantFolding && TryFoldAssign(assign, operandArray, out var folded))
            {
                Changed = true;
                expressions = ReplaceRhsExpressions(expressions, start, assign.Operands.Length, ImmutableArray.Create(folded));
                return GimpleAssignStatement.Single(lhs, GimpleNameMaterializer.MaterializeValue(folded), assign.Syntax);
            }

            if (_options.EnableConstantFolding && TryReassociateConstants(assign, operandArray, out GimpleAssignStatement reassociated, out ImmutableArray<GimpleOperandInfo> reassociatedOperands))
            {
                Changed = true;
                expressions = ReplaceRhsExpressions(expressions, start, assign.Operands.Length, reassociatedOperands);
                return reassociated;
            }

            if (_options.EnableConstantFolding && TryFormRotate(assign, operandArray, out var rotate, out var rotateOperands))
            {
                Changed = true;
                expressions = ReplaceRhsExpressions(expressions, start, assign.Operands.Length, rotateOperands);
                return rotate;
            }

            var values = ImmutableArray.CreateBuilder<GimpleValue>(operandArray.Length);
            bool changed = !ReferenceEquals(lhs, assign.Lhs);
            for (var i = 0; i < operandArray.Length; i++)
            {
                var value = GimpleNameMaterializer.MaterializeValue(operandArray[i]);
                changed |= !ReferenceEquals(value, assign.Operands[i]);
                values.Add(value);
            }

            if (NeedsCommutativeSwap(assign, values))
            {
                (values[0], values[1]) = (values[1], values[0]);
                expressions = ReplaceRhsExpressions(
                    expressions,
                    start,
                    2,
                    ImmutableArray.Create(operandArray[1], operandArray[0]));
                changed = true;
            }

            return changed ? assign.WithOperands(lhs, values.ToImmutable()) : assign;
        }

        // A copy propagated into the place a store writes reaches only its operand, so the statement is rebuilt where the names part
        private static GimplePlace MaterializeStoreTarget(GimplePlace target, GimpleOperandInfo expression)
        {
            var current = new List<GimpleName>();
            CollectNames(expression, current);
            var written = new List<GimpleName>();
            CollectNames(target, written);
            return current.SequenceEqual(written) ? target : GimpleNameMaterializer.MaterializeValue(expression) as GimplePlace ?? target;
        }

        private static void CollectNames(GimpleOperandInfo expression, List<GimpleName> names)
        {
            if (expression.Name is not null && expression.IsAddress)
            {
                CollectNames(expression.Original, names);
                return;
            }
            if (expression.Name is not null)
            {
                names.Add(expression.Name);
                return;
            }
            foreach (GimpleOperandInfo child in expression.Children)
                CollectNames(child, names);
        }

        private static void CollectNames(GimpleValue? value, List<GimpleName> names)
        {
            switch (value)
            {
                case GimpleName name:
                    names.Add(name);
                    break;
                case GimpleMemberAccessExpression member:
                    CollectNames(member.Expression, names);
                    break;
                case GimpleElementAccessExpression element:
                    CollectNames(element.Expression, names);
                    CollectNames(element.Index, names);
                    break;
                case GimpleIndirectExpression indirect:
                    CollectNames(indirect.Address, names);
                    break;
                case GimpleAddressOfExpression address:
                    CollectNames(address.Target, names);
                    break;
                case GimpleUnaryExpression unary:
                    CollectNames(unary.Operand, names);
                    break;
                case GimpleBinaryExpression binary:
                    CollectNames(binary.Left, names);
                    CollectNames(binary.Right, names);
                    break;
                case GimpleConversionExpression conversion:
                    CollectNames(conversion.Operand, names);
                    break;
                case GimpleCastExpression cast:
                    CollectNames(cast.Operand, names);
                    break;
            }
        }

        /// <summary>
        /// Reports an operand order that every backend reads worse than its mirror. A literal on the
        /// left hides the shift, the lea and the immediate encodings behind a materialized constant,
        /// because each target looks for the constant in the second operand only.
        /// </summary>
        private bool NeedsCommutativeSwap(GimpleAssignStatement assign, ImmutableArray<GimpleValue>.Builder values)
            => values.Count == 2 &&
                values[0] is GimpleConstantValue &&
                values[1] is not GimpleConstantValue &&
                _valueNumberingOptions.CanonicalizesCommutative(
                    assign.Subcode,
                    assign.Operands[0].Type,
                    assign.Operands[1].Type);

        private static GimpleStatement MaterializeCall(
            GimpleCallStatement call,
            GimpleStatementAnnotations instruction,
            ImmutableArray<GimpleOperandInfo> expressions)
        {
            var hasLhsAddress = call.Lhs is not null && GetPrimaryDefinition(instruction) is null;
            var start = hasLhsAddress ? 1 : 0;
            if (start + call.Arguments.Length + 1 > expressions.Length)
                return call;

            var function = GimpleNameMaterializer.MaterializeValue(expressions[start]);
            var arguments = ImmutableArray.CreateBuilder<GimpleValue>(call.Arguments.Length);
            var changed = !ReferenceEquals(function, call.Function);
            for (var i = 0; i < call.Arguments.Length; i++)
            {
                var argument = GimpleNameMaterializer.MaterializeValue(expressions[start + 1 + i]);
                changed |= !ReferenceEquals(argument, call.Arguments[i]);
                arguments.Add(argument);
            }

            return changed ? call.WithOperands(call.Lhs, function, arguments.ToImmutable()) : call;
        }

        /// <summary>Rebuilds a branch, resolving it to a jump when the comparison is decided</summary>
        private GimpleStatement MaterializeCond(GimpleCondStatement conditional, ControlFlowBlock block, ref ImmutableArray<GimpleOperandInfo> expressions)
        {
            if (_options.EnableBranchFolding && ReferenceEquals(conditional.WhenTrue, conditional.WhenFalse))
                return new GimpleGotoStatement(conditional.WhenTrue, conditional.Syntax);

            if (expressions.Length < 2)
                return conditional;

            if (_options.EnableCopyPropagation && TryForwardComparison(conditional, block, ref expressions) is GimpleCondStatement forwarded)
                conditional = forwarded;

            if (_options.EnableBranchFolding &&
                TryGetConstant(expressions[0], out var leftConstant) &&
                TryGetConstant(expressions[1], out var rightConstant) &&
                TryGetIntegerConstant(leftConstant, out var leftValue, out var leftInfo) &&
                TryGetIntegerConstant(rightConstant, out var rightValue, out _) &&
                TryCompareIntegers(leftValue, rightValue, leftInfo, conditional.Code, out var truth))
            {
                return new GimpleGotoStatement(truth ? conditional.WhenTrue : conditional.WhenFalse, conditional.Syntax);
            }

            var left = GimpleNameMaterializer.MaterializeValue(expressions[0]);
            var right = GimpleNameMaterializer.MaterializeValue(expressions[1]);
            // A constant is compared from the right, where every target encodes it as an immediate
            if (left is GimpleConstantValue && right is not GimpleConstantValue &&
                conditional.Code is GimpleTreeCode.LtExpr or GimpleTreeCode.LeExpr or GimpleTreeCode.GtExpr or GimpleTreeCode.GeExpr or
                    GimpleTreeCode.EqExpr or GimpleTreeCode.NeExpr)
            {
                expressions = expressions.SetItem(0, expressions[1]).SetItem(1, expressions[0]);
                Changed = true;
                return conditional.WithOperands(AssertionTable.Swap(conditional.Code), right, left);
            }
            return ReferenceEquals(left, conditional.Lhs) && ReferenceEquals(right, conditional.Rhs)
                ? conditional
                : conditional.WithOperands(conditional.Code, left, right);
        }

        private const int MaxForwardedComparisonDistance = 8;

        // Moving only down a path without joins keeps the comparison out of loops, and a floating one is not inverted for NaN
        private GimpleCondStatement? TryForwardComparison(GimpleCondStatement conditional, ControlFlowBlock block,
            ref ImmutableArray<GimpleOperandInfo> expressions)
        {
            if (conditional.Code is not (GimpleTreeCode.NeExpr or GimpleTreeCode.EqExpr) || !IsZero(expressions[1]) ||
                expressions[0].Name is not GimpleName name || !ReferenceEquals(conditional.Lhs, name) || !IsIntegerLike(name.Type) ||
                !_useCounts.TryGetValue(name, out int uses) || uses != 1 ||
                !_function.TryGetDefinition(name, out GimpleDefinition? definition) || definition is null || definition.Block is null ||
                definition.Statement is not GimpleAssignStatement assign || assign.RhsClass != GimpleRhsClass.Binary ||
                ScalarEvolution.Invert(assign.Subcode) == GimpleTreeCode.None ||
                !TryCreateComparedOperand(assign.Op1, out GimpleOperandInfo left) || !TryCreateComparedOperand(assign.Op2, out GimpleOperandInfo right))
                return null;

            GimpleTreeCode code = conditional.Code == GimpleTreeCode.NeExpr ? assign.Subcode
                : IsIntegerLike(left.Original.Type) || IsPointerLike(left.Original.Type) ? ScalarEvolution.Invert(assign.Subcode)
                : GimpleTreeCode.None;
            if (code == GimpleTreeCode.None || !FollowsWithoutJoin(definition.Block, block))
                return null;

            expressions = ImmutableArray.Create(RewriteExpression(left, block, conditional), RewriteExpression(right, block, conditional));
            Changed = true;
            return conditional.WithOperands(code, GimpleNameMaterializer.MaterializeValue(expressions[0]),
                GimpleNameMaterializer.MaterializeValue(expressions[1]));
        }

        private static bool TryCreateComparedOperand(GimpleValue? value, out GimpleOperandInfo expression)
        {
            switch (value)
            {
                case GimpleName name when !name.IsUndefined && name.Variable.Kind != GimpleVariableKind.Memory:
                    expression = CreateNameExpression(name, name, GimpleOperandRole.Value);
                    return true;
                case GimpleConstantValue constant:
                    expression = CreateConstantExpression(constant);
                    return true;
                default:
                    expression = null!;
                    return false;
            }
        }

        private static bool FollowsWithoutJoin(ControlFlowBlock definingBlock, ControlFlowBlock block)
        {
            ControlFlowBlock current = block;
            for (int steps = 0; !ReferenceEquals(current, definingBlock); steps++)
            {
                if (steps == MaxForwardedComparisonDistance || current.Predecessors.Length != 1)
                    return false;
                current = current.Predecessors[0].Source;
            }

            return true;
        }

        private static ImmutableArray<GimpleOperandInfo> ReplaceRhsExpressions(
            ImmutableArray<GimpleOperandInfo> expressions,
            int start,
            int length,
            ImmutableArray<GimpleOperandInfo> replacement)
        {
            var builder = ImmutableArray.CreateBuilder<GimpleOperandInfo>(start + replacement.Length);
            for (var i = 0; i < start; i++)
                builder.Add(expressions[i]);

            builder.AddRange(replacement);
            for (var i = start + length; i < expressions.Length; i++)
                builder.Add(expressions[i]);

            return builder.ToImmutable();
        }

        private void AnalyzeInstructionDefinition(GimpleStatementAnnotations instruction)
        {
            var definition = GetPrimaryDefinition(instruction);
            if (definition is null)
                return;

            if (instruction.Statement is GimpleAssignStatement assign && assign.IsConstructor && IsScalarZeroFoldable(definition.Name.Type))
            {
                AddConstant(definition.Name, CreateZeroConstant(definition.Name.Type, instruction.Statement.Syntax));
                return;
            }

            if (_options.EnableConstantFolding &&
                _function.ValueNumbering.TryGetConstantValue(definition.Name, out var numberedConstant))
            {
                AddConstant(definition.Name, new GimpleConstantValue(numberedConstant, definition.Name.Type, instruction.Statement.Syntax));
                return;
            }

            if ((instruction.Flags & (GimpleStatementFlags.WritesMemory | GimpleStatementFlags.ContainsCall)) != 0)
                return;

            if (instruction.Statement is not GimpleAssignStatement gimpleAssign || gimpleAssign.RhsClass != GimpleRhsClass.Single)
            {
                if (_options.EnableCopyPropagation)
                    TryAddValueNumberCopy(definition.Name, instruction.Block);
                return;
            }

            if (!TryGetSingleRhsExpression(instruction, instruction.Operands, out var valueExpression))
                return;

            if (_options.EnableConstantFolding && TryGetConstant(valueExpression, out var constant))
            {
                AddConstant(definition.Name, CloneConstant(constant, instruction.Statement.Syntax));
                return;
            }

            if (_options.EnableCopyPropagation &&
                valueExpression.Name is not null &&
                !valueExpression.Name.IsUndefined &&
                valueExpression.Name.Variable.Kind != GimpleVariableKind.Memory &&
                SameRepresentation(valueExpression.Name.Type, definition.Name.Type))
            {
                AddCopy(definition.Name, valueExpression.Name);
                return;
            }

            if (_options.EnableCopyPropagation)
                TryAddValueNumberCopy(definition.Name, instruction.Block);
        }

        private void TryAddValueNumberCopy(GimpleName name, ControlFlowBlock useBlock)
        {
            if (!_options.EnableCopyPropagation)
                return;

            if (name.IsUndefined || name.Variable.Kind == GimpleVariableKind.Memory)
                return;

            if (!_function.ValueNumbering.TryGetValueNumber(name, out var valueNumber) || valueNumber is null)
                return;

            if (!CanUseValueNumberForCopy(valueNumber))
                return;

            if (TryGetValueNumberRepresentative(valueNumber, name, useBlock, out var representative) &&
                !ReferenceEquals(representative, name))
            {
                AddCopy(name, representative);
                return;
            }

            if (!_representativesByValueNumber.TryGetValue(valueNumber.Id, out var list))
            {
                list = new List<GimpleName>();
                _representativesByValueNumber.Add(valueNumber.Id, list);
            }

            if (!list.Contains(name))
                list.Add(name);
        }

        private bool TryGetValueNumberRepresentative(GimpleName name, ControlFlowBlock useBlock, out GimpleName representative)
        {
            representative = null!;

            if (!_function.ValueNumbering.TryGetValueNumber(name, out var valueNumber) || valueNumber is null)
                return false;

            if (!CanUseValueNumberForCopy(valueNumber))
                return false;

            return TryGetValueNumberRepresentative(valueNumber, name, useBlock, out representative);
        }

        private bool TryGetValueNumberRepresentative(
            ValueNumber valueNumber,
            GimpleName useName,
            ControlFlowBlock useBlock,
            out GimpleName representative)
        {
            representative = null!;

            if (!_representativesByValueNumber.TryGetValue(valueNumber.Id, out var candidates))
                return false;

            var bestScore = int.MinValue;
            for (var i = 0; i < candidates.Count; i++)
            {
                var candidate = ResolveCopyForBlock(candidates[i], useBlock);
                if (candidate.IsUndefined || candidate.Variable.Kind == GimpleVariableKind.Memory)
                    continue;

                if (ReferenceEquals(candidate, useName))
                    continue;

                if (!CanSubstituteName(useName, candidate))
                    continue;

                if (!CanUseNameAtBlock(candidate, useBlock))
                    continue;

                var score = ScoreCopyCandidate(useName, candidate, useBlock);
                if (score <= 0 || score <= bestScore)
                    continue;

                bestScore = score;
                representative = candidate;
            }

            return representative is not null;
        }

        private static bool CanUseValueNumberForCopy(ValueNumber valueNumber)
        {
            if (valueNumber.IsUnique || valueNumber.IsMemoryDependent)
                return false;

            return valueNumber.Kind is ValueNumberKind.Entry or ValueNumberKind.Constant or ValueNumberKind.Expression or ValueNumberKind.Phi;
        }

        private int ScoreCopyCandidate(GimpleName useName, GimpleName candidate, ControlFlowBlock useBlock)
        {
            var score = 1;

            if (useName.Variable.Kind == GimpleVariableKind.Temporary)
                score += 8;
            if (candidate.Variable.Kind == GimpleVariableKind.Temporary)
                score -= 8;

            if (ReferenceEquals(useName.Variable, candidate.Variable))
                score += 2;

            if (_useCounts.TryGetValue(candidate, out var useCount))
                score += Math.Min(useCount, 8);

            if (_function.TryGetDefinition(candidate, out var definition) && definition?.Block is not null)
            {
                if (ReferenceEquals(definition.Block, useBlock))
                    score += 8;

                if (_dominatorDepths.TryGetValue(definition.Block, out var depth))
                    score += Math.Min(depth, 16);
            }

            return score;
        }

        private GimpleName ResolveCopyForBlock(GimpleName name, ControlFlowBlock useBlock)
        {
            var current = name;
            var remaining = _copies.Count + 1;

            while (remaining-- > 0 && _copies.TryGetValue(current, out var next))
            {
                if (!CanUseNameAtBlock(next, useBlock))
                    break;

                current = next;
            }

            return current;
        }

        private void AddCopy(GimpleName destination, GimpleName source)
        {
            if (destination.IsUndefined || source.IsUndefined)
                return;
            if (destination.Variable.Kind == GimpleVariableKind.Memory || source.Variable.Kind == GimpleVariableKind.Memory)
                return;
            if (!CanSubstituteName(destination, source))
                return;
            if (ReferenceEquals(destination, source))
                return;

            if (_function.TryGetDefinition(destination, out var destinationDefinition) &&
                destinationDefinition is not null &&
                !CanUseNameAtDefinition(source, destinationDefinition))
            {
                return;
            }

            _copies[destination] = source;
        }

        private static bool CanSubstituteName(GimpleName destination, GimpleName source)
        {
            if (!SameRepresentation(destination.Type, source.Type))
                return false;

            if (IsVolatileOrAtomic(destination.Type) || IsVolatileOrAtomic(source.Type))
                return false;

            if (ReferenceEquals(destination.Variable, source.Variable))
                return true;

            return !HasExplicitRegister(destination) && !HasExplicitRegister(source);
        }

        private static bool HasExplicitRegister(GimpleName name)
            => name.Variable.Symbol is VariableSymbol variable && variable.ExplicitRegisterName is not null;

        private static bool CanReplaceNameWithConstant(GimpleName name)
            => !IsVolatileOrAtomic(name.Type) && !HasExplicitRegister(name);

        private void AddConstant(GimpleName destination, GimpleConstantValue constant)
        {
            if (destination.IsUndefined || destination.Variable.Kind == GimpleVariableKind.Memory)
                return;
            if (!CanReplaceNameWithConstant(destination) || !SameType(destination.Type, constant.Type))
                return;

            _constants[destination] = constant;
        }

        private bool CanUseNameAtDefinition(GimpleName name, GimpleDefinition destination)
        {
            if (!_function.TryGetDefinition(name, out var source) || source is null)
                return false;

            if (source.Kind == GimpleDefinitionKind.Undefined || source.Block is null || destination.Block is null)
                return false;

            if (!ReferenceEquals(source.Block, destination.Block))
                return source.Block.Dominates(destination.Block);

            if (!_definitionOrder.TryGetValue(name, out var sourceOrder) ||
                !_definitionOrder.TryGetValue(destination.Name, out var destinationOrder))
            {
                return false;
            }

            if (sourceOrder < 0 && destinationOrder < 0)
                return sourceOrder <= destinationOrder;

            return sourceOrder < destinationOrder;
        }

        private bool CanUseNameAtBlock(GimpleName name, ControlFlowBlock useBlock)
        {
            if (!_function.TryGetDefinition(name, out var definition) || definition is null)
                return false;

            if (definition.Kind == GimpleDefinitionKind.Undefined)
                return false;

            if (definition.Block is null)
                return false;

            return definition.Block.Dominates(useBlock);
        }

        private static bool TryGetTrivialPhiCopy(GimplePhi phi, out GimpleName copy)
        {
            copy = null!;
            if (phi.Operands.Length == 0)
                return false;

            if (phi.Operands[0].Name is not GimpleName first || first.IsUndefined || first.Variable.Kind == GimpleVariableKind.Memory)
                return false;

            for (var i = 1; i < phi.Operands.Length; i++)
            {
                if (!ReferenceEquals(first, phi.Operands[i].Value))
                    return false;
            }

            copy = first;
            return true;
        }

        private bool TryGetValueNumberPhiCopy(GimplePhi phi, out GimpleName copy)
        {
            copy = null!;
            if (phi.Operands.Length == 0 || phi.Result.Variable.Kind == GimpleVariableKind.Memory)
                return false;

            if (!_function.ValueNumbering.TryGetValueNumber(phi.Operands[0], out var valueNumber) ||
                valueNumber is null ||
                !CanUseValueNumberForCopy(valueNumber))
            {
                return false;
            }

            for (var i = 1; i < phi.Operands.Length; i++)
            {
                if (!_function.ValueNumbering.TryGetValueNumber(phi.Operands[i], out var operandNumber) ||
                    !ReferenceEquals(valueNumber, operandNumber))
                {
                    return false;
                }
            }

            if (!_function.TryGetDefinition(phi.Result, out var phiDefinition) || phiDefinition is null)
                return false;

            var bestScore = int.MinValue;
            foreach (var operand in phi.Operands)
            {
                if (operand.Name is not GimpleName name)
                    continue;
                var candidate = ResolveCopyForBlock(name, operand.Predecessor);
                if (ReferenceEquals(candidate, phi.Result) || !CanSubstituteName(phi.Result, candidate))
                    continue;
                if (!CanUseNameAtDefinition(candidate, phiDefinition))
                    continue;

                var score = ScoreCopyCandidate(phi.Result, candidate, phi.Block);
                if (score <= bestScore)
                    continue;

                bestScore = score;
                copy = candidate;
            }

            return copy is not null;
        }

        private bool TryGetPhiConstant(GimplePhi phi, out GimpleConstantValue constant)
        {
            constant = null!;
            if (phi.Operands.Length == 0 || !CanReplaceNameWithConstant(phi.Result))
                return false;

            if (!_function.ValueNumbering.TryGetValueNumber(phi.Operands[0], out var valueNumber) ||
                valueNumber is null ||
                !valueNumber.HasConstantValue)
            {
                return false;
            }

            for (var i = 1; i < phi.Operands.Length; i++)
            {
                if (!_function.ValueNumbering.TryGetValueNumber(phi.Operands[i], out var operandNumber) ||
                    !ReferenceEquals(valueNumber, operandNumber))
                {
                    return false;
                }
            }

            constant = new GimpleConstantValue(valueNumber.ConstantValue, phi.Result.Type);
            return true;
        }

        private static GimpleDefinition? GetPrimaryDefinition(GimpleStatementAnnotations instruction)
        {
            foreach (var definition in instruction.Definitions)
            {
                if (definition.Name.Variable.Kind != GimpleVariableKind.Memory)
                    return definition;
            }

            return null;
        }

        /// <summary>Gets the operand index at which an assignment right-hand side starts</summary>
        /// <remarks>A memory target contributes its address ahead of the right-hand side operands</remarks>
        private static int GetRhsOperandStart(GimpleStatementAnnotations instruction)
            => GetPrimaryDefinition(instruction) is null ? 1 : 0;

        private static bool TryGetSingleRhsExpression(
            GimpleStatementAnnotations instruction,
            ImmutableArray<GimpleOperandInfo> expressions,
            out GimpleOperandInfo expression)
        {
            var index = GetRhsOperandStart(instruction);
            if (index < expressions.Length)
            {
                expression = expressions[index];
                return true;
            }

            expression = null!;
            return false;
        }

        private static void CollectExpressionUses(
            GimpleOperandInfo expression,
            ControlFlowBlock block,
            GimpleStatement statement,
            ImmutableArray<GimpleUse>.Builder uses)
        {
            if (expression.Name is not null)
            {
                var kind = expression.IsAddress ? GimpleUseKind.Address : GimpleUseKind.Value;
                uses.Add(new GimpleUse(expression.Name, kind, block, statement, expression.Original));
                return;
            }

            foreach (var child in expression.Children)
                CollectExpressionUses(child, block, statement, uses);
        }

        private void CollectUses(ImmutableArray<GimpleOperandInfo> expressions, ControlFlowBlock block, GimpleStatement statement, ImmutableArray<GimpleUse>.Builder uses)
        {
            foreach (var expression in expressions)
            {
                CollectExpressionUses(expression, block, statement, uses);
            }

            foreach (var use in uses)
                _uses.Add(use);
        }

        private static GimpleStatementFlags TranslateFlags(ImmutableArray<GimpleOperandInfo> expressions)
        {
            var flags = GimpleStatementFlags.None;
            foreach (var expression in expressions)
            {
                if (expression.ReadsMemory)
                    flags |= GimpleStatementFlags.ReadsMemory;
                if (expression.WritesMemory)
                    flags |= GimpleStatementFlags.WritesMemory;
                if (expression.ContainsCall)
                    flags |= GimpleStatementFlags.ContainsCall;
            }

            return flags;
        }

        private static bool SameExpressions(ImmutableArray<GimpleOperandInfo> left, ImmutableArray<GimpleOperandInfo> right)
        {
            if (left.Length != right.Length)
                return false;

            for (var i = 0; i < left.Length; i++)
            {
                if (!ReferenceEquals(left[i], right[i]))
                    return false;
            }

            return true;
        }

        private static GimpleOperandInfo CreateNameExpression(GimpleValue original, GimpleName name, GimpleOperandRole role)
            => new GimpleOperandInfo(original, name, ImmutableArray<GimpleOperandInfo>.Empty, readsMemory: false, writesMemory: false, containsCall: false, role);

        private static GimpleOperandInfo CreateConstantExpression(GimpleConstantValue constant)
            => new GimpleOperandInfo(constant, name: null, ImmutableArray<GimpleOperandInfo>.Empty, readsMemory: false, writesMemory: false, containsCall: false);

        private static GimpleOperandInfo CreateCompositeExpression(GimpleValue original, ImmutableArray<GimpleOperandInfo> children, GimpleOperandRole role)
        {
            var readsMemory = false;
            var writesMemory = false;
            var containsCall = false;
            foreach (var child in children)
            {
                readsMemory |= child.ReadsMemory;
                writesMemory |= child.WritesMemory;
                containsCall |= child.ContainsCall;
            }

            switch (original)
            {
                case GimpleSymbolValue:
                case GimpleTemporaryValue:
                case GimpleIndirectExpression:
                case GimpleElementAccessExpression:
                case GimpleMemberAccessExpression:
                    if (role == GimpleOperandRole.Value)
                        readsMemory = true;
                    break;

            }

            return new GimpleOperandInfo(original, name: null, children, readsMemory, writesMemory, containsCall, role);
        }

        private static bool TryMaterializeValue(GimpleOperandInfo expression, out GimpleValue value)
        {
            value = GimpleNameMaterializer.MaterializeValue(expression);
            return true;
        }

        /// <summary>Folds an assignment right-hand side into a single value when its operands allow it</summary>
        /// <remarks>This is the statement-level counterpart of the GCC fold_stmt pass</remarks>
        private bool TryFoldAssign(
            GimpleAssignStatement assign,
            ImmutableArray<GimpleOperandInfo> operands,
            out GimpleOperandInfo folded)
        {
            switch (assign.RhsClass)
            {
                case GimpleRhsClass.Unary when operands.Length == 1:
                    return TryFoldUnary(assign.Subcode, assign.Lhs.Type, assign.Syntax, operands[0], out folded);

                case GimpleRhsClass.Binary when operands.Length == 2:
                    return TryFoldBinary(assign.Subcode, assign.Lhs.Type, assign.Syntax, operands[0], operands[1], out folded);
            }

            folded = null!;
            return false;
        }

        private bool TryFoldUnary(
            GimpleTreeCode code,
            QualifiedType type,
            SyntaxNode? syntax,
            GimpleOperandInfo operand,
            out GimpleOperandInfo folded)
        {
            if (GimpleOperators.IsConversion(code))
                return TryFoldConversion(code, type, syntax, operand, out folded);

            if (!TryGetConstant(operand, out var constant))
            {
                folded = null!;
                return false;
            }

            if (code == GimpleTreeCode.TruthNotExpr && TryGetIntegerConstant(constant, out var truthValue, out _))
            {
                folded = CreateConstantExpression(CreateIntegerConstant(truthValue == 0 ? 1UL : 0UL, type, syntax));
                return true;
            }

            if (!TryGetIntegerConstant(constant, out var value, out var info))
            {
                folded = null!;
                return false;
            }

            switch (code)
            {
                case GimpleTreeCode.NegateExpr:
                    if (TryNegateInteger(value, info, type, syntax, out var negated))
                    {
                        folded = CreateConstantExpression(negated);
                        return true;
                    }
                    break;

                case GimpleTreeCode.BitNotExpr:
                    if (TryCastInteger(~value, type, syntax, out var complemented))
                    {
                        folded = CreateConstantExpression(complemented);
                        return true;
                    }
                    break;
            }

            folded = null!;
            return false;
        }

        private bool TryFoldConversion(
            GimpleTreeCode code,
            QualifiedType type,
            SyntaxNode? syntax,
            GimpleOperandInfo operand,
            out GimpleOperandInfo folded)
        {
            if (IsIdentityConversion(code, operand.Original.Type, type))
            {
                folded = operand;
                return true;
            }

            if (code == GimpleTreeCode.ViewConvertExpr && TryGetConstant(operand, out var viewed) &&
                TryReinterpretConstant(viewed, type, syntax, out var reinterpreted))
            {
                folded = CreateConstantExpression(reinterpreted);
                return true;
            }

            if (TryGetConstant(operand, out var constant) &&
                (TryCastIntegerConstant(constant, type, syntax, out var casted) ||
                 code is GimpleTreeCode.FloatExpr or GimpleTreeCode.ConvertExpr or GimpleTreeCode.NopExpr &&
                 TryCastFloatingConstant(constant, type, syntax, out casted)))
            {
                folded = CreateConstantExpression(casted);
                return true;
            }

            folded = null!;
            return false;
        }

        // A view conversion keeps the bits; a NaN or a negative zero stays unfolded since a double constant may not keep it
        private bool TryReinterpretConstant(GimpleConstantValue constant, QualifiedType type, SyntaxNode? syntax, out GimpleConstantValue reinterpreted)
        {
            reinterpreted = null!;
            if (constant.Value is double or float && TryGetFloatOrDouble(constant.Type, out var fromSingle) &&
                TryGetIntegerInfo(type, out var integer) && integer.Bits == (fromSingle ? 32 : 64))
            {
                var source = Convert.ToDouble(constant.Value, CultureInfo.InvariantCulture);
                var bits = fromSingle
                    ? (ulong)(uint)BitConverter.SingleToInt32Bits((float)source)
                    : unchecked((ulong)BitConverter.DoubleToInt64Bits(source));
                reinterpreted = CreateIntegerConstant(bits, type, syntax);
                return true;
            }

            if (TryGetFloatOrDouble(type, out var toSingle) && TryGetIntegerInfo(constant.Type, out var raw) &&
                raw.Bits == (toSingle ? 32 : 64) && TryConvertIntegerObject(constant.Value, out var pattern))
            {
                var value = toSingle
                    ? BitConverter.Int32BitsToSingle(unchecked((int)(uint)pattern))
                    : BitConverter.Int64BitsToDouble(unchecked((long)pattern));
                if (double.IsNaN(value) || double.IsNegative(value) && value == 0)
                    return false;
                reinterpreted = new GimpleConstantValue(value, type, syntax);
                return true;
            }

            return false;
        }

        private bool TryCastFloatingConstant(GimpleConstantValue constant, QualifiedType type, SyntaxNode? syntax, out GimpleConstantValue casted)
        {
            casted = null!;
            if (!TryGetFloatOrDouble(type, out var single))
                return false;

            double value;
            if (TryGetIntegerConstant(constant, out var raw, out var info))
            {
                value = info.IsSigned
                    ? single ? (double)(float)ToSigned(raw, info.Bits) : (double)ToSigned(raw, info.Bits)
                    : single ? (double)(float)raw : (double)raw;
            }
            else if (constant.Value is double or float && TryGetFloatOrDouble(constant.Type, out _))
            {
                var source = Convert.ToDouble(constant.Value, CultureInfo.InvariantCulture);
                value = single ? (float)source : source;
            }
            else
            {
                return false;
            }

            casted = new GimpleConstantValue(value, type, syntax);
            return true;
        }

        private static bool TryGetFloatOrDouble(QualifiedType type, out bool single)
        {
            var builtin = GimpleTypeHelpers.Normalize(type).Type as BuiltinType;
            single = builtin?.BuiltinKind == BuiltinTypeKind.Float;
            return builtin?.BuiltinKind is BuiltinTypeKind.Float or BuiltinTypeKind.Double or BuiltinTypeKind.LongDouble;
        }

        private bool TryFoldBinary(
            GimpleTreeCode code,
            QualifiedType type,
            SyntaxNode? syntax,
            GimpleOperandInfo left,
            GimpleOperandInfo right,
            out GimpleOperandInfo folded)
        {
            if (TryFoldBinaryConstants(code, type, syntax, left, right, out folded))
                return true;

            if (TryFoldBinaryIdentity(code, type, left, right, out folded))
                return true;

            if (TryFoldSameNameComparison(code, type, syntax, left, right, out folded))
                return true;

            folded = null!;
            return false;
        }

        private bool TryFoldBinaryConstants(
            GimpleTreeCode code,
            QualifiedType type,
            SyntaxNode? syntax,
            GimpleOperandInfo left,
            GimpleOperandInfo right,
            out GimpleOperandInfo folded)
        {
            folded = null!;
            if (!TryGetConstant(left, out var leftConstant) || !TryGetConstant(right, out var rightConstant))
                return false;

            if (code is GimpleTreeCode.TruthAndExpr or GimpleTreeCode.TruthOrExpr &&
                TryGetIntegerConstant(leftConstant, out var leftTruth, out _) &&
                TryGetIntegerConstant(rightConstant, out var rightTruth, out _))
            {
                var truth = code == GimpleTreeCode.TruthAndExpr
                    ? (leftTruth != 0 && rightTruth != 0)
                    : (leftTruth != 0 || rightTruth != 0);
                folded = CreateConstantExpression(CreateIntegerConstant(truth ? 1UL : 0UL, type, syntax));
                return true;
            }

            if (!TryGetIntegerConstant(leftConstant, out var leftValue, out var leftInfo) ||
                !TryGetIntegerConstant(rightConstant, out var rightValue, out var rightInfo))
            {
                return false;
            }

            // The count of a shift is promoted on its own, so only the shifted value has the result's representation
            if (code is GimpleTreeCode.LshiftExpr or GimpleTreeCode.RshiftExpr)
            {
                var count = rightInfo.IsSigned ? ToSigned(rightValue, rightInfo.Bits) : unchecked((long)rightValue);
                if (!TryGetIntegerInfo(type, out var resultInfo) || resultInfo.Bits != leftInfo.Bits || resultInfo.IsSigned != leftInfo.IsSigned ||
                    !TryEvaluateShift(leftValue, count, leftInfo, code, type, syntax, out var shifted))
                {
                    return false;
                }
                folded = CreateConstantExpression(shifted);
                return true;
            }

            if (code is GimpleTreeCode.LrotateExpr or GimpleTreeCode.RrotateExpr)
            {
                var amount = (int)(rightValue & (ulong)(leftInfo.Bits - 1));
                if (code == GimpleTreeCode.LrotateExpr)
                    amount = (leftInfo.Bits - amount) & (leftInfo.Bits - 1);
                var rotated = amount == 0 ? leftValue : (leftValue >> amount | leftValue << (leftInfo.Bits - amount)) & Mask(leftInfo.Bits);
                folded = CreateConstantExpression(CreateIntegerConstant(rotated, type, syntax));
                return true;
            }

            if (!SameType(leftConstant.Type, rightConstant.Type))
                return false;

            if (GimpleOperators.IsComparison(code))
            {
                if (TryCompareIntegers(leftValue, rightValue, leftInfo, code, out var comparison))
                {
                    folded = CreateConstantExpression(CreateIntegerConstant(comparison ? 1UL : 0UL, type, syntax));
                    return true;
                }

                return false;
            }

            if (!SameType(leftConstant.Type, type))
                return false;

            if (TryEvaluateIntegerBinary(leftValue, rightValue, leftInfo, code, type, syntax, out var result))
            {
                folded = CreateConstantExpression(result);
                return true;
            }

            return false;
        }

        private bool TryFoldBinaryIdentity(
            GimpleTreeCode code,
            QualifiedType type,
            GimpleOperandInfo left,
            GimpleOperandInfo right,
            out GimpleOperandInfo folded)
        {
            folded = null!;

            if (IsZero(right) && SameType(left.Original.Type, type))
            {
                switch (code)
                {
                    case GimpleTreeCode.PlusExpr:
                    case GimpleTreeCode.PointerPlusExpr:
                    case GimpleTreeCode.MinusExpr:
                    case GimpleTreeCode.BitIorExpr:
                    case GimpleTreeCode.BitXorExpr:
                    case GimpleTreeCode.LshiftExpr:
                    case GimpleTreeCode.RshiftExpr:
                    case GimpleTreeCode.LrotateExpr:
                    case GimpleTreeCode.RrotateExpr:
                        folded = left;
                        return true;
                }
            }

            if (IsZero(left) && SameType(right.Original.Type, type))
            {
                switch (code)
                {
                    case GimpleTreeCode.PlusExpr:
                    case GimpleTreeCode.BitIorExpr:
                    case GimpleTreeCode.BitXorExpr:
                        folded = right;
                        return true;
                }
            }

            if (IsOne(right) && SameType(left.Original.Type, type))
            {
                switch (code)
                {
                    case GimpleTreeCode.MultExpr:
                    case GimpleTreeCode.TruncDivExpr:
                    case GimpleTreeCode.ExactDivExpr:
                    case GimpleTreeCode.RdivExpr:
                        folded = left;
                        return true;
                }
            }

            if (IsOne(left) && SameType(right.Original.Type, type) && code == GimpleTreeCode.MultExpr)
            {
                folded = right;
                return true;
            }

            if (IsZero(left) && SameType(left.Original.Type, type) && code is GimpleTreeCode.LshiftExpr or GimpleTreeCode.RshiftExpr or GimpleTreeCode.LrotateExpr or GimpleTreeCode.RrotateExpr)
            {
                folded = left;
                return true;
            }

            return false;
        }

        private bool TryFoldSameNameComparison(
            GimpleTreeCode code,
            QualifiedType type,
            SyntaxNode? syntax,
            GimpleOperandInfo left,
            GimpleOperandInfo right,
            out GimpleOperandInfo folded)
        {
            folded = null!;
            if (left.Name is null || right.Name is null || !ReferenceEquals(left.Name, right.Name))
                return false;

            if (!IsIntegerLike(left.Name.Type) && !IsPointerLike(left.Name.Type))
                return false;

            switch (code)
            {
                case GimpleTreeCode.EqExpr:
                    folded = CreateConstantExpression(CreateIntegerConstant(1UL, type, syntax));
                    return true;

                case GimpleTreeCode.NeExpr:
                    folded = CreateConstantExpression(CreateIntegerConstant(0UL, type, syntax));
                    return true;
            }

            return false;
        }

        // (x + c1) + c2 is x + (c1 + c2) when the first sum feeds nothing else, and unless the type wraps the exact sum has to fit
        private bool TryReassociateConstants(
            GimpleAssignStatement assign,
            ImmutableArray<GimpleOperandInfo> operands,
            out GimpleAssignStatement reassociated,
            out ImmutableArray<GimpleOperandInfo> reassociatedOperands)
        {
            reassociated = null!;
            reassociatedOperands = default;
            if (assign.Subcode is not (GimpleTreeCode.PlusExpr or GimpleTreeCode.MinusExpr or GimpleTreeCode.PointerPlusExpr) ||
                operands.Length != 2 || operands[0].Name is not GimpleName inner ||
                !TryGetConstant(operands[1], out GimpleConstantValue outerConstant) ||
                !IsSoleUseThroughCopies(assign.Operands[0], inner) ||
                !TryGetDefiningAssign(inner, out GimpleAssignStatement innerAssign) || innerAssign.Operands.Length != 2 ||
                innerAssign.Operands[0] is not GimpleName value || innerAssign.Operands[1] is not GimpleConstantValue innerConstant ||
                !SameType(value.Type, assign.Lhs.Type) ||
                !SameType(inner.Type, assign.Lhs.Type) ||
                !TryGetIntegerConstant(innerConstant, out ulong innerValue, out IntegerInfo innerInfo) ||
                !TryGetIntegerConstant(outerConstant, out ulong outerValue, out IntegerInfo outerInfo))
            {
                return false;
            }

            bool pointer = assign.Subcode == GimpleTreeCode.PointerPlusExpr;
            if (pointer ? innerAssign.Subcode != GimpleTreeCode.PointerPlusExpr
                    : innerAssign.Subcode is not (GimpleTreeCode.PlusExpr or GimpleTreeCode.MinusExpr) ||
                      !SameType(innerConstant.Type, outerConstant.Type) || !SameType(outerConstant.Type, assign.Lhs.Type))
            {
                return false;
            }

            Int128 exact = ExactInteger(innerValue, innerInfo, innerAssign.Subcode == GimpleTreeCode.MinusExpr) +
                ExactInteger(outerValue, outerInfo, assign.Subcode == GimpleTreeCode.MinusExpr);
            QualifiedType type = outerConstant.Type;
            IntegerInfo info = outerInfo;
            // A pointer offset is extended from its own type, any offset type holding the exact sum serves
            if (pointer && !FitsInteger(exact, outerInfo) && FitsInteger(exact, innerInfo))
                (type, info) = (innerConstant.Type, innerInfo);
            else if ((pointer || info.IsSigned) && !FitsInteger(exact, info))
                return false;

            ulong sum = (ulong)(exact & Mask(info.Bits));
            GimpleTreeCode code = pointer ? GimpleTreeCode.PointerPlusExpr : GimpleTreeCode.PlusExpr;
            ulong topBit = 1UL << (info.Bits - 1);
            if (!pointer && (sum & topBit) != 0 && sum != topBit)
            {
                code = GimpleTreeCode.MinusExpr;
                sum = (0 - sum) & Mask(info.Bits);
            }

            GimpleConstantValue constant = CreateIntegerConstant(sum, type, assign.Syntax);
            reassociated = GimpleAssignStatement.Binary(assign.Lhs, code, value, constant, assign.Syntax);
            reassociatedOperands = ImmutableArray.Create(CreateNameExpression(value, value, GimpleOperandRole.Value), CreateConstantExpression(constant));
            return true;
        }

        private static Int128 ExactInteger(ulong value, IntegerInfo info, bool negated)
        {
            Int128 exact = info.IsSigned ? ToSigned(value, info.Bits) : value & Mask(info.Bits);
            return negated ? -exact : exact;
        }

        private static bool FitsInteger(Int128 value, IntegerInfo info)
            => info.IsSigned
                ? value >= MinSigned(info.Bits) && value <= MaxSigned(info.Bits)
                : value >= 0 && value <= Mask(info.Bits);

        private bool IsSoleUseThroughCopies(GimpleValue operand, GimpleName name)
        {
            while (operand is GimpleName current && _useCounts.TryGetValue(current, out int uses) && uses == 1)
            {
                if (ReferenceEquals(current, name))
                    return true;
                if (!TryGetDefiningAssign(current, out GimpleAssignStatement copy) || copy.RhsClass != GimpleRhsClass.Single || copy.Operands.Length != 1)
                    return false;
                operand = copy.Operands[0];
            }

            return false;
        }

        // x << a | x >> b rotates when a + b is the width: constant counts, b the width minus a, or b the masked negation of a, which only | keeps right at zero
        private bool TryFormRotate(
            GimpleAssignStatement assign,
            ImmutableArray<GimpleOperandInfo> operands,
            out GimpleAssignStatement rotate,
            out ImmutableArray<GimpleOperandInfo> rotateOperands)
        {
            rotate = null!;
            rotateOperands = default;
            if (assign.Subcode is not (GimpleTreeCode.BitIorExpr or GimpleTreeCode.BitXorExpr or GimpleTreeCode.PlusExpr) || operands.Length != 2 ||
                !TryGetIntegerInfo(assign.Lhs.Type, out var info) || info.IsSigned || !TargetRegisterInfo.HasRotate(_target, info.Bits) ||
                operands[0].Name is not GimpleName first || operands[1].Name is not GimpleName second ||
                !TryGetDefiningAssign(first, out var firstShift) || !TryGetDefiningAssign(second, out var secondShift))
                return false;

            var (left, right) = firstShift.Subcode == GimpleTreeCode.LshiftExpr ? (firstShift, secondShift) : (secondShift, firstShift);
            if (left.Subcode != GimpleTreeCode.LshiftExpr || right.Subcode != GimpleTreeCode.RshiftExpr ||
                left.Operands[0] is not GimpleName value || !ReferenceEquals(value, right.Operands[0]) ||
                !TryGetIntegerInfo(value.Type, out var valueInfo) || valueInfo.IsSigned || valueInfo.Bits != info.Bits)
                return false;

            var leftCount = left.Operands[1];
            var rightCount = right.Operands[1];
            GimpleTreeCode code;
            GimpleValue count;
            if (leftCount is GimpleConstantValue leftConstant && rightCount is GimpleConstantValue rightConstant)
            {
                if (!TryGetIntegerConstant(leftConstant, out var leftAmount, out _) || !TryGetIntegerConstant(rightConstant, out var rightAmount, out _) ||
                    leftAmount == 0 || rightAmount == 0 || leftAmount + rightAmount != (ulong)info.Bits)
                    return false;
                (code, count) = (GimpleTreeCode.RrotateExpr, rightCount);
            }
            else
            {
                var allowMask = assign.Subcode == GimpleTreeCode.BitIorExpr;
                if (IsRotateComplement(rightCount, leftCount, info.Bits, allowMask))
                    (code, count) = TargetRegisterInfo.HasRotateLeft(_target)
                        ? (GimpleTreeCode.LrotateExpr, WithoutRotateMask(leftCount, info.Bits))
                        : (GimpleTreeCode.RrotateExpr, WithoutRotateMask(rightCount, info.Bits));
                else if (IsRotateComplement(leftCount, rightCount, info.Bits, allowMask))
                    (code, count) = (GimpleTreeCode.RrotateExpr, WithoutRotateMask(rightCount, info.Bits));
                else
                    return false;
            }

            rotate = GimpleAssignStatement.Binary(assign.Lhs, code, value, count, assign.Syntax);
            rotateOperands = ImmutableArray.Create(
                CreateNameExpression(value, value, GimpleOperandRole.Value),
                count is GimpleName countName
                    ? CreateNameExpression(countName, countName, GimpleOperandRole.Value)
                    : CreateConstantExpression((GimpleConstantValue)count));
            return true;
        }

        private bool IsRotateComplement(GimpleValue count, GimpleValue other, int bits, bool allowMask)
        {
            var source = SkipCountConversions(count);
            var masked = TryStripRotateMask(source, bits, out var inner);
            if (masked && !allowMask)
                return false;
            if (masked)
                source = SkipCountConversions(inner);
            if (!TryGetDefiningAssign(source, out var complement))
                return false;

            GimpleValue? amount = complement.Subcode switch
            {
                GimpleTreeCode.MinusExpr when IsConstantCount(complement.Operands[0], bits) || masked && IsConstantCount(complement.Operands[0], 0) => complement.Operands[1],
                GimpleTreeCode.NegateExpr when masked => complement.Operands[0],
                _ => null,
            };
            return amount is not null && ReferenceEquals(SkipCountConversions(amount), SkipCountConversions(WithoutRotateMask(other, bits)));
        }

        // A rotate reads its count modulo the width on every target
        private GimpleValue WithoutRotateMask(GimpleValue count, int bits)
            => TryStripRotateMask(SkipCountConversions(count), bits, out var inner) ? inner : count;

        private bool TryStripRotateMask(GimpleValue count, int bits, out GimpleValue inner)
        {
            inner = null!;
            if (!TryGetDefiningAssign(count, out var mask) || mask.Subcode != GimpleTreeCode.BitAndExpr)
                return false;
            if (IsConstantCount(mask.Operands[1], bits - 1))
                inner = mask.Operands[0];
            else if (IsConstantCount(mask.Operands[0], bits - 1))
                inner = mask.Operands[1];
            return inner is not null;
        }

        private bool IsConstantCount(GimpleValue value, int expected)
            => value is GimpleConstantValue constant && TryGetIntegerConstant(constant, out var number, out _) && number == (ulong)expected;

        // Conversions keep the low bits a shift count is read from
        private GimpleValue SkipCountConversions(GimpleValue count)
        {
            while (TryGetDefiningAssign(count, out var assign) &&
                   assign.Subcode is GimpleTreeCode.NopExpr or GimpleTreeCode.ConvertExpr or GimpleTreeCode.SsaName &&
                   assign.Operands.Length == 1 && IsIntegerLike(assign.Operands[0].Type))
            {
                count = assign.Operands[0];
            }

            return count;
        }

        private bool TryGetDefiningAssign(GimpleValue value, out GimpleAssignStatement assign)
        {
            assign = null!;
            if (value is not GimpleName name || !_function.TryGetDefinition(name, out var definition) ||
                definition?.Kind != GimpleDefinitionKind.Statement || definition.Statement is not GimpleAssignStatement statement)
                return false;

            assign = statement;
            return true;
        }

        private bool TryEvaluateIntegerBinary(
            ulong left,
            ulong right,
            IntegerInfo info,
            GimpleTreeCode code,
            QualifiedType resultType,
            SyntaxNode? syntax,
            out GimpleConstantValue result)
        {
            result = null!;

            if (info.IsSigned)
            {
                var leftSigned = ToSigned(left, info.Bits);
                var rightSigned = ToSigned(right, info.Bits);
                long signedResult;
                try
                {
                    checked
                    {
                        switch (code)
                        {
                            case GimpleTreeCode.PlusExpr:
                                signedResult = leftSigned + rightSigned;
                                break;
                            case GimpleTreeCode.MinusExpr:
                                signedResult = leftSigned - rightSigned;
                                break;
                            case GimpleTreeCode.MultExpr:
                                signedResult = leftSigned * rightSigned;
                                break;
                            case GimpleTreeCode.TruncDivExpr:
                            case GimpleTreeCode.ExactDivExpr:
                                if (rightSigned == 0 || (leftSigned == MinSigned(info.Bits) && rightSigned == -1))
                                    return false;
                                signedResult = leftSigned / rightSigned;
                                break;
                            case GimpleTreeCode.TruncModExpr:
                                if (rightSigned == 0 || (leftSigned == MinSigned(info.Bits) && rightSigned == -1))
                                    return false;
                                signedResult = leftSigned % rightSigned;
                                break;
                            case GimpleTreeCode.BitAndExpr:
                                result = CreateIntegerConstant(left & right, resultType, syntax);
                                return true;
                            case GimpleTreeCode.BitIorExpr:
                                result = CreateIntegerConstant(left | right, resultType, syntax);
                                return true;
                            case GimpleTreeCode.BitXorExpr:
                                result = CreateIntegerConstant(left ^ right, resultType, syntax);
                                return true;
                            default:
                                return false;
                        }
                    }
                }
                catch (OverflowException)
                {
                    return false;
                }

                if (signedResult < MinSigned(info.Bits) || signedResult > MaxSigned(info.Bits))
                    return false;

                result = CreateIntegerConstant(unchecked((ulong)signedResult), resultType, syntax);
                return true;
            }

            var mask = Mask(info.Bits);
            ulong unsignedResult;
            switch (code)
            {
                case GimpleTreeCode.PlusExpr:
                    unsignedResult = (left + right) & mask;
                    break;
                case GimpleTreeCode.MinusExpr:
                    unsignedResult = (left - right) & mask;
                    break;
                case GimpleTreeCode.MultExpr:
                    unsignedResult = (left * right) & mask;
                    break;
                case GimpleTreeCode.TruncDivExpr:
                case GimpleTreeCode.ExactDivExpr:
                    if (right == 0)
                        return false;
                    unsignedResult = left / right;
                    break;
                case GimpleTreeCode.TruncModExpr:
                    if (right == 0)
                        return false;
                    unsignedResult = left % right;
                    break;
                case GimpleTreeCode.BitAndExpr:
                    unsignedResult = left & right;
                    break;
                case GimpleTreeCode.BitIorExpr:
                    unsignedResult = left | right;
                    break;
                case GimpleTreeCode.BitXorExpr:
                    unsignedResult = left ^ right;
                    break;
                default:
                    return false;
            }

            result = CreateIntegerConstant(unsignedResult, resultType, syntax);
            return true;
        }

        // A count outside the width, a negative shifted value and a left shift past the largest signed value are
        // undefined (C11 6.5.7) and stay as they are; a negative value shifts right arithmetically, as every target does
        private bool TryEvaluateShift(ulong value, long count, IntegerInfo info, GimpleTreeCode code, QualifiedType resultType, SyntaxNode? syntax, out GimpleConstantValue result)
        {
            result = null!;
            var bits = info.Bits;
            if (count < 0 || count >= bits)
                return false;

            var mask = Mask(bits);
            var amount = (int)count;
            value &= mask;
            ulong shifted;
            if (code == GimpleTreeCode.LshiftExpr)
            {
                if (info.IsSigned && (ToSigned(value, bits) < 0 || ToSigned(value, bits) > MaxSigned(bits) >> amount))
                    return false;
                shifted = (value << amount) & mask;
            }
            else
            {
                shifted = info.IsSigned ? unchecked((ulong)(ToSigned(value, bits) >> amount)) & mask : value >> amount;
            }

            result = CreateIntegerConstant(shifted, resultType, syntax);
            return true;
        }

        private bool TryCompareIntegers(ulong left, ulong right, IntegerInfo info, GimpleTreeCode code, out bool result)
        {
            var supported = code is GimpleTreeCode.EqExpr or GimpleTreeCode.NeExpr or
                GimpleTreeCode.LtExpr or GimpleTreeCode.LeExpr or
                GimpleTreeCode.GtExpr or GimpleTreeCode.GeExpr;

            if (info.IsSigned)
            {
                var leftSigned = ToSigned(left, info.Bits);
                var rightSigned = ToSigned(right, info.Bits);
                result = code switch
                {
                    GimpleTreeCode.EqExpr => leftSigned == rightSigned,
                    GimpleTreeCode.NeExpr => leftSigned != rightSigned,
                    GimpleTreeCode.LtExpr => leftSigned < rightSigned,
                    GimpleTreeCode.LeExpr => leftSigned <= rightSigned,
                    GimpleTreeCode.GtExpr => leftSigned > rightSigned,
                    GimpleTreeCode.GeExpr => leftSigned >= rightSigned,
                    _ => false,
                };
                return supported;
            }

            result = code switch
            {
                GimpleTreeCode.EqExpr => left == right,
                GimpleTreeCode.NeExpr => left != right,
                GimpleTreeCode.LtExpr => left < right,
                GimpleTreeCode.LeExpr => left <= right,
                GimpleTreeCode.GtExpr => left > right,
                GimpleTreeCode.GeExpr => left >= right,
                _ => false,
            };
            return supported;
        }

        private bool TryNegateInteger(ulong value, IntegerInfo info, QualifiedType resultType, SyntaxNode? syntax, out GimpleConstantValue result)
        {
            result = null!;
            if (info.IsSigned)
            {
                var signed = ToSigned(value, info.Bits);
                if (signed == MinSigned(info.Bits))
                    return false;

                result = CreateIntegerConstant(unchecked((ulong)(-signed)), resultType, syntax);
                return true;
            }

            result = CreateIntegerConstant(unchecked(0UL - value), resultType, syntax);
            return true;
        }

        private bool TryCastIntegerConstant(GimpleConstantValue constant, QualifiedType targetType, SyntaxNode? syntax, out GimpleConstantValue casted)
        {
            casted = null!;
            if (!TryGetBitPatternInfo(constant.Type, out var sourceInfo) || !TryConvertIntegerObject(constant.Value, out var value) ||
                !TryGetBitPatternInfo(targetType, out var targetInfo))
                return false;

            value &= Mask(sourceInfo.Bits);
            var targetValue = sourceInfo.IsSigned
                ? unchecked((ulong)ToSigned(value, sourceInfo.Bits))
                : value;

            casted = IsPointer(targetType)
                ? new GimpleConstantValue(targetInfo.Bits <= 32 ? unchecked((uint)targetValue) : targetValue, targetType, syntax)
                : CreateIntegerConstant(targetValue, targetType, syntax);
            return true;
        }

        // A pointer converts to and from an integer keeping its bit pattern, so its constants fold like unsigned ones
        private bool TryGetBitPatternInfo(QualifiedType type, out IntegerInfo info)
        {
            if (TryGetIntegerInfo(type, out info))
                return true;
            if (!IsPointer(type))
                return false;
            info = new IntegerInfo(_target.PointerSize * 8, isSigned: false);
            return true;
        }

        private static bool IsPointer(QualifiedType type)
            => GimpleTypeHelpers.Normalize(type).Type.Kind == TypeKind.Pointer;

        private bool TryCastInteger(ulong value, QualifiedType targetType, SyntaxNode? syntax, out GimpleConstantValue casted)
        {
            casted = null!;
            if (!TryGetIntegerInfo(targetType, out _))
                return false;

            casted = CreateIntegerConstant(value, targetType, syntax);
            return true;
        }

        private bool TryGetIntegerConstant(GimpleConstantValue constant, out ulong value, out IntegerInfo info)
        {
            if (!TryGetIntegerInfo(constant.Type, out info))
            {
                value = 0;
                return false;
            }

            if (!TryConvertIntegerObject(constant.Value, out var raw))
            {
                value = 0;
                return false;
            }

            value = raw & Mask(info.Bits);
            return true;
        }

        private bool TryGetIntegerInfo(QualifiedType type, out IntegerInfo info)
        {
            var normalized = GimpleTypeHelpers.Normalize(type);
            if (normalized.Type.Kind == TypeKind.Enum)
            {
                info = new IntegerInfo(_target.SizeOf(normalized) * 8, isSigned: true);
                return true;
            }

            if (normalized.Type is not BuiltinType builtin)
            {
                info = default;
                return false;
            }

            var bits = Math.Max(1, _target.SizeOf(normalized) * 8);
            switch (builtin.BuiltinKind)
            {
                case BuiltinTypeKind.Bool:
                    info = new IntegerInfo(bits, isSigned: false);
                    return true;
                case BuiltinTypeKind.Char:
                    info = new IntegerInfo(bits, _target.IsCharSigned);
                    return true;
                case BuiltinTypeKind.SignedChar:
                case BuiltinTypeKind.Short:
                case BuiltinTypeKind.Int:
                case BuiltinTypeKind.Long:
                case BuiltinTypeKind.LongLong:
                    info = new IntegerInfo(bits, isSigned: true);
                    return true;
                case BuiltinTypeKind.UnsignedChar:
                case BuiltinTypeKind.UnsignedShort:
                case BuiltinTypeKind.UnsignedInt:
                case BuiltinTypeKind.UnsignedLong:
                case BuiltinTypeKind.UnsignedLongLong:
                    info = new IntegerInfo(bits, isSigned: false);
                    return true;
                default:
                    info = default;
                    return false;
            }
        }

        private static bool TryConvertIntegerObject(object? constant, out ulong value)
        {
            switch (constant)
            {
                case null:
                    value = 0;
                    return true;
                case bool b:
                    value = b ? 1UL : 0UL;
                    return true;
                case char c:
                    value = c;
                    return true;
                case byte b:
                    value = b;
                    return true;
                case sbyte sb:
                    value = unchecked((ulong)sb);
                    return true;
                case short s:
                    value = unchecked((ulong)s);
                    return true;
                case ushort us:
                    value = us;
                    return true;
                case int i:
                    value = unchecked((ulong)i);
                    return true;
                case uint ui:
                    value = ui;
                    return true;
                case long l:
                    value = unchecked((ulong)l);
                    return true;
                case ulong ul:
                    value = ul;
                    return true;
                default:
                    value = 0;
                    return false;
            }
        }

        private GimpleConstantValue CreateIntegerConstant(ulong value, QualifiedType type, SyntaxNode? syntax)
        {
            if (!TryGetIntegerInfo(type, out var info))
                return new GimpleConstantValue(value, type, syntax);

            value &= Mask(info.Bits);
            object boxed;
            if (info.IsSigned)
            {
                var signed = ToSigned(value, info.Bits);
                boxed = info.Bits <= 32 ? unchecked((int)signed) : signed;
            }
            else
            {
                boxed = info.Bits <= 32 ? unchecked((uint)value) : value;
            }

            if (type.Type is BuiltinType builtin && builtin.BuiltinKind == BuiltinTypeKind.Bool)
                boxed = value == 0 ? 0 : 1;

            return new GimpleConstantValue(boxed, type, syntax);
        }

        private GimpleConstantValue CreateZeroConstant(QualifiedType type, SyntaxNode? syntax)
            => CreateIntegerConstant(0UL, type, syntax);

        private bool IsScalarZeroFoldable(QualifiedType type)
            => TryGetIntegerInfo(type, out _);

        private bool TryGetConstant(GimpleOperandInfo expression, out GimpleConstantValue constant)
        {
            if (expression.Name is null && expression.Children.Length == 0 && expression.Original is GimpleConstantValue value)
            {
                constant = value;
                return true;
            }

            if (expression.Name is not null &&
                CanReplaceNameWithConstant(expression.Name) &&
                _constants.TryGetValue(expression.Name, out var propagated))
            {
                constant = propagated;
                return true;
            }

            if (expression.Name is not null &&
                CanReplaceNameWithConstant(expression.Name) &&
                _function.ValueNumbering.TryGetConstantValue(expression.Name, out var numberedConstant))
            {
                constant = new GimpleConstantValue(numberedConstant, expression.Name.Type, expression.Original.Syntax);
                return true;
            }

            constant = null!;
            return false;
        }

        private bool IsZero(GimpleOperandInfo expression)
            => TryGetConstant(expression, out var constant) && TryGetIntegerConstant(constant, out var value, out _) && value == 0;

        private bool IsOne(GimpleOperandInfo expression)
            => TryGetConstant(expression, out var constant) && TryGetIntegerConstant(constant, out var value, out _) && value == 1;

        private bool TryGetBranchTruth(GimpleConstantValue constant, out bool truth)
        {
            if (TryGetIntegerConstant(constant, out var value, out _))
            {
                truth = value != 0;
                return true;
            }

            truth = false;
            return false;
        }

        private bool TryGetSwitchTarget(
            GimpleSwitchStatement switchStatement,
            GimpleConstantValue switchConstant,
            out GimpleLabel target)
        {
            if (!TryGetIntegerConstant(switchConstant, out var switchValue, out _))
            {
                target = null!;
                return false;
            }

            foreach (var @case in switchStatement.Cases)
            {
                if (TryGetIntegerConstant(@case.Value, out var caseValue, out _) && switchValue == caseValue)
                {
                    target = @case.Target;
                    return true;
                }
            }

            target = switchStatement.DefaultLabel;
            return true;
        }

        private static GimpleConstantValue CloneConstant(GimpleConstantValue constant, SyntaxNode? syntax)
            => syntax is null || ReferenceEquals(syntax, constant.Syntax)
                ? constant
                : new GimpleConstantValue(constant.Value, constant.Type, syntax);

        private static ulong Mask(int bits)
            => bits >= 64 ? ulong.MaxValue : (1UL << bits) - 1UL;

        private static long ToSigned(ulong value, int bits)
        {
            value &= Mask(bits);
            if (bits >= 64)
                return unchecked((long)value);

            var signBit = 1UL << (bits - 1);
            return (value & signBit) == 0
                ? (long)value
                : unchecked((long)(value | ~Mask(bits)));
        }

        private static long MinSigned(int bits)
            => bits >= 64 ? long.MinValue : -(1L << (bits - 1));

        private static long MaxSigned(int bits)
            => bits >= 64 ? long.MaxValue : (1L << (bits - 1)) - 1L;

        // A conversion between two spellings of one representation only moves the value
        private static bool IsIdentityConversion(GimpleTreeCode code, QualifiedType source, QualifiedType destination)
            => code is GimpleTreeCode.NopExpr or GimpleTreeCode.ConvertExpr && IsInterchangeable(source, destination);

        private static bool IsInterchangeable(QualifiedType left, QualifiedType right)
            => !IsVolatileOrAtomic(left) && !IsVolatileOrAtomic(right) && SameRepresentation(left, right);

        private static string RepresentationKey(QualifiedType type)
            => GimpleTypeHelpers.Normalize(type).Type.ToDisplayString();

        private static bool SameRepresentation(QualifiedType left, QualifiedType right)
            => RepresentationKey(left) == RepresentationKey(right);

        private static bool SameType(QualifiedType left, QualifiedType right)
            => GimpleTypeHelpers.Normalize(left).ToDisplayString() == GimpleTypeHelpers.Normalize(right).ToDisplayString();

        private static bool IsVolatileOrAtomic(QualifiedType type)
            => (GimpleTypeHelpers.Normalize(type).Qualifiers & (TypeQualifiers.Volatile | TypeQualifiers.Atomic)) != 0;

        private static bool IsPointerLike(QualifiedType type)
            => type.Type.Kind is TypeKind.Pointer or TypeKind.Array or TypeKind.Function;

        private static bool IsIntegerLike(QualifiedType type)
        {
            if (type.Type.Kind == TypeKind.Enum)
                return true;

            if (type.Type is not BuiltinType builtin)
                return false;

            return builtin.BuiltinKind is
                BuiltinTypeKind.Bool or
                BuiltinTypeKind.Char or
                BuiltinTypeKind.SignedChar or
                BuiltinTypeKind.UnsignedChar or
                BuiltinTypeKind.Short or
                BuiltinTypeKind.UnsignedShort or
                BuiltinTypeKind.Int or
                BuiltinTypeKind.UnsignedInt or
                BuiltinTypeKind.Long or
                BuiltinTypeKind.UnsignedLong or
                BuiltinTypeKind.LongLong or
                BuiltinTypeKind.UnsignedLongLong;
        }

        private readonly struct IntegerInfo
        {
            public int Bits { get; }
            public bool IsSigned { get; }

            public IntegerInfo(int bits, bool isSigned)
            {
                Bits = bits <= 0 ? 1 : Math.Min(64, bits);
                IsSigned = isSigned;
            }
        }
    }
}
