using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;

namespace Cnidaria.Cpp;

internal sealed partial class Binder
{
    /// <summary>Collects what is known about the arguments of a template so far</summary>
    private sealed class Deduction(int count)
    {
        public TemplateArgument?[] Arguments { get; private set; } = new TemplateArgument?[count];
        public List<TemplateArgument?>?[] Packs { get; private set; } = new List<TemplateArgument?>?[count];

        /// <summary>Gets how many arguments the program gives itself for each parameter</summary>
        public int[] GivenCounts { get; } = new int[count];

        /// <summary>Gets the element that is being deduced while a pattern is repeated for a pack</summary>
        public int? Element { get; set; }

        /// <summary>Tells that types can differ in what a call converts</summary>
        public bool IsCall { get; init; }

        public (TemplateArgument?[], List<TemplateArgument?>?[]) Save()
            => ((TemplateArgument?[])Arguments.Clone(), [.. Packs.Select(static pack => pack is null ? null : new List<TemplateArgument?>(pack))]);

        public void Restore((TemplateArgument?[] Arguments, List<TemplateArgument?>?[] Packs) saved)
            => (Arguments, Packs) = saved;

        public bool IsGiven(TemplateParameterTypeSymbol parameter)
            => parameter.IsPack ? Element < GivenCounts[parameter.Ordinal] : GivenCounts[parameter.Ordinal] != 0;

        public bool Deduce(TemplateParameterTypeSymbol parameter, TemplateArgument argument)
        {
            if (!parameter.IsPack)
                return Set(ref Arguments[parameter.Ordinal], argument);

            // A pack that is not expanded here stands for all of its elements
            if (Element is not int index)
                return true;

            List<TemplateArgument?> pack = Packs[parameter.Ordinal] ??= [];
            while (pack.Count <= index)
                pack.Add(null);
            TemplateArgument? element = pack[index];
            bool isSame = Set(ref element, argument);
            pack[index] = element;
            return isSame;
        }

        private static bool Set(ref TemplateArgument? known, TemplateArgument argument)
        {
            if (known is null)
            {
                known = argument;
                return true;
            }

            // The type of a value comes from the parameter, not from where the value was found
            return known.Equals(argument) || (known.Kind == TemplateArgumentKind.Value && argument.Kind == TemplateArgumentKind.Value && known.Value == argument.Value);
        }
    }

    // Matching

    private bool MatchArguments(Deduction deduction, ImmutableArray<TemplateArgument> patterns, ImmutableArray<TemplateArgument> actuals)
    {
        patterns = Flatten(patterns);
        actuals = Flatten(actuals);
        for (int i = 0; i < patterns.Length; i++)
        {
            if (patterns[i].Kind == TemplateArgumentKind.Expansion)
            {
                if (i != patterns.Length - 1)
                    return true;
                return MatchElements(deduction, actuals[Math.Min(i, actuals.Length)..], patterns[i].Elements[0], MatchArgument);
            }

            if (i >= actuals.Length || !MatchArgument(deduction, patterns[i], actuals[i]))
                return false;
        }

        return actuals.Length <= patterns.Length;
    }

    private static bool MatchElements<T>(Deduction deduction, ImmutableArray<T> actuals, T pattern, Func<Deduction, T, T, bool> match, int start = 0)
    {
        int? outer = deduction.Element;
        bool isMatch = true;
        for (int i = 0; i < actuals.Length && isMatch; i++)
        {
            deduction.Element = start + i;
            isMatch = match(deduction, pattern, actuals[i]);
        }

        deduction.Element = outer;
        return isMatch;
    }

    private bool MatchArgument(Deduction deduction, TemplateArgument pattern, TemplateArgument actual)
    {
        // Between two patterns, one expansion matches another
        if (actual.Kind == TemplateArgumentKind.Expansion)
            return deduction.Element is not null && MatchArgument(deduction, pattern, actual.Elements[0]);

        return pattern.Kind switch
        {
            TemplateArgumentKind.Unknown => true,
            TemplateArgumentKind.Type => actual.Kind == TemplateArgumentKind.Type && MatchType(deduction, pattern.Type, actual.Type),
            TemplateArgumentKind.Parameter => actual.Kind != TemplateArgumentKind.Type && deduction.Deduce((TemplateParameterTypeSymbol)pattern.Type.Type, actual),
            TemplateArgumentKind.Value => actual.Kind == TemplateArgumentKind.Value && pattern.Value == actual.Value,
            _ => pattern.Equals(actual),
        };
    }

    /// <summary>Matches a type against a pattern</summary>
    /// <param name="isRelaxed">Allows the pattern to have more qualifiers</param>
    private bool MatchType(Deduction deduction, QualifiedType pattern, QualifiedType actual, bool isRelaxed = false)
    {
        if (!pattern.Type.IsDependent)
        {
            return pattern == actual
                || (isRelaxed && (actual.ObjectQualifiers & ~pattern.ObjectQualifiers) == 0 && ReferenceEquals(_types.Unqualify(pattern).Type, _types.Unqualify(actual).Type))
                || (deduction.IsCall && actual.Type is FunctionTypeSymbol function && function.IsNoexcept && ReferenceEquals(_types.WithNoexcept(function, false), pattern.Type));
        }

        switch (pattern.Type)
        {
            case DependentTypeSymbol:
                return true;

            case TemplateParameterTypeSymbol parameter:
                bool ignoresQualifiers = actual.Type is ReferenceTypeSymbol or FunctionTypeSymbol;
                if (!isRelaxed && !ignoresQualifiers && (pattern.Qualifiers & ~actual.ObjectQualifiers) != 0)
                    return false;
                if (ignoresQualifiers && !isRelaxed && pattern.Qualifiers != TypeQualifiers.None)
                    return false;
                return deduction.Deduce(parameter, TemplateArgument.FromType(RemoveQualifiers(actual, pattern.Qualifiers)));

            case PackExpansionTypeSymbol expansion:
                return actual.Type is PackExpansionTypeSymbol other && MatchType(deduction, expansion.Pattern, other.Pattern);
        }

        if (pattern.Qualifiers != actual.Qualifiers && !(isRelaxed && (actual.Qualifiers & ~pattern.Qualifiers) == 0))
            return false;

        switch (pattern.Type)
        {
            case PointerTypeSymbol pointer:
                return actual.Type is PointerTypeSymbol actualPointer && MatchType(deduction, pointer.PointeeType, actualPointer.PointeeType, isRelaxed);

            case MemberPointerTypeSymbol member:
                return actual.Type is MemberPointerTypeSymbol actualMember
                    && MatchType(deduction, new QualifiedType(member.ClassType), new QualifiedType(actualMember.ClassType))
                    && MatchType(deduction, member.MemberType, actualMember.MemberType, isRelaxed);

            case ReferenceTypeSymbol reference:
                return actual.Type is ReferenceTypeSymbol actualReference && reference.IsRValue == actualReference.IsRValue && MatchType(deduction, reference.ReferredType, actualReference.ReferredType);

            case ArrayTypeSymbol array:
                return actual.Type is ArrayTypeSymbol actualArray && array.Length == actualArray.Length && MatchType(deduction, array.ElementType, actualArray.ElementType, isRelaxed);

            case DependentArrayTypeSymbol array when actual.Type is DependentArrayTypeSymbol dependent && dependent.Length is TemplateParameterTypeSymbol length:
                return MatchType(deduction, array.ElementType, dependent.ElementType, isRelaxed) && (array.Length is null || deduction.Deduce(array.Length, TemplateArgument.FromParameter(length)));

            case DependentArrayTypeSymbol array:
                return actual.Type is ArrayTypeSymbol bounded && bounded.Length is long count
                    && MatchType(deduction, array.ElementType, bounded.ElementType, isRelaxed)
                    && (array.Length is null || deduction.Deduce(array.Length, TemplateArgument.FromValue(_facts.SizeType, ConstantValue.FromInteger(count))));

            case FunctionTypeSymbol function:
                return actual.Type is FunctionTypeSymbol actualFunction
                    && function.IsVariadic == actualFunction.IsVariadic
                    && function.Qualifiers == actualFunction.Qualifiers
                    && function.ReferenceQualifier == actualFunction.ReferenceQualifier
                    && (function.IsNoexcept == actualFunction.IsNoexcept || (deduction.IsCall && actualFunction.IsNoexcept))
                    && MatchType(deduction, function.ReturnType, actualFunction.ReturnType)
                    && MatchParameters(deduction, function.ParameterTypes, actualFunction.ParameterTypes);

            case DependentClassTypeSymbol @class:
                (Symbol? template, ImmutableArray<TemplateArgument> arguments) = actual.Type switch
                {
                    ClassSymbol made => (made.Template, made.TemplateArguments),
                    DependentClassTypeSymbol dependent => (dependent.Template, dependent.Arguments),
                    _ => ((Symbol?)null, []),
                };
                if (template is null)
                    return false;

                bool isMatch = @class.Template is TemplateParameterTypeSymbol parameter
                    ? deduction.Deduce(parameter, template is TemplateParameterTypeSymbol other ? TemplateArgument.FromParameter(other) : TemplateArgument.FromTemplate(template))
                    : ReferenceEquals(@class.Template, template);
                return isMatch && MatchArguments(deduction, @class.Arguments, arguments);

            default:
                return false;
        }
    }

    private bool MatchParameters(Deduction deduction, ImmutableArray<QualifiedType> patterns, ImmutableArray<QualifiedType> actuals)
    {
        for (int i = 0; i < patterns.Length; i++)
        {
            if (patterns[i].Type is PackExpansionTypeSymbol expansion)
            {
                if (i != patterns.Length - 1)
                    return true;
                return MatchElements(deduction, actuals[Math.Min(i, actuals.Length)..], expansion.Pattern, (state, pattern, actual) => MatchType(state, pattern, actual.Type is PackExpansionTypeSymbol other ? other.Pattern : actual));
            }

            if (i >= actuals.Length || actuals[i].Type is PackExpansionTypeSymbol || !MatchType(deduction, patterns[i], actuals[i]))
                return false;
        }

        return actuals.Length == patterns.Length;
    }

    private QualifiedType RemoveQualifiers(QualifiedType type, TypeQualifiers qualifiers)
        => type.Type is ArrayTypeSymbol array
            ? _types.ArrayOf(RemoveQualifiers(array.ElementType, qualifiers), array.Length)
            : type with { Qualifiers = type.Qualifiers & ~qualifiers };

    private static bool Mentions(TypeSymbol type, Func<TemplateParameterTypeSymbol, bool> predicate)
    {
        return IsMentioned(type);

        bool IsMentioned(TypeSymbol type) => type.IsDependent && type switch
        {
            TemplateParameterTypeSymbol parameter => predicate(parameter),
            PointerTypeSymbol pointer => IsMentioned(pointer.PointeeType.Type),
            MemberPointerTypeSymbol member => IsMentioned(member.ClassType) || IsMentioned(member.MemberType.Type),
            ReferenceTypeSymbol reference => IsMentioned(reference.ReferredType.Type),
            ArrayTypeSymbol array => IsMentioned(array.ElementType.Type),
            DependentArrayTypeSymbol array => IsMentioned(array.ElementType.Type) || (array.Length is not null && predicate(array.Length)),
            PackExpansionTypeSymbol pack => IsMentioned(pack.Pattern.Type),
            FunctionTypeSymbol function => IsMentioned(function.ReturnType.Type) || function.ParameterTypes.Any(parameter => IsMentioned(parameter.Type)),
            DependentClassTypeSymbol @class => (@class.Template is TemplateParameterTypeSymbol template && predicate(template)) || @class.Arguments.Any(IsArgumentMentioned),
            _ => false,
        };

        bool IsArgumentMentioned(TemplateArgument argument) => argument.Kind switch
        {
            TemplateArgumentKind.Type or TemplateArgumentKind.Parameter => IsMentioned(argument.Type.Type),
            TemplateArgumentKind.Pack or TemplateArgumentKind.Expansion => argument.Elements.Any(IsArgumentMentioned),
            _ => false,
        };
    }

    // Completing

    /// <summary>Starts a deduction with the arguments the program gives, or gives null when they do not fit</summary>
    private Deduction? StartDeduction(TemplateDefinition definition, ImmutableArray<TemplateArgument> given, bool isCall)
    {
        var deduction = new Deduction(definition.Parameters.Length) { IsCall = isCall };
        given = Flatten(given.IsDefault ? [] : given);
        int next = 0;
        foreach (TemplateParameterSymbol parameter in definition.Parameters)
        {
            if (next == given.Length)
                return deduction;

            int end = parameter.IsPack ? given.Length : next + 1;
            for (; next < end; next++)
            {
                TemplateArgument? argument = Try(() => ConvertArgument(null, definition, parameter, given[next], [.. deduction.Arguments.Take(parameter.Ordinal).Select(static known => known ?? TemplateArgument.Unknown)]), out bool hasErrors);
                if (argument is null || hasErrors)
                    return null;
                if (parameter.IsPack)
                    (deduction.Packs[parameter.Ordinal] ??= []).Add(argument);
                else
                    deduction.Arguments[parameter.Ordinal] = argument;
                deduction.GivenCounts[parameter.Ordinal]++;
            }
        }

        return next == given.Length ? deduction : null;
    }

    /// <summary>Gives every parameter its argument, using defaults for those that were not deduced</summary>
    private ImmutableArray<TemplateArgument>? FinishDeduction(TemplateDefinition definition, Deduction deduction)
    {
        var arguments = ImmutableArray.CreateBuilder<TemplateArgument>(definition.Parameters.Length);
        foreach (TemplateParameterSymbol parameter in definition.Parameters)
        {
            TemplateArgument? argument;
            if (parameter.IsPack)
            {
                var elements = ImmutableArray.CreateBuilder<TemplateArgument>();
                foreach (TemplateArgument? element in deduction.Packs[parameter.Ordinal] ?? [])
                {
                    if (element is null || ConvertArgument(null, definition, parameter, element, arguments) is not TemplateArgument converted)
                        return null;
                    elements.Add(converted);
                }

                argument = TemplateArgument.FromPack(elements.ToImmutable());
            }
            else if (deduction.Arguments[parameter.Ordinal] is TemplateArgument deduced)
            {
                argument = ConvertArgument(null, definition, parameter, deduced, arguments);
            }
            else
            {
                argument = parameter.Default is null ? null : BindDefault(null, definition, parameter, arguments.ToImmutable());
            }

            if (argument is null)
                return null;
            arguments.Add(argument);
        }

        return arguments.MoveToImmutable();
    }

    private FunctionSymbol? InstantiateDeduced(FunctionSymbol template, Deduction deduction)
    {
        ImmutableArray<TemplateArgument>? arguments = Try(() => FinishDeduction(template.Template!.Definition, deduction), out bool hasErrors);
        return arguments is null || hasErrors || arguments.Value.Any(static argument => argument.IsDependent) ? null : InstantiateFunction(template, arguments.Value);
    }

    // Calls

    /// <summary>Finds the function a template gives for the operands of a call</summary>
    private FunctionSymbol? DeduceCall(FunctionSymbol template, ImmutableArray<TemplateArgument> given, ImmutableArray<Operand> operands, bool allowUser = true)
    {
        TemplateDefinition definition = template.Template!.Definition;
        if (StartDeduction(definition, given, isCall: true) is not Deduction deduction)
            return null;

        ImmutableArray<ParameterSymbol> parameters = template.Parameters;
        for (int i = 0; i < parameters.Length; i++)
        {
            QualifiedType type = parameters[i].Type;
            if (type.Type is PackExpansionTypeSymbol expansion)
            {
                if (i != parameters.Length - 1)
                    continue;

                for (int j = i; j < operands.Length; j++)
                {
                    deduction.Element = j - i;
                    if (!DeduceParameter(deduction, expansion.Pattern, operands[j]))
                        return null;
                }

                deduction.Element = null;
                continue;
            }

            if (i >= operands.Length)
            {
                if (!parameters[i].HasDefault)
                    return null;
                continue;
            }

            // A conversion that cannot work rules the template out before anything is made from it
            if (type.Type.IsDependent ? !DeduceParameter(deduction, type, operands[i]) : !Classify(operands[i], type, allowUser).Exists)
                return null;
        }

        bool takesMore = template.FunctionType.IsVariadic || EndsWithPack(template.FunctionType.ParameterTypes);
        return operands.Length > parameters.Length && !takesMore ? null : InstantiateDeduced(template, deduction);
    }

    private bool DeduceParameter(Deduction deduction, QualifiedType pattern, Operand operand)
    {
        // What the program gives itself takes conversions like an ordinary parameter
        if (!Mentions(pattern.Type, parameter => !deduction.IsGiven(parameter)))
            return true;

        if (operand.Expression is BoundList list)
            return DeduceList(deduction, pattern, list);
        if (operand.Expression is BoundOverloadGroup group)
            return DeduceGroup(deduction, pattern, group);

        QualifiedType actual = operand.Type;
        if (pattern.Type is ReferenceTypeSymbol reference)
        {
            pattern = reference.ReferredType;

            // A forwarding reference keeps the category of its argument
            if (reference.IsRValue && pattern.Type is TemplateParameterTypeSymbol && pattern.Qualifiers == TypeQualifiers.None && operand.Category == ValueCategory.LValue)
                actual = _types.ReferenceTo(actual, isRValue: false);
        }
        else
        {
            pattern = pattern.Unqualified;
            actual = _types.Unqualify(_types.Decay(actual));
        }

        (TemplateArgument?[], List<TemplateArgument?>?[]) saved = deduction.Save();
        if (MatchType(deduction, pattern, actual, isRelaxed: true))
            return true;

        // A pattern for a class template also matches the bases of a class
        (QualifiedType target, QualifiedType source) = pattern.Type is PointerTypeSymbol to && actual.Type is PointerTypeSymbol from ? (to.PointeeType, from.PointeeType) : (pattern, actual);
        if (target.Type is not DependentClassTypeSymbol || source.Type is not ClassSymbol @class)
            return false;

        EnsureComplete(@class);
        foreach (ClassSymbol @base in GetAllBases(@class))
        {
            deduction.Restore(saved);
            saved = deduction.Save();
            if (MatchType(deduction, target, new QualifiedType(@base, source.Qualifiers), isRelaxed: true))
                return true;
        }

        return false;
    }

    private static IEnumerable<ClassSymbol> GetAllBases(ClassSymbol @class)
        => @class.Bases.SelectMany(static @base => GetAllBases(@base.Type).Prepend(@base.Type)).Distinct();

    private bool DeduceList(Deduction deduction, QualifiedType pattern, BoundList list)
    {
        pattern = (pattern.Type as ReferenceTypeSymbol)?.ReferredType ?? pattern;
        QualifiedType element;
        switch (pattern.Type)
        {
            case DependentClassTypeSymbol dependentClass when dependentClass.Template is ClassTemplateSymbol template && dependentClass.Arguments is [TemplateArgument argument] && argument.Kind == TemplateArgumentKind.Type && IsStd(template, "initializer_list"):
                element = argument.Type;
                break;

            case DependentArrayTypeSymbol array:
                element = array.ElementType;
                if (array.Length is not null && !deduction.Deduce(array.Length, TemplateArgument.FromValue(_facts.SizeType, ConstantValue.FromInteger(list.Items.Length))))
                    return false;
                break;

            case ArrayTypeSymbol array:
                element = array.ElementType;
                break;

            // A list has no type, so another argument has to give what is missing
            default:
                return true;
        }

        return !element.Type.IsDependent || list.Items.All(item => DeduceParameter(deduction, element, item));
    }

    private bool DeduceGroup(Deduction deduction, QualifiedType pattern, BoundOverloadGroup group)
    {
        QualifiedType target = (pattern.Type as ReferenceTypeSymbol)?.ReferredType ?? pattern;
        if (group.Functions.Any(static function => function.IsTemplate))
        {
            BoundExpression function = Try(() => ResolveGroup(group), out bool hasErrors);
            return hasErrors || function.HasErrors || DeduceParameter(deduction, pattern, function);
        }

        // Of several overloads, one has to be the only match
        (TemplateArgument?[], List<TemplateArgument?>?[])? match = null;
        foreach (FunctionSymbol function in group.Functions)
        {
            (TemplateArgument?[], List<TemplateArgument?>?[]) saved = deduction.Save();
            if ((!function.HasThis || group.IsMemberAddress) && DeduceParameter(deduction, pattern, GetFunctionOperand(function)))
            {
                if (match is not null || target.Type is TemplateParameterTypeSymbol && group.Functions.Length > 1)
                {
                    deduction.Restore(saved);
                    return true;
                }

                match = deduction.Save();
            }

            deduction.Restore(saved);
        }

        if (match is null)
            return false;
        deduction.Restore(match.Value);
        return true;
    }

    /// <summary>Finds the function a template gives for a known type of the function</summary>
    private FunctionSymbol? DeduceFromType(FunctionSymbol template, ImmutableArray<TemplateArgument> given, FunctionTypeSymbol type)
    {
        if (StartDeduction(template.Template!.Definition, given, isCall: true) is not Deduction deduction)
            return null;

        FunctionTypeSymbol pattern = template.FunctionType;
        bool isMatch = pattern.IsVariadic == type.IsVariadic
            && pattern.Qualifiers == type.Qualifiers
            && pattern.ReferenceQualifier == type.ReferenceQualifier
            && MatchParameters(deduction, pattern.ParameterTypes, type.ParameterTypes)
            && (ContainsPlaceholder(pattern.ReturnType) || MatchType(deduction, pattern.ReturnType, type.ReturnType));
        if (!isMatch || InstantiateDeduced(template, deduction) is not FunctionSymbol function)
            return null;

        ResolveReturnType(function);
        return function.FunctionType.HasSameParameters(type) && function.FunctionType.ReturnType == type.ReturnType ? function : null;
    }

    /// <summary>Finds the conversion function a template gives for a type</summary>
    private FunctionSymbol? DeduceConversion(FunctionSymbol template, QualifiedType to)
    {
        QualifiedType pattern = template.FunctionType.ReturnType;
        pattern = (pattern.Type as ReferenceTypeSymbol)?.ReferredType ?? pattern.Unqualified;
        QualifiedType target = (to.Type as ReferenceTypeSymbol)?.ReferredType ?? to.Unqualified;
        return StartDeduction(template.Template!.Definition, [], isCall: true) is Deduction deduction && MatchType(deduction, pattern, target, isRelaxed: true)
            ? InstantiateDeduced(template, deduction)
            : null;
    }

    private void ResolveReturnType(FunctionSymbol function)
    {
        if (ContainsPlaceholder(function.FunctionType.ReturnType))
            DefinePending(function);
    }

    /// <summary>Gets the only function a group can mean without a type to choose by</summary>
    private FunctionSymbol? GetOnlyFunction(BoundOverloadGroup group)
    {
        if (group.Functions is [FunctionSymbol function] && !function.IsTemplate)
            return function;
        if (group.TemplateArguments.IsDefaultOrEmpty)
            return null;

        ImmutableArray<FunctionSymbol> functions = [.. group.Functions
            .Where(static function => function.IsTemplate)
            .Select(template => StartDeduction(template.Template!.Definition, group.TemplateArguments, isCall: false) is Deduction deduction ? InstantiateDeduced(template, deduction) : null)
            .OfType<FunctionSymbol>()];
        return functions is [FunctionSymbol single] ? single : null;
    }

    // Partial ordering

    /// <summary>Compares two functions whose conversions are equally good, giving a negative number when the first is better</summary>
    private int CompareFunctions(FunctionSymbol first, FunctionSymbol second)
    {
        if (first.PrimaryTemplate is null != second.PrimaryTemplate is null)
            return first.PrimaryTemplate is null ? -1 : 1;

        if (first.PrimaryTemplate is not FunctionSymbol left || second.PrimaryTemplate is not FunctionSymbol right)
        {
            if (first.Constraint is null && second.Constraint is null)
                return 0;
            return CompareConstraints(GetConstraintParts(first), GetConstraintParts(second));
        }

        if (ReferenceEquals(left, right))
            return 0;
        bool isFirst = IsMoreSpecialized(left, right);
        if (isFirst != IsMoreSpecialized(right, left))
            return isFirst ? -1 : 1;

        // A deduction guide the program declares comes before the one of a constructor, which has no return type
        return left.Template!.IsGuide && left.FunctionType.ReturnType.Type.IsVoid != right.FunctionType.ReturnType.Type.IsVoid
            ? left.FunctionType.ReturnType.Type.IsVoid ? 1 : -1
            : 0;
    }

    private static int CompareConstraints(HashSet<object> first, HashSet<object> second)
        => first.IsProperSupersetOf(second) ? -1 : second.IsProperSupersetOf(first) ? 1 : 0;

    private bool IsMoreSpecialized(FunctionSymbol first, FunctionSymbol second)
    {
        ImmutableArray<QualifiedType> left = [.. first.Parameters.Select(static parameter => parameter.Type)];
        ImmutableArray<QualifiedType> right = [.. second.Parameters.Select(static parameter => parameter.Type)];
        if (first.FunctionKind == FunctionKind.Conversion && second.FunctionKind == FunctionKind.Conversion)
            (left, right) = ([first.FunctionType.ReturnType], [second.FunctionType.ReturnType]);

        // Only parameters that both have take part, as the others got default arguments
        if (!EndsWithPack(left) && !EndsWithPack(right))
        {
            int count = Math.Min(left.Length, right.Length);
            (left, right) = (left[..count], right[..count]);
        }

        bool isFirst = Covers(second.Template!.Definition, right, left);
        bool isSecond = Covers(first.Template!.Definition, left, right);
        if (isFirst != isSecond)
            return isFirst;
        if (!isFirst)
            return false;

        int comparison = CompareReferences(left, right);
        if (comparison == 0)
            comparison = (EndsWithPack(left), EndsWithPack(right)) switch
            {
                (false, true) => -1,
                (true, false) => 1,
                _ => 0,
            };
        if (comparison == 0)
            comparison = CompareConstraints(GetConstraintParts(first.Template.Definition), GetConstraintParts(second.Template.Definition));
        return comparison < 0;

        bool Covers(TemplateDefinition definition, ImmutableArray<QualifiedType> patterns, ImmutableArray<QualifiedType> actuals)
            => MatchParameters(new Deduction(definition.Parameters.Length), Strip(patterns), Strip(actuals));

        // References and outer qualifiers do not matter for what a parameter takes
        ImmutableArray<QualifiedType> Strip(ImmutableArray<QualifiedType> types) => [.. types.Select(StripType)];

        QualifiedType StripType(QualifiedType type) => type.Type switch
        {
            PackExpansionTypeSymbol pack => GetPackType(StripType(pack.Pattern)),
            ReferenceTypeSymbol reference => _types.Unqualify(reference.ReferredType),
            _ => _types.Unqualify(type),
        };
    }

    private static bool EndsWithPack(ImmutableArray<QualifiedType> types) => types is [.., QualifiedType last] && last.Type is PackExpansionTypeSymbol;

    // Of references that take the same types, one to an lvalue and one to more qualifiers are the closer match
    private static int CompareReferences(ImmutableArray<QualifiedType> first, ImmutableArray<QualifiedType> second)
    {
        int result = 0;
        foreach ((QualifiedType left, QualifiedType right) in first.Zip(second))
        {
            if (Unpack(left).Type is not ReferenceTypeSymbol x || Unpack(right).Type is not ReferenceTypeSymbol y)
                continue;

            TypeQualifiers extraLeft = x.ReferredType.ObjectQualifiers & ~y.ReferredType.ObjectQualifiers;
            TypeQualifiers extraRight = y.ReferredType.ObjectQualifiers & ~x.ReferredType.ObjectQualifiers;
            int comparison = x.IsRValue != y.IsRValue ? (x.IsRValue ? 1 : -1) : (extraLeft != 0, extraRight != 0) switch
            {
                (true, false) => -1,
                (false, true) => 1,
                _ => 0,
            };
            if (comparison != 0 && result != 0 && comparison != result)
                return 0;
            result = comparison != 0 ? comparison : result;
        }

        return result;

        static QualifiedType Unpack(QualifiedType type) => (type.Type as PackExpansionTypeSymbol)?.Pattern ?? type;
    }

    private bool IsMoreSpecialized(PartialSpecialization first, PartialSpecialization second)
    {
        bool isFirst = MatchArguments(new Deduction(second.Definition.Parameters.Length), second.Arguments, first.Arguments);
        bool isSecond = MatchArguments(new Deduction(first.Definition.Parameters.Length), first.Arguments, second.Arguments);
        return isFirst != isSecond
            ? isFirst
            : isFirst && CompareConstraints(GetConstraintParts(first.Definition), GetConstraintParts(second.Definition)) < 0;
    }

    // Class template arguments

    private static bool IsStd(Symbol symbol, string name)
        => symbol.Name == name && symbol.ContainingSymbol is NamespaceSymbol @namespace && @namespace.IsStd;

    private bool IsDeductionGuide(DeclarationSyntax syntax)
        => syntax is SimpleDeclarationSyntax declaration && declaration.Declarators is [InitDeclaratorSyntax declarator]
            && declarator.Declarator is FunctionDeclaratorSyntax function && function.ReturnType is not null && function.Declarator is NameDeclaratorSyntax name && name.Name is IdentifierNameSyntax
            && declaration.Specifiers.All(static specifier => specifier is ExplicitSpecifierSyntax);

    private void DeclareDeductionGuide(TemplateDefinition definition, InitDeclaratorSyntax declarator)
    {
        if (FindTemplate(FindName(declarator.Declarator)!) is ClassTemplateSymbol template && MakeGuide(template.Name, definition, declarator) is FunctionSymbol guide)
            template.DeductionGuides.Add(guide);
    }

    private FunctionSymbol? MakeGuide(string name, TemplateDefinition definition, InitDeclaratorSyntax declarator)
    {
        FunctionSymbol? guide = Try(() => BindPattern(DeclareArguments(definition, GetPatternArguments(definition.Parameters)), () => BindGuide(name, definition, declarator)), out _);
        if (guide is not null)
            guide.Template = new FunctionTemplate(definition) { IsGuide = true };
        return guide;
    }

    private FunctionSymbol? BindGuide(string name, TemplateDefinition definition, InitDeclaratorSyntax declarator)
    {
        State state = SaveState();
        _scope = new Scope(ScopeKind.Parameters, _scope);
        ImmutableArray<ParameterSymbol> parameters = FindParameterList(declarator.Declarator) is ParameterListSyntax list ? BindParameters(list, out bool hasErrors) : [];
        QualifiedType result = declarator.Declarator is FunctionDeclaratorSyntax function && function.ReturnType is TypeIdSyntax type ? BindTypeId(type) : TypeCatalog.Void;
        RestoreState(state);
        return result.Type.IsError || parameters.Any(static parameter => parameter.Type.Type.IsError)
            ? null
            : new FunctionSymbol(name, _types.Function(result, [.. parameters.Select(parameter => _types.Unqualify(parameter.Type))]), parameters, FunctionKind.Ordinary);
    }

    /// <summary>Finds the class a template means for the arguments of an initializer</summary>
    private QualifiedType? DeduceClass(SyntaxNode syntax, ClassTemplateSymbol template, ImmutableArray<BoundExpression> arguments, BoundList? list)
    {
        if (arguments.Any(static argument => argument.HasErrors))
            return null;

        // An object of a class made from the template is copied
        if (arguments is [BoundExpression single] && single.Type.Type is ClassSymbol source && ReferenceEquals(source.Template, template))
            return new QualifiedType(source);

        ImmutableArray<FunctionSymbol> guides = [.. template.DeductionGuides, .. GetImplicitGuides(template)];
        OverloadResult result = default;
        if (list is not null)
            result = ResolveOverload(guides.Where(static guide => guide.Parameters is [ParameterSymbol first, ..] && IsInitializerList(first.Type)), null, [list]);
        if (result.Best is null)
            result = ResolveOverload(guides, null, arguments);
        if (result.Best is not Candidate best)
        {
            Report(syntax, result.IsAmbiguous
                ? $"The template arguments of '{template.QualifiedName}' are ambiguous."
                : $"The template arguments of '{template.QualifiedName}' cannot be deduced.");
            return null;
        }

        FunctionSymbol guide = best.Function;
        if (!guide.FunctionType.ReturnType.Type.IsVoid)
            return guide.FunctionType.ReturnType;
        return Specialize(syntax, template, guide.TemplateArguments[..template.Parameters.Length]) is TypeSymbol type ? new QualifiedType(type) : null;
    }

    private static bool IsInitializerList(QualifiedType type) => ((type.Type as ReferenceTypeSymbol)?.ReferredType.Type ?? type.Type) switch
    {
        ClassSymbol @class when @class.Template is ClassTemplateSymbol template => IsStd(template, "initializer_list"),
        DependentClassTypeSymbol dependentClass when dependentClass.Template is ClassTemplateSymbol template => IsStd(template, "initializer_list"),
        _ => false,
    };

    private ImmutableArray<FunctionSymbol> GetImplicitGuides(ClassTemplateSymbol template)
    {
        TemplateDefinition definition = template.Definition;
        if (!template.ImplicitGuides.IsDefault || FindClassSpecifier(definition) is not ClassSpecifierSyntax specifier)
            return template.ImplicitGuides.IsDefault ? [] : template.ImplicitGuides;

        var guides = ImmutableArray.CreateBuilder<FunctionSymbol>();
        foreach (DeclarationSyntax member in specifier.Members)
        {
            DeclarationSyntax declaration = Unwrap(member);
            ImmutableArray<TemplateParameterSymbol> parameters = definition.Parameters;
            TemplateDeclarationSyntax? syntax = declaration as TemplateDeclarationSyntax;
            if (syntax is not null)
            {
                parameters = [.. parameters, .. BindTemplateParameters(syntax.ParameterList, parameters.Length)];
                declaration = Unwrap(syntax.Declaration);
            }

            if (FindDeclarator(declaration) is not InitDeclaratorSyntax declarator
                || FindName(declarator.Declarator) is not IdentifierNameSyntax name
                || name.IdentifierToken.Text != template.Name
                || FindParameterList(declarator.Declarator) is not ParameterListSyntax list)
            {
                continue;
            }

            var constructor = new TemplateDefinition(AddPlaceholders(parameters, list), syntax, declaration, definition.Scope);
            if (MakeGuide(template.Name, constructor, declarator) is FunctionSymbol guide)
                guides.Add(guide);
        }

        return template.ImplicitGuides = guides.ToImmutable();
    }
}
