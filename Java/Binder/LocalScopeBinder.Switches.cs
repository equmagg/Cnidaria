using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Cnidaria.Cs;

namespace Cnidaria.Java;

internal sealed partial class LocalScopeBinder
{
    ///<summary>Collects what the labels of one switch have covered so far</summary>
    private sealed class SwitchLabels(BoundExpression selector)
    {
        public BoundExpression Selector { get; } = selector;
        public TypeSymbol SelectorType => Selector.Type;
        public bool HasDefault { get; set; }
        public bool HasUnconditionalPattern { get; set; }
        ///<summary>A label failed to bind, so nobody knows what it covers</summary>
        public bool HasErrors { get; set; } = selector.HasErrors;
        ///<summary>Values and enum constants, null stands for itself</summary>
        public HashSet<object> Constants { get; } = [];
        public bool HasNull { get; set; }
        ///<summary>The patterns that match without any other condition</summary>
        public List<BoundPattern> Patterns { get; } = [];
    }

    private BoundSwitchStatement BindSwitchStatement(SwitchStatementSyntax syntax, ImmutableArray<string> names)
    {
        var labels = new SwitchLabels(BindSelector(syntax.Expression));
        var target = new JumpTarget { Names = names, BreakLabel = CreateLabel("break"), IsLoopOrSwitch = true };
        ImmutableArray<BoundSwitchSection> sections = BindSections(syntax.Sections, labels, target);

        // Only the forms that Java has always had can leave out values
        bool isTraditional = !HasPatternLabels(syntax.Sections) &&
            (TypeFacts.IsString(labels.SelectorType) || IsSwitchPrimitive(KnownTypes.Unbox(labels.SelectorType)) || labels.SelectorType is SourceTypeSymbol type && type.IsEnum ||
                TypeFacts.IsSystemEnum(labels.SelectorType));
        if (!isTraditional && !IsExhaustive(labels, sections))
            Report("CNJ_SWITCH009", "A switch statement with patterns must cover all values, it needs a default.", syntax.SwitchKeyword.Span);

        return new BoundSwitchStatement(syntax, labels.Selector, sections, isExhaustive: !isTraditional || labels.HasDefault, target.BreakLabel);
    }

    private BoundExpression BindSwitchExpression(SwitchExpressionSyntax syntax, TypeSymbol? target)
    {
        var labels = new SwitchLabels(BindSelector(syntax.Expression));
        List<BoundYieldStatement> yields = [];
        var jumpTarget = new JumpTarget { BreakLabel = CreateLabel("yield"), Yields = yields, ResultTarget = target };
        ImmutableArray<BoundSwitchSection> sections = BindSections(syntax.Sections, labels, jumpTarget);
        if (!IsExhaustive(labels, sections))
            Report("CNJ_SWITCH001", "A switch expression must cover all values, it needs a default.", syntax.SwitchKeyword.Span);

        ImmutableArray<BoundExpression> results = [.. yields.Select(static y => y.Value)];
        if (labels.Selector.HasErrors || results.Any(static r => r.HasErrors))
            return Bad(syntax);
        if (results.IsEmpty)
        {
            Report("CNJ_SWITCH002", "A switch expression must have at least one result.", syntax.SwitchKeyword.Span);
            return Bad(syntax);
        }

        TypeSymbol type = target ?? GetPrimitiveResultType(results, syntax.SwitchKeyword.Span) ?? GetReferenceResultType(results);
        foreach (BoundYieldStatement yield in yields)
            yield.Value = Convert(yield.Value, type);

        return TypeFacts.IsError(type) || yields.Exists(static y => y.Value.HasErrors)
            ? Bad(syntax)
            : new BoundSwitchExpression(syntax, labels.Selector, sections, jumpTarget.BreakLabel, type);
    }

    private BoundYieldStatement AddYield(StatementSyntax syntax, ExpressionSyntax value, JumpTarget target)
    {
        var yield = new BoundYieldStatement(syntax, BindValue(value, target.ResultTarget), target.BreakLabel);
        target.Yields!.Add(yield);
        return yield;
    }

    private bool IsExhaustive(SwitchLabels labels, ImmutableArray<BoundSwitchSection> sections)
        => labels.HasErrors || labels.HasDefault || labels.HasUnconditionalPattern || new SwitchCoverage(Relations, Conversions).IsCovered(labels.SelectorType, sections);

    // Selectors and labels

    private static bool HasPatternLabels(SyntaxList<SwitchSectionSyntax> sections)
        => sections.Any(static s => s.Labels.OfType<CaseSwitchLabelSyntax>().Any(static l => l.Patterns.Any(static p => p is not (ConstantPatternSyntax or DefaultPatternSyntax) || IsNullPattern(p))));

    private static bool IsNullPattern(PatternSyntax syntax) => syntax is ConstantPatternSyntax constant && constant.Expression.Kind == SyntaxKind.NullLiteralExpression;

    private BoundExpression BindSelector(ExpressionSyntax syntax)
    {
        BoundExpression selector = BindValue(syntax);
        return selector.HasErrors || IsSwitchPrimitive(selector.Type) || TypeFacts.IsSystemEnum(selector.Type) || TypeFacts.IsReference(selector.Type) && !TypeFacts.IsNull(selector.Type)
            ? selector
            : BadUnsupported(syntax, $"Switches over '{TypeFacts.Display(selector.Type)}'");
    }

    private static bool IsSwitchPrimitive(TypeSymbol? type) => type is not null && TypeFacts.IntegerBits(type) is > 0 and <= 32;

    private ImmutableArray<BoundSwitchSection> BindSections(SyntaxList<SwitchSectionSyntax> syntax, SwitchLabels labels, JumpTarget target)
    {
        _jumpTargets.Add(target);
        int scope = _variables.Count;
        int typeScope = _localTypes.Count;
        ImmutableArray<BoundSwitchSection>.Builder sections = ImmutableArray.CreateBuilder<BoundSwitchSection>(syntax.Count);
        foreach (SwitchSectionSyntax section in syntax)
        {
            ImmutableArray<BoundSwitchCase>.Builder cases = ImmutableArray.CreateBuilder<BoundSwitchCase>();
            List<LocalVariableSymbol> variables = [];
            int alternativeCount = 0;
            bool isDefault = false;
            foreach (SwitchLabelSyntax label in section.Labels)
            {
                if (label is CaseSwitchLabelSyntax caseLabel)
                {
                    alternativeCount += caseLabel.Patterns.Count;
                    isDefault |= BindCaseLabel(caseLabel, labels, cases, variables);
                }
                else
                {
                    alternativeCount++;
                    isDefault = true;
                    BindDefault(label, labels);
                }
            }

            if (variables.Count != 0)
            {
                if (alternativeCount > 1)
                    Report("CNJ_SWITCH010", "A pattern with variables must be the only one of its section.", section.Labels[0].Span);
                if (!section.IsRule && sections.Count != 0 && CompletionAnalysis.CanComplete(sections[^1].Statements))
                    Report("CNJ_SWITCH011", "The section before cannot fall through to a pattern with variables.", section.Labels[0].Span);
            }

            int sectionStart = _variables.Count;
            _variables.AddRange(variables);
            sections.Add(new BoundSwitchSection(section, cases.ToImmutable(), isDefault, BindSectionStatements(section, target)));

            // The later sections see only the variables that are not from a pattern
            Symbol[] remaining = [.. _variables.Skip(sectionStart).Where(static v => v is not LocalVariableSymbol local || local.Syntax is not DeclarationPatternSyntax)];
            _variables.RemoveRange(sectionStart, _variables.Count - sectionStart);
            _variables.AddRange(remaining);
        }

        _variables.RemoveRange(scope, _variables.Count - scope);
        _localTypes.RemoveRange(typeScope, _localTypes.Count - typeScope);
        _jumpTargets.RemoveAt(_jumpTargets.Count - 1);
        return sections.MoveToImmutable();
    }

    // The sections of the old form share one scope, a rule has a scope of its own
    private ImmutableArray<BoundStatement> BindSectionStatements(SwitchSectionSyntax syntax, JumpTarget target)
    {
        if (!syntax.IsRule)
            return BindStatements(syntax.Statements);

        StatementSyntax body = syntax.Statements[0];
        return body is ExpressionStatementSyntax expression && target.Yields is not null
            ? [Record(body, AddYield(body, expression.Expression, target))]
            : [BindEmbedded(body, [])];
    }

    private void BindDefault(SyntaxNode syntax, SwitchLabels labels)
    {
        if (labels.HasDefault)
            Report("CNJ_SWITCH003", "A switch can only have one default.", syntax.Span);
        else if (labels.HasUnconditionalPattern)
            Report("CNJ_SWITCH008", "A pattern already matches all values, so there cannot be a default.", syntax.Span);

        labels.HasDefault = true;
    }

    ///<returns>Whether the label contains 'default'</returns>
    private bool BindCaseLabel(
        CaseSwitchLabelSyntax syntax, SwitchLabels labels, ImmutableArray<BoundSwitchCase>.Builder cases, List<LocalVariableSymbol> variables)
    {
        CheckCombination(syntax);
        bool isDefault = false;
        ImmutableArray<BoundPattern>.Builder patterns = ImmutableArray.CreateBuilder<BoundPattern>();
        foreach (PatternSyntax alternative in syntax.Patterns)
        {
            if (alternative is DefaultPatternSyntax)
            {
                isDefault = true;
                BindDefault(alternative, labels);
            }
            else if (IsNullPattern(alternative))
                BindNullCase(alternative, labels, cases);
            else if (alternative is ConstantPatternSyntax constant)
            {
                if (BindCaseConstant(constant.Expression, labels) is BoundSwitchCase constantCase)
                    cases.Add(constantCase);
                else
                    labels.HasErrors = true;
            }
            else if (BindPattern(alternative, labels.SelectorType, isNested: false, variables) is BoundPattern pattern)
            {
                CheckReachable(alternative, labels, p => Dominates(p, pattern));
                patterns.Add(pattern);
            }
            else
                labels.HasErrors = true;
        }

        BoundExpression? guard = syntax.WhenClause is null ? null : BindGuard(syntax.WhenClause.Condition, variables);
        if (patterns.Count == 0)
            return isDefault;

        cases.Add(new BoundPatternCase(syntax, patterns.ToImmutable(), guard));
        if (guard is not null)
            return isDefault;

        labels.Patterns.AddRange(patterns);
        if (patterns.Any(static p => p is BoundTypePattern type && type.IsUnconditional))
        {
            if (labels.HasDefault)
                Report("CNJ_SWITCH008", "The pattern matches all values, so there cannot be a default.", syntax.Span);

            labels.HasUnconditionalPattern = true;
        }

        return isDefault;
    }

    // Besides 'case null, default' a label has either constants or patterns
    private void CheckCombination(CaseSwitchLabelSyntax syntax)
    {
        SeparatedSyntaxList<PatternSyntax> alternatives = syntax.Patterns;
        if (alternatives.Count == 1 || alternatives.Count == 2 && IsNullPattern(alternatives[0]) && alternatives[1] is DefaultPatternSyntax)
            return;

        int constantCount = alternatives.Count(static p => p is ConstantPatternSyntax && !IsNullPattern(p));
        int patternCount = alternatives.Count(static p => p is not (ConstantPatternSyntax or DefaultPatternSyntax));
        if (constantCount != alternatives.Count && patternCount != alternatives.Count)
            Report("CNJ_SWITCH013", "A case label can only combine constants with constants, patterns with patterns, and 'null' with 'default'.", syntax.Span);
    }

    ///<returns>Null when the guard is always true</returns>
    private BoundExpression? BindGuard(ExpressionSyntax syntax, List<LocalVariableSymbol> variables)
    {
        int scope = _variables.Count;
        _variables.AddRange(variables);
        int outerGuardStart = _guardStart;
        _guardStart = _variables.Count;
        BoundExpression guard = BindCondition(syntax);
        _guardStart = outerGuardStart;
        _variables.RemoveRange(scope, _variables.Count - scope);
        variables.AddRange(GetPatternScope(syntax).WhenTrue);
        if (FlowAnalysis.IsConstant(guard, false))
            Report("CNJ_SWITCH012", "The guard is always false.", syntax.Span);

        return FlowAnalysis.IsConstant(guard, true) ? null : guard;
    }

    private void BindNullCase(PatternSyntax syntax, SwitchLabels labels, ImmutableArray<BoundSwitchCase>.Builder cases)
    {
        if (!labels.HasErrors && !TypeFacts.IsReference(labels.SelectorType))
            Report("CNJ_CONV001", $"'null' cannot be converted to '{TypeFacts.Display(labels.SelectorType)}'.", syntax.Span);
        else if (labels.HasNull)
            Report("CNJ_SWITCH005", "The case label 'null' is repeated.", syntax.Span);
        else if (labels.HasDefault)
            ReportUnreachableCase(syntax);

        labels.HasNull = true;
        cases.Add(new BoundNullCase(syntax));
    }

    private BoundSwitchCase? BindCaseConstant(ExpressionSyntax syntax, SwitchLabels labels)
    {
        // The simple name of an enum constant is looked up in the enum itself
        TypeSymbol selectorType = labels.SelectorType;
        if (TypeFacts.IsSystemEnum(selectorType))
            return BindSystemEnumCase(syntax, labels);

        BoundExpression value = selectorType is SourceTypeSymbol selectorEnum && selectorEnum.IsEnum && syntax is IdentifierNameSyntax name
            ? BindConstantOfEnum(name, selectorEnum)
            : BindValue(syntax);
        if (value.HasErrors || TypeFacts.IsError(selectorType))
            return null;

        if (value is BoundFieldExpression field && field.Field is SourceFieldSymbol enumConstant && enumConstant.IsEnumConstant)
        {
            if (!Conversions.IsSubtype(enumConstant.Type, selectorType))
            {
                ReportNoConversion(enumConstant.Type, selectorType, syntax.Span);
                return null;
            }

            CheckConstant(enumConstant, enumConstant.Name, enumConstant.Type);
            return new BoundEnumConstantCase(syntax, enumConstant);
        }

        TypeSymbol? constantType = TypeFacts.IsString(selectorType) ? selectorType : IsSwitchPrimitive(KnownTypes.Unbox(selectorType)) ? KnownTypes.Unbox(selectorType) : null;
        if (constantType is null)
        {
            Report("CNJ_SWITCH006", $"A constant of type '{TypeFacts.Display(value.Type)}' cannot be a label of a switch over '{TypeFacts.Display(selectorType)}'.", syntax.Span);
            return null;
        }

        // The rules for a wrapper differ, a char converts to int but not to Integer
        if (Convert(value, selectorType).HasErrors)
            return null;

        value = Convert(value, constantType);
        if (!value.ConstantValueOpt.HasValue)
        {
            Report("CNJ_SWITCH004", "A case label must be a constant.", syntax.Span);
            return null;
        }

        CheckConstant(value.ConstantValueOpt.Value, ConstantFolder.ToText(value.ConstantValueOpt.Value), selectorType);
        return new BoundConstantCase(syntax, value.ConstantValueOpt.Value);

        void CheckConstant(object constant, string text, TypeSymbol type) => CheckCaseConstant(syntax, labels, constant, text, type);
    }

    private void CheckCaseConstant(ExpressionSyntax syntax, SwitchLabels labels, object constant, string text, TypeSymbol type)
    {
        if (!labels.Constants.Add(constant))
            Report("CNJ_SWITCH005", $"The case label '{text}' is repeated.", syntax.Span);
        else if (labels.Patterns.Exists(p => p is BoundTypePattern && Conversions.IsSubtype(type, p.Type)))
            ReportUnreachableCase(syntax);
    }

    // Constants of a C# enum with different names can have the same value
    private BoundSwitchCase? BindSystemEnumCase(ExpressionSyntax syntax, SwitchLabels labels)
    {
        TypeSymbol type = labels.SelectorType;
        BoundExpression value;
        if (syntax is not IdentifierNameSyntax name)
            value = BindValue(syntax);
        else if (MemberLookup.FindFields(type, name.Identifier.ValueText ?? "") is [FieldSymbol constant] && constant.IsConst)
            value = Record(syntax, new BoundFieldExpression(syntax, receiver: null, constant, constantValue: default));
        else
        {
            Report("CNJ_NAME006", $"Cannot find the constant '{name.Identifier.ValueText}' in '{type.Name}'.", syntax.Span);
            return null;
        }

        if (value.HasErrors)
            return null;
        if (value.Type != type || value is not BoundFieldExpression field || !field.Field.ConstantValueOpt.HasValue)
        {
            Report("CNJ_SWITCH004", $"A case label must be a constant of '{TypeFacts.Display(type)}'.", syntax.Span);
            return null;
        }

        CheckCaseConstant(syntax, labels, field.Field.ConstantValueOpt.Value, field.Field.Name, type);
        return new BoundConstantCase(syntax, field.Field.ConstantValueOpt.Value);
    }

    private BoundExpression BindConstantOfEnum(IdentifierNameSyntax syntax, SourceTypeSymbol type)
    {
        string name = syntax.Identifier.ValueText ?? "";
        if (type.EnumConstants.FirstOrDefault(c => c.Name == name) is SourceFieldSymbol constant)
            return Record(syntax, new BoundFieldExpression(syntax, receiver: null, constant, constantValue: default));

        // The parser has already reported a missing name
        if (name.Length != 0)
            Report("CNJ_NAME006", $"Cannot find the constant '{name}' in '{type.Name}'.", syntax.Span);

        return Bad(syntax);
    }

    // Reachability of labels

    private void CheckReachable(SyntaxNode syntax, SwitchLabels labels, Predicate<BoundPattern> dominates)
    {
        if (labels.HasDefault || labels.Patterns.Exists(dominates))
            ReportUnreachableCase(syntax);
    }

    private void ReportUnreachableCase(SyntaxNode syntax)
        => Report("CNJ_SWITCH007", "The case can never be selected, because an earlier one covers all of its values.", syntax.Span);

    ///<summary>Whether the first pattern matches everything that the second one does</summary>
    private bool Dominates(BoundPattern first, BoundPattern second)
    {
        if (first is BoundTypePattern)
            return Conversions.IsSubtype(second.Type, first.Type);

        return first is BoundRecordPattern firstRecord && second is BoundRecordPattern secondRecord && firstRecord.Record == secondRecord.Record &&
            firstRecord.Components.Zip(secondRecord.Components, Dominates).All(static d => d);
    }
}
