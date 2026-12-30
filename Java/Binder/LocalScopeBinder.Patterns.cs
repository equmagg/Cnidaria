using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Cnidaria.Cs;

namespace Cnidaria.Java;

internal sealed partial class LocalScopeBinder
{
    ///<summary>Holds the pattern variables that are assigned when a condition has one of the values</summary>
    private readonly record struct PatternScope(ImmutableArray<LocalVariableSymbol> WhenTrue, ImmutableArray<LocalVariableSymbol> WhenFalse)
    {
        public static PatternScope Empty { get; } = new([], []);
        public bool IsEmpty => WhenTrue.IsEmpty && WhenFalse.IsEmpty;
        public PatternScope Negate() => new(WhenFalse, WhenTrue);
    }

    // Only the conditions with pattern variables have an entry
    private readonly Dictionary<ExpressionSyntax, PatternScope> _patternScopes = new(ReferenceEqualityComparer.Instance);

    private PatternScope GetPatternScope(ExpressionSyntax condition) => _patternScopes.TryGetValue(condition, out PatternScope scope) ? scope : PatternScope.Empty;

    private void SetPatternScope(ExpressionSyntax condition, PatternScope scope)
    {
        if (!scope.IsEmpty)
            _patternScopes[condition] = scope;
    }

    private PatternScope CombineScopes(PatternScope left, PatternScope right, bool isAnd, TextSpan position)
    {
        if (left.IsEmpty && right.IsEmpty)
            return PatternScope.Empty;

        // Either operand can decide the other value, so its variables would not be definitely assigned
        CheckDistinct(isAnd ? left.WhenFalse : left.WhenTrue, isAnd ? right.WhenFalse : right.WhenTrue, position);
        return isAnd ? new PatternScope(left.WhenTrue.AddRange(right.WhenTrue), []) : new PatternScope([], left.WhenFalse.AddRange(right.WhenFalse));
    }

    // The value alone does not tell which operands have matched, so the variables of a conditional expression are never in scope behind it
    private void CheckConditionalScopes(PatternScope condition, PatternScope whenTrue, PatternScope whenFalse, TextSpan position)
    {
        CheckDistinct(condition.WhenTrue, whenFalse.WhenTrue.AddRange(whenFalse.WhenFalse), position);
        CheckDistinct(condition.WhenFalse, whenTrue.WhenTrue.AddRange(whenTrue.WhenFalse), position);
        CheckDistinct(whenTrue.WhenTrue, whenFalse.WhenTrue, position);
        CheckDistinct(whenTrue.WhenFalse, whenFalse.WhenFalse, position);
    }

    private void CheckDistinct(ImmutableArray<LocalVariableSymbol> left, ImmutableArray<LocalVariableSymbol> right, TextSpan position)
    {
        foreach (LocalVariableSymbol variable in right)
        {
            if (left.Any(v => v.Name == variable.Name))
                Report("CNJ_LOCAL006", $"The pattern variable '{variable.Name}' is declared by both operands, only one of which has to match.", position);
        }
    }

    private BoundExpression BindValue(ExpressionSyntax syntax, ImmutableArray<LocalVariableSymbol> patternVariables, TypeSymbol? target = null)
    {
        int scope = _variables.Count;
        _variables.AddRange(patternVariables);
        BoundExpression value = BindValue(syntax, target);
        _variables.RemoveRange(scope, _variables.Count - scope);
        return value;
    }

    ///<summary>Returns the pattern variables of a condition that the statements behind can use, JLS 6.3.2</summary>
    private ImmutableArray<LocalVariableSymbol> GetIntroducedVariables(BoundStatement statement)
    {
        if (statement is BoundLabeledStatement labeled)
            return CompletionAnalysis.CanReach(labeled.Statement, labeled.BreakLabel) ? [] : GetIntroducedVariables(labeled.Statement);

        ExpressionSyntax? condition = statement.Syntax switch
        {
            IfStatementSyntax ifStatement => ifStatement.Condition,
            WhileStatementSyntax whileStatement => whileStatement.Condition,
            DoStatementSyntax doStatement => doStatement.Condition,
            ForStatementSyntax forStatement => forStatement.Condition,
            _ => null,
        };
        PatternScope scope = condition is null ? PatternScope.Empty : GetPatternScope(condition);
        if (scope.IsEmpty)
            return [];

        if (statement is BoundLoopStatement loop)
            return CompletionAnalysis.CanReach(loop.Body, loop.BreakLabel) ? [] : scope.WhenFalse;

        var branch = (BoundIfStatement)statement;
        bool trueCompletes = CompletionAnalysis.CanComplete(branch.WhenTrue);
        bool falseCompletes = branch.WhenFalseOpt is null || CompletionAnalysis.CanComplete(branch.WhenFalseOpt);
        if (trueCompletes == falseCompletes)
            return [];

        return falseCompletes ? scope.WhenFalse : scope.WhenTrue;
    }

    // Patterns

    ///<param name="inputType">The type of the tested value, an error type leaves the pattern unchecked</param>
    ///<param name="isNested">The pattern tests a record component</param>
    ///<param name="variables">Gets the declared variables, also after an error</param>
    ///<returns>Null after an error was reported</returns>
    private BoundPattern? BindPattern(PatternSyntax syntax, TypeSymbol inputType, bool isNested, List<LocalVariableSymbol> variables)
    {
        BoundPattern? pattern = syntax switch
        {
            TypePatternSyntax typePattern => CreateTypePattern(syntax, BindType(typePattern.Type), variable: null, inputType),
            DeclarationPatternSyntax declaration => BindDeclarationPattern(declaration, inputType, isNested, variables),
            RecordPatternSyntax record => BindRecordPattern(record, inputType, variables),
            UnnamedPatternSyntax => CreateTypePattern(syntax, inputType, variable: null, inputType),
            _ => throw new InvalidOperationException($"Unexpected pattern: {syntax.Kind}"),
        };
        return pattern is null ? null : Record(syntax, pattern);
    }

    private BoundTypePattern? BindDeclarationPattern(DeclarationPatternSyntax syntax, TypeSymbol inputType, bool isNested, List<LocalVariableSymbol> variables)
    {
        bool isFinal = BindVariableModifiers(syntax.Annotations, syntax.Modifiers);
        TypeSymbol? type = BindVariableType(syntax.Type);
        if (type is null && !isNested)
            Report("CNJ_PATTERN001", "'var' is only allowed for the components of a record.", syntax.Type.Span);

        type ??= isNested ? inputType : BoundBadExpression.ErrorType;
        SyntaxToken identifier = syntax.Identifier;
        LocalVariableSymbol? variable = null;
        if (identifier.Kind != SyntaxKind.UnderscoreKeyword)
        {
            variable = new LocalVariableSymbol(identifier.ValueText ?? "", _owner, type, isFinal, syntax);
            if (Recorder is not null)
                Recorder.DeclaredSymbols[syntax] = variable;
            if (variables.Exists(v => v.Name == variable.Name) || LookupVariable(variable.Name) is not null)
                Report("CNJ_LOCAL001", $"The variable '{variable.Name}' is already declared in this method.", identifier.Span);

            variables.Add(variable);
        }

        return CreateTypePattern(syntax, type, variable, inputType);
    }

    private BoundTypePattern? CreateTypePattern(PatternSyntax syntax, TypeSymbol type, LocalVariableSymbol? variable, TypeSymbol inputType)
        => CheckPatternType(syntax, type, inputType) ? new BoundTypePattern(syntax, type, variable, Conversions.IsSubtype(inputType, type)) : null;

    private bool CheckPatternType(PatternSyntax syntax, TypeSymbol type, TypeSymbol inputType)
    {
        if (TypeFacts.IsError(type) || TypeFacts.IsError(inputType))
            return false;

        bool isReference = TypeFacts.IsReference(type) && TypeFacts.IsReference(inputType);
        if (type == inputType || TypeFacts.IsNull(inputType) && isReference)
            return true;
        if (isReference && Conversions.IsCastable(inputType, type))
        {
            if (Relations.IsCheckedCast(inputType, type))
                return true;

            Report("CNJ_PATTERN005", $"A value of '{TypeFacts.Display(inputType)}' cannot be tested for '{TypeFacts.Display(type)}', because the type arguments do not exist at run time.", syntax.Span);
            return false;
        }

        if (!isReference && Conversions.ClassifyCast(inputType, type).Exists)
            ReportUnsupported("Patterns that convert primitive values", syntax.Span);
        else
            Report("CNJ_CONV001", $"'{TypeFacts.Display(inputType)}' cannot be converted to '{TypeFacts.Display(type)}'.", syntax.Span);

        return false;
    }

    private BoundRecordPattern? BindRecordPattern(RecordPatternSyntax syntax, TypeSymbol inputType, List<LocalVariableSymbol> variables)
    {
        TypeSymbol type = BindType(syntax.Type);
        // The type arguments that are left out follow from the tested value
        if (TypeRelations.IsRaw(type) && !TypeFacts.IsError(inputType) && !TypeFacts.IsNull(inputType))
            type = Relations.InferSubtype((NamedTypeSymbol)type, inputType) ?? type;

        ImmutableArray<RecordComponent> components = [];
        bool isValid = CheckPatternType(syntax, type, inputType);
        if (TypeRelations.GetDefinition(type) is SourceTypeSymbol source && source.IsRecord)
        {
            components = source.RecordComponents;
            if (components.Length != syntax.Subpatterns.Count)
            {
                Report("CNJ_PATTERN002", $"The record '{source.Name}' has {components.Length} components, but the pattern has {syntax.Subpatterns.Count}.", syntax.Span);
                isValid = false;
            }
        }
        else if (!TypeFacts.IsError(type))
        {
            Report("CNJ_PATTERN003", $"'{TypeFacts.Display(type)}' is not a record.", syntax.Type.Span);
            isValid = false;
        }

        ImmutableArray<BoundPattern>.Builder subpatterns = ImmutableArray.CreateBuilder<BoundPattern>(syntax.Subpatterns.Count);
        for (int i = 0; i < syntax.Subpatterns.Count; i++)
        {
            TypeSymbol componentType = i < components.Length ? Relations.GetComponentType(components[i], (NamedTypeSymbol)type) : BoundBadExpression.ErrorType;
            BoundPattern? subpattern = BindPattern(syntax.Subpatterns[i], componentType, isNested: true, variables);
            if (subpattern is null)
                isValid = false;
            else
                subpatterns.Add(subpattern);
        }

        return isValid ? new BoundRecordPattern(syntax, (NamedTypeSymbol)type, subpatterns.ToImmutable()) : null;
    }
}
