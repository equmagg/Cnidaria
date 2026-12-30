using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Cnidaria.Cs;

namespace Cnidaria.Java;

internal sealed partial class MethodLowerer
{
    // Patterns

    ///<summary>Collects the tests of a pattern, all of which have to succeed in their order</summary>
    private sealed class PatternTests
    {
        public List<Cs.BoundExpression> Conditions { get; } = [];
        ///<summary>Follow the last condition</summary>
        public List<Cs.BoundStatement> SideEffects { get; } = [];
    }

    private Cs.BoundExpression LowerInstanceOf(BoundInstanceOfExpression expression)
    {
        var tests = new PatternTests();
        AddTests(expression.Pattern, LowerExpression(expression.Operand), acceptsNull: false, tests);
        if (tests.SideEffects.Count != 0)
            AddCondition(tests, _factory.Literal(KnownTypes.Boolean, true));

        return tests.Conditions.Aggregate((left, right) => _factory.Binary(BoundBinaryOperatorKind.LogicalAnd, KnownTypes.Boolean, left, right));
    }

    private void AddCondition(PatternTests tests, Cs.BoundExpression condition)
    {
        tests.Conditions.Add(_factory.Sequence([.. tests.SideEffects], condition));
        tests.SideEffects.Clear();
    }

    private void AddTests(BoundPattern pattern, Cs.BoundExpression value, bool acceptsNull, PatternTests tests)
    {
        if (pattern is BoundRecordPattern record)
        {
            LocalSymbol instance = NewLocal("record", Erase(record.Type));
            AddCondition(tests, _factory.IsType(value, instance.Type, instance));
            for (int i = 0; i < record.Components.Length; i++)
                AddTests(record.Components[i], ReadComponent((NamedTypeSymbol)record.Type, record.Record.RecordComponents[i], _factory.Local(instance)), acceptsNull: true, tests);

            return;
        }

        var typePattern = (BoundTypePattern)pattern;
        LocalSymbol? variable = typePattern.VariableOpt is null ? null : GetLocal(typePattern.VariableOpt);
        if (typePattern.IsUnconditional && acceptsNull)
        {
            tests.SideEffects.Add(variable is null ? _factory.Evaluate(value) : _factory.Store(variable, _factory.Coerce(value, variable.Type)));
        }
        else if (variable is not null && TypeFacts.UnderlyingValueType(pattern.Type) is TypeSymbol underlying)
        {
            LocalSymbol unboxed = NewLocal("unboxed", underlying);
            AddCondition(tests, _factory.IsType(value, underlying, unboxed));
            tests.SideEffects.Add(_factory.Store(variable, LowerConversion(_factory.Local(unboxed), underlying, ConversionKind.Boxing, pattern.Type)));
        }
        else
            AddCondition(tests, _factory.IsType(value, TypeFacts.UnderlyingValueType(pattern.Type) ?? Erase(pattern.Type), variable));
    }

    // The exceptions of a written accessor are wrapped, which takes a method of its own
    private Cs.BoundExpression ReadComponent(NamedTypeSymbol record, RecordComponent component, Cs.BoundExpression instance)
    {
        MethodSymbol method = component.Accessor.Syntax is null
            ? Erasure.FindMember((NamedTypeSymbol)instance.Type, Erasure.GetDefinition(component.Accessor))
            : BoundNodeFactory.FindMethod(instance.Type, GetMatchMethodName(component.Accessor));
        return _factory.Coerce(_factory.Call(instance, method), Erase(KnownTypes.Relations.GetComponentType(component, record)));
    }

    public static string GetMatchMethodName(SourceMethodSymbol accessor) => $"<Match>{accessor.Name}";

    // Switches

    private Cs.BoundExpression LowerSwitchExpression(BoundSwitchExpression expression)
    {
        _labelDepths[expression.YieldLabel] = _inlinedFinallies.Count;
        LocalSymbol result = NewLocal("switch_result", Erase(expression.Type));
        _switchResults[expression.YieldLabel] = result;
        var statements = new List<Cs.BoundStatement>();
        _switchExpressionDepth++;
        LowerSwitch(expression.Selector, expression.Sections, isExhaustive: true, breakLabel: null, statements);
        _switchExpressionDepth--;
        statements.Add(_factory.Label(expression.YieldLabel));
        return _factory.Sequence([.. statements], _factory.Local(result));
    }

    ///<param name="breakLabel">Absent in a switch expression, whose sections all end with a jump</param>
    private void LowerSwitch(
        BoundExpression selector, ImmutableArray<BoundSwitchSection> sections, bool isExhaustive, LabelSymbol? breakLabel, List<Cs.BoundStatement> output)
    {
        Cs.BoundExpression value = _factory.Local(NewLocal("selector", Erase(selector.Type)));
        output.Add(_factory.Evaluate(_factory.Assign(value, LowerExpression(selector))));

        ImmutableArray<LabelSymbol> labels = [.. sections.Select(_ => NewLabel("case"))];
        if (TypeFacts.IsReference(selector.Type))
        {
            BoundSwitchSection? nullSection = sections.FirstOrDefault(static s => s.Cases.Any(static c => c is BoundNullCase));
            if (nullSection is not null)
                output.Add(_factory.GotoIf(_factory.IsNull(value), labels[sections.IndexOf(nullSection)], jumpIfTrue: true));
            else if (TypeFacts.UnderlyingValueType(selector.Type) is TypeSymbol primitive)
                output.Add(_factory.Evaluate(LowerConversion(value, selector.Type, ConversionKind.Unboxing, primitive)));
            else
                output.Add(_factory.Evaluate(_factory.CallRuntime("CheckNotNull", Box(value))));
        }

        Cs.BoundExpression constantValue = CaptureConstantValue(value, selector.Type, sections, output);
        LabelSymbol? otherwise = isExhaustive ? null : breakLabel;
        for (int i = 0; i < sections.Length; i++)
        {
            if (sections[i].HasDefault)
                otherwise = labels[i];

            foreach (BoundSwitchCase switchCase in sections[i].Cases)
            {
                if (switchCase is BoundPatternCase patternCase)
                    LowerPatternCase(patternCase, value, labels[i], output);
                else if (switchCase is not BoundNullCase)
                    output.Add(_factory.GotoIf(IsConstant(switchCase, value, IsEnum(selector.Type), constantValue), labels[i], jumpIfTrue: true));
            }
        }

        output.Add(otherwise is null ? _factory.Throw(_factory.CallRuntime("CreateMatchException")) : _factory.Goto(otherwise));
        for (int i = 0; i < sections.Length; i++)
        {
            output.Add(_factory.Label(labels[i]));
            foreach (BoundStatement statement in sections[i].Statements)
                LowerStatement(statement, output);
            if (sections[i].IsRule && breakLabel is not null)
                output.Add(_factory.Goto(breakLabel));
        }
    }

    ///<summary>Returns what the constants of a switch are compared with, an enum is represented by its ordinal number</summary>
    private Cs.BoundExpression CaptureConstantValue(Cs.BoundExpression selector, TypeSymbol type, ImmutableArray<BoundSwitchSection> sections, List<Cs.BoundStatement> output)
    {
        if (!sections.Any(static s => s.Cases.Any(static c => c is BoundConstantCase or BoundEnumConstantCase)))
            return selector;
        if (IsEnum(type))
            return Capture(_factory.Call(selector, BoundNodeFactory.FindMethod(Erasure.Enum, "ordinal")), output);

        return KnownTypes.Unbox(type) is TypeSymbol primitive && primitive != type
            ? Capture(LowerConversion(selector, type, ConversionKind.Unboxing, primitive), output)
            : selector;
    }

    private static bool IsEnum(TypeSymbol type) => type is SourceTypeSymbol source && source.IsEnum;

    private Cs.BoundExpression IsConstant(BoundSwitchCase switchCase, Cs.BoundExpression selector, bool isEnum, Cs.BoundExpression constantValue)
    {
        if (switchCase is BoundEnumConstantCase enumCase)
        {
            return isEnum
                ? _factory.Compare(BoundBinaryOperatorKind.Equals, constantValue, _factory.Int(enumCase.Constant.DeclaringType.EnumConstants.IndexOf(enumCase.Constant)))
                : _factory.Compare(BoundBinaryOperatorKind.Equals, Box(selector), Box(_factory.Field(null, Erasure.GetField(enumCase.Constant))));
        }

        Cs.BoundExpression constant = _factory.Literal(constantValue.Type, ((BoundConstantCase)switchCase).Value);
        return TypeFacts.IsString(constantValue.Type)
            ? _factory.Call(null, BoundNodeFactory.FindMethod(KnownTypes.String, "Equals", KnownTypes.String, KnownTypes.String), constantValue, constant)
            : _factory.Compare(BoundBinaryOperatorKind.Equals, constantValue, constant);
    }

    private void LowerPatternCase(BoundPatternCase patternCase, Cs.BoundExpression selector, LabelSymbol target, List<Cs.BoundStatement> output)
    {
        LabelSymbol next = NewLabel("case_next");
        LabelSymbol matched = NewLabel("case_matched");
        for (int i = 0; i < patternCase.Patterns.Length; i++)
        {
            bool isLast = i == patternCase.Patterns.Length - 1;
            LabelSymbol failed = isLast ? next : NewLabel("pattern_next");
            var tests = new PatternTests();
            // The switch has already dealt with null
            AddTests(patternCase.Patterns[i], selector, acceptsNull: true, tests);
            foreach (Cs.BoundExpression condition in tests.Conditions)
                output.Add(_factory.GotoIf(condition, failed, jumpIfTrue: false));
            output.AddRange(tests.SideEffects);
            if (!isLast)
            {
                output.Add(_factory.Goto(matched));
                output.Add(_factory.Label(failed));
            }
        }

        output.Add(_factory.Label(matched));
        if (patternCase.GuardOpt is not null)
            AddBranch(patternCase.GuardOpt, next, jumpIfTrue: false, output);
        output.Add(_factory.Goto(target));
        output.Add(_factory.Label(next));
    }
}
