using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;

namespace Cnidaria.Cpp;

internal sealed partial class Binder
{
    /// <summary>Holds a function that can be called, with one conversion for every operand</summary>
    /// <param name="Function">The function</param>
    /// <param name="Conversions">The conversions, the first of which is for the object if there is one. It is null for a static function</param>
    /// <param name="IsRewritten">Tells that the function gives the result of another operator or takes the operands the other way round</param>
    private sealed record Candidate(FunctionSymbol Function, ImmutableArray<ImplicitConversion?> Conversions, bool IsRewritten = false)
    {
        public bool IsReversed { get; init; }
    }

    private readonly record struct OverloadResult(Candidate? Best, bool IsAmbiguous, ImmutableArray<Candidate> Candidates);

    private OverloadResult ResolveOverload(
        IEnumerable<FunctionSymbol> functions,
        BoundExpression? receiver,
        ImmutableArray<BoundExpression> arguments,
        ImmutableArray<TemplateArgument> given = default)
        => ChooseCandidate([.. functions.Select(function => Match(function, receiver, arguments, given)).OfType<Candidate>()]);

    private OverloadResult ChooseCandidate(ImmutableArray<Candidate> candidates)
    {
        _cancellationToken.ThrowIfCancellationRequested();

        // The winner beats every other candidate, so one pass finds the only one it can be
        Candidate? best = null;
        foreach (Candidate candidate in candidates)
        {
            if (best is null || !IsBetter(best, candidate))
                best = candidate;
        }

        return best is not null && candidates.All(other => ReferenceEquals(best, other) || IsBetter(best, other))
            ? new OverloadResult(best, false, candidates)
            : new OverloadResult(null, best is not null, candidates);
    }

    private bool IsBetter(Candidate left, Candidate right)
    {
        bool isBetter = false;
        for (int i = 0; i < left.Conversions.Length; i++)
        {
            if (left.Conversions[i] is not ImplicitConversion first || right.Conversions[i] is not ImplicitConversion second)
                continue;

            int comparison = Compare(first, second);
            if (comparison > 0)
                return false;
            isBetter |= comparison < 0;
        }

        if (isBetter)
            return true;
        if (left.IsReversed == right.IsReversed && CompareFunctions(left.Function, right.Function) is not 0 and int order)
            return order < 0;
        if (left.IsRewritten != right.IsRewritten)
            return right.IsRewritten;
        return !left.IsReversed && right.IsReversed;
    }

    /// <summary>Tests whether a function can be called with some arguments</summary>
    private Candidate? Match(FunctionSymbol function, BoundExpression? receiver, ImmutableArray<BoundExpression> arguments, ImmutableArray<TemplateArgument> given = default)
    {
        // An explicit object parameter takes the object like any other argument
        if (function.HasExplicitObject)
            return receiver is null ? null : MatchParameters(function, null, [receiver, .. arguments], given);
        return MatchParameters(function, receiver, arguments, given);
    }

    private Candidate? MatchParameters(FunctionSymbol function, BoundExpression? receiver, ImmutableArray<BoundExpression> arguments, ImmutableArray<TemplateArgument> given)
    {
        if (function.IsTemplate)
        {
            return DeduceCall(function, given, [.. arguments.Select(static argument => (Operand)argument)]) is FunctionSymbol instance
                ? MatchParameters(instance, receiver, arguments, default)
                : null;
        }

        if (!given.IsDefault)
            return null;
        if (arguments.Length < function.RequiredParameterCount || (arguments.Length > function.Parameters.Length && !function.FunctionType.IsVariadic))
            return null;

        var conversions = ImmutableArray.CreateBuilder<ImplicitConversion?>(arguments.Length + 1);
        if (receiver is not null)
        {
            ImplicitConversion? conversion = function.HasThis && !function.IsConstructor ? ClassifyObject(receiver, function) : null;
            if (conversion?.Exists == false)
                return null;
            conversions.Add(conversion);
        }

        for (int i = 0; i < arguments.Length; i++)
        {
            ImplicitConversion conversion = i < function.Parameters.Length ? Classify(arguments[i], function.Parameters[i].Type) : ImplicitConversion.Ellipsis;
            if (!conversion.Exists)
                return null;
            conversions.Add(conversion);
        }

        return new Candidate(function, conversions.ToImmutable());
    }

    // Functions as values

    private BoundExpression ResolveGroup(BoundExpression expression)
    {
        if (expression is BoundMemberPointerAccess access && access.Type.Type.IsFunction)
            return Error(access.Syntax, "What '.*' and '->*' give for a member function can only be called.");
        if (expression is not BoundOverloadGroup group)
            return expression;

        if (GetOnlyFunction(group) is not FunctionSymbol function)
            return Error(group.Syntax, $"'{group.Name}' stands for several functions here.");
        if (group.IsMemberAddress && function.HasThis)
            return MakeMemberPointer(group.Syntax, function, group.NamingClass);
        return function.HasThis || (function.HasExplicitObject && group.Receiver is not null)
            ? Error(group.Syntax, $"The member function '{group.Name}' can only be called.")
            : MakeFunctionExpression(group.Syntax, function);
    }

    private BoundExpression MakeFunctionExpression(SyntaxNode? syntax, FunctionSymbol function)
    {
        if (function.IsDeleted)
            return Error(syntax, $"'{function.ToDisplayString()}' is deleted.");
        ResolveReturnType(function);
        if (ContainsPlaceholder(function.FunctionType.ReturnType))
            return Error(syntax, $"The return type of '{function.Name}' is not known yet.");

        CheckAccess(syntax, function, null);
        MarkUsed(function);
        if (syntax is not null)
            _data.References[syntax] = function;
        return new BoundSymbolExpression(syntax, function, function.Type, ValueCategory.LValue);
    }

    /// <summary>Finds the overload that a pointer or reference to a function can take the address of</summary>
    private FunctionSymbol? FindGroupTarget(BoundOverloadGroup group, QualifiedType to)
    {
        TypeSymbol target = (to.Type as ReferenceTypeSymbol)?.ReferredType.Type ?? to.Type;
        var member = target as MemberPointerTypeSymbol;
        target = member?.MemberType.Type ?? (target as PointerTypeSymbol)?.PointeeType.Type ?? target;
        if (target is not FunctionTypeSymbol type || (member is not null && !group.IsMemberAddress))
            return null;

        FunctionSymbol? best = null;
        foreach (FunctionSymbol function in group.Functions)
        {
            if (function.HasThis != member is not null)
                continue;

            FunctionSymbol? match = function.IsTemplate ? DeduceFromType(function, group.TemplateArguments, type) : group.TemplateArguments.IsDefault ? function : null;
            if (match is not null
                && (ReferenceEquals(match.FunctionType, type) || ReferenceEquals(_types.WithNoexcept(match.FunctionType, false), type))
                && (best is null || CompareFunctions(match, best) < 0))
            {
                best = match;
            }
        }

        return best;
    }

    // Lookup by argument types

    private ImmutableArray<FunctionSymbol> FindArgumentDependent(string name, ImmutableArray<BoundExpression> arguments)
    {
        var classes = new HashSet<ClassSymbol>();
        var namespaces = new List<NamespaceSymbol>();
        foreach (BoundExpression argument in arguments)
            AddAssociated(argument.Type.Type);

        var functions = ImmutableArray.CreateBuilder<FunctionSymbol>();
        for (int i = 0; i < namespaces.Count; i++)
        {
            foreach (FunctionSymbol function in namespaces[i].Scope.LookupLocal(name).OfType<FunctionSymbol>())
            {
                if (!functions.Contains(function) && (!function.IsHiddenFriend || classes.Any(@class => @class.Friends.Contains(function))))
                    functions.Add(function);
            }

            foreach (NamespaceSymbol nested in namespaces[i].Scope.UsingDirectives)
            {
                if (nested.IsInline && ReferenceEquals(nested.ContainingSymbol, namespaces[i]))
                    AddNamespace(nested);
            }
        }

        return functions.ToImmutable();

        void AddAssociated(TypeSymbol type)
        {
            switch (type)
            {
                case PointerTypeSymbol pointer:
                    AddAssociated(pointer.PointeeType.Type);
                    break;

                case MemberPointerTypeSymbol member:
                    AddAssociated(member.ClassType);
                    AddAssociated(member.MemberType.Type);
                    break;

                case ArrayTypeSymbol array:
                    AddAssociated(array.ElementType.Type);
                    break;

                case FunctionTypeSymbol function:
                    AddAssociated(function.ReturnType.Type);
                    foreach (QualifiedType parameter in function.ParameterTypes)
                        AddAssociated(parameter.Type);
                    break;

                case ReferenceTypeSymbol reference:
                    AddAssociated(reference.ReferredType.Type);
                    break;

                case EnumSymbol enumeration:
                    AddNamespaceOf(enumeration);
                    break;

                case ClassSymbol @class when classes.Add(@class):
                    EnsureComplete(@class);
                    AddNamespaceOf(@class);
                    foreach (TemplateArgument argument in Flatten(@class.TemplateArguments))
                    {
                        if (argument.Kind == TemplateArgumentKind.Type)
                            AddAssociated(argument.Type.Type);
                    }

                    if (@class.ContainingClass is ClassSymbol outer && classes.Add(outer))
                        AddNamespaceOf(outer);
                    foreach (BaseClass @base in @class.Bases)
                        AddAssociated(@base.Type);
                    break;
            }
        }

        void AddNamespaceOf(TypeSymbol type)
        {
            Scope scope = type switch
            {
                ClassSymbol @class => @class.Scope,
                _ => ((EnumSymbol)type).Scope,
            };
            NamespaceSymbol @namespace = scope.Namespace;
            while (@namespace.IsInline && @namespace.ContainingSymbol is NamespaceSymbol parent)
                @namespace = parent;
            AddNamespace(@namespace);
        }

        void AddNamespace(NamespaceSymbol @namespace)
        {
            if (!namespaces.Contains(@namespace))
                namespaces.Add(@namespace);
        }
    }

    // Calls

    private BoundExpression BindGroupCall(SyntaxNode syntax, BoundOverloadGroup group, ImmutableArray<BoundExpression> arguments)
    {
        ImmutableArray<FunctionSymbol> functions = group.Functions;
        if (!group.IsQualified && !functions.Any(static function => function.IsMember))
            functions = [.. functions.Union(FindArgumentDependent(group.Name, arguments))];
        else if (functions.Length > 1)
            functions = [.. functions.Where(function => !functions.Any(other => Hides(other, function)))];

        return BindOverloadedCall(syntax, group.Name, functions, group.Receiver, arguments, group.IsQualified, group.NamingClass, group.TemplateArguments);

        // A using-declaration does not bring back what the class declares itself
        static bool Hides(FunctionSymbol other, FunctionSymbol function)
            => other.ContainingClass is ClassSymbol derived && function.ContainingClass is ClassSymbol @base && derived.IsDerivedFrom(@base) && IsSameFunction(other, function);
    }

    private BoundExpression BindOverloadedCall(
        SyntaxNode syntax,
        string name,
        ImmutableArray<FunctionSymbol> functions,
        BoundExpression? receiver,
        ImmutableArray<BoundExpression> arguments,
        bool isQualified = false,
        ClassSymbol? namingClass = null,
        ImmutableArray<TemplateArgument> given = default)
    {
        if (receiver?.HasErrors == true || arguments.Any(static argument => argument.HasErrors))
            return new BoundErrorExpression(syntax);
        if (functions.IsEmpty)
            return Error(syntax, $"'{name}' has not been declared.");

        OverloadResult result = ResolveOverload(functions, receiver, arguments, given);
        if (result.Best is not Candidate best)
            return ReportOverloads(syntax, name, functions, receiver, arguments, result);

        if (receiver is null && best.Function.HasThis)
            return Error(syntax, $"'{best.Function.ToDisplayString()}' needs an object to be called on.");

        return MakeCall(syntax, best.Function, receiver, arguments, [.. best.Conversions.Skip(receiver is null ? 0 : 1)!], isQualified, namingClass);
    }

    private BoundErrorExpression ReportOverloads(
        SyntaxNode? syntax,
        string name,
        ImmutableArray<FunctionSymbol> functions,
        BoundExpression? receiver,
        ImmutableArray<BoundExpression> arguments,
        OverloadResult result)
    {
        if (result.IsAmbiguous)
        {
            IEnumerable<string> names = result.Candidates.Take(3).Select(static candidate => $"'{candidate.Function.ToDisplayString()}'");
            return Error(syntax, $"The call of '{name}' is ambiguous between {string.Join(", ", names)}.");
        }

        return functions is [FunctionSymbol single]
            ? Error(syntax, DescribeMismatch(single, receiver, arguments))
            : Error(syntax, $"No overload of '{name}' takes ({string.Join(", ", arguments.Select(DescribeArgument))}).");
    }

    private static string DescribeArgument(BoundExpression argument) => argument switch
    {
        BoundList => "{...}",
        BoundOverloadGroup group => group.Name,
        _ => argument.Type.ToString(),
    };

    private string DescribeMismatch(FunctionSymbol function, BoundExpression? receiver, ImmutableArray<BoundExpression> arguments)
    {
        if (function.IsTemplate)
            return $"The template '{function.ToDisplayString()}' does not fit ({string.Join(", ", arguments.Select(DescribeArgument))}).";

        if (function.HasExplicitObject)
        {
            if (receiver is null)
                return $"'{function.ToDisplayString()}' needs an object to be called on.";
            if (!Classify(receiver, function.Parameters[0].Type).Exists)
                return $"'{function.ToDisplayString()}' cannot be called on an object of type '{receiver.Type}'.";
            arguments = [receiver, .. arguments];
        }

        int required = function.RequiredParameterCount;
        int count = function.Parameters.Length;
        if (arguments.Length < required || (arguments.Length > count && !function.FunctionType.IsVariadic))
        {
            string expected = arguments.Length < required ? $"{(required == count && !function.FunctionType.IsVariadic ? string.Empty : "at least ")}{required}" : $"{(required == count ? string.Empty : "at most ")}{count}";
            return $"'{function.ToDisplayString()}' takes {expected} argument{(expected == "1" ? string.Empty : "s")}, not {arguments.Length}.";
        }

        if (receiver is not null && function.HasThis && !function.IsConstructor && !ClassifyObject(receiver, function).Exists)
            return $"'{function.ToDisplayString()}' cannot be called on an object of type '{receiver.Type}'.";

        for (int i = 0; i < Math.Min(arguments.Length, count); i++)
        {
            if (!Classify(arguments[i], function.Parameters[i].Type).Exists)
                return $"Argument {i + 1} of '{function.ToDisplayString()}': {DescribeFailure(arguments[i], function.Parameters[i].Type)}";
        }

        return $"'{function.ToDisplayString()}' does not take these arguments.";
    }

    /// <summary>Gets the type and category of a call from a return type</summary>
    private static (QualifiedType Type, ValueCategory Category) GetResult(QualifiedType returnType) => returnType.Type switch
    {
        ReferenceTypeSymbol reference when reference.IsRValue && !reference.ReferredType.Type.IsFunction => (reference.ReferredType, ValueCategory.XValue),
        ReferenceTypeSymbol reference => (reference.ReferredType, ValueCategory.LValue),
        _ => (returnType, ValueCategory.PRValue),
    };

    private BoundExpression MakeCall(
        SyntaxNode? syntax,
        FunctionSymbol function,
        BoundExpression? receiver,
        ImmutableArray<BoundExpression> arguments,
        ImmutableArray<ImplicitConversion> conversions,
        bool isQualified,
        ClassSymbol? namingClass = null)
    {
        if (!UseFunction(syntax, function, namingClass, receiver?.Type.Type as ClassSymbol))
            return new BoundErrorExpression(syntax);

        ResolveReturnType(function);
        QualifiedType returnType = function.FunctionType.ReturnType;
        if (ContainsPlaceholder(returnType))
            return Error(syntax, $"The return type of '{function.Name}' is not known yet.");

        (QualifiedType type, ValueCategory category) = GetResult(returnType);
        if (category == ValueCategory.PRValue && type.Type is ClassSymbol && !RequireDefined(syntax, type))
            return new BoundErrorExpression(syntax);

        if (function.HasExplicitObject && receiver is not null)
        {
            conversions = [Classify(receiver, function.Parameters[0].Type), .. conversions];
            arguments = [receiver, .. arguments];
            receiver = null;
        }

        BoundExpression? target = null;
        bool isVirtual = false;
        if (function.HasThis && receiver is not null)
        {
            isVirtual = function.IsVirtual && !isQualified && !function.IsFinal && receiver.Type.Type is ClassSymbol @class && !@class.IsFinal;
            target = ConvertToBase(syntax, isQualified ? NarrowToNamed(syntax, receiver, namingClass) : receiver, function.ContainingClass!, isAccessChecked: false);
        }

        ImmutableArray<BoundExpression> converted = ConvertArguments(syntax, function, arguments, conversions);
        if (converted.Any(static argument => argument.HasErrors))
            return new BoundErrorExpression(syntax);

        BoundExpression call = new BoundCall(syntax, function, null, target, converted, isVirtual, type, category);
        if (function.IsConsteval)
            call = EvaluateImmediate(syntax, call);
        return receiver is null || target is not null ? call : MakeSequence(syntax, receiver, call);
    }

    /// <summary>Checks that a function can be used where its name is and asks for its definition if the binder has to write it</summary>
    private bool UseFunction(SyntaxNode? syntax, FunctionSymbol function, ClassSymbol? namingClass = null, ClassSymbol? objectClass = null)
    {
        // Only the body tells if a defaulted comparison is possible at all
        if (function.IsDefaulted && IsComparison(function.OperatorKind))
            DefinePending(function);
        if (function.IsDeleted)
        {
            Report(syntax, $"'{function.ToDisplayString()}' is deleted. {function.DeletionReason}".TrimEnd());
            return false;
        }

        CheckAccess(syntax, function, namingClass ?? objectClass, objectClass);
        MarkUsed(function);
        _canThrow |= !function.FunctionType.IsNoexcept;
        return true;
    }

    private ImmutableArray<BoundExpression> ConvertArguments(
        SyntaxNode? syntax,
        FunctionSymbol function,
        ImmutableArray<BoundExpression> arguments,
        ImmutableArray<ImplicitConversion> conversions,
        bool isBracedList = false)
    {
        ImmutableArray<ParameterSymbol> parameters = function.Parameters;
        var converted = ImmutableArray.CreateBuilder<BoundExpression>(Math.Max(arguments.Length, parameters.Length));
        for (int i = 0; i < arguments.Length; i++)
        {
            SyntaxNode? place = arguments[i].Syntax ?? syntax;
            if (i >= parameters.Length)
            {
                converted.Add(ConvertVariadicArgument(arguments[i], place));
                continue;
            }

            QualifiedType type = parameters[i].Type;
            if (conversions[i].IsAmbiguous)
            {
                converted.Add(Error(place, $"The conversion from '{arguments[i].Type}' to '{type}' is ambiguous."));
                continue;
            }

            if (isBracedList)
                CheckNarrowing(arguments[i], type, place);
            converted.Add(Apply(arguments[i], type, conversions[i], place));
            UseDestructor(place, type);
        }

        for (int i = arguments.Length; i < parameters.Length; i++)
        {
            DefineDefault(parameters[i]);
            (QualifiedType type, ValueCategory category) = GetResult(parameters[i].Type);
            converted.Add(new BoundDefaultArgument(syntax, parameters[i], type, category));
            UseDestructor(syntax, parameters[i].Type);
        }

        return converted.ToImmutable();
    }

    private BoundExpression ConvertVariadicArgument(BoundExpression argument, SyntaxNode? syntax)
    {
        argument = ToRValue(argument);
        if (argument.HasErrors)
            return argument;

        TypeSymbol type = argument.Type.Type;
        if (argument is BoundList || type.IsVoid)
            return Error(syntax, "This argument has no type that '...' can take.");
        if (type is ClassSymbol @class)
        {
            return @class.IsTriviallyCopyable
                ? ConvertImplicitly(argument, argument.Type.Unqualified, syntax)
                : Error(syntax, $"An object of type '{type}' cannot be passed to '...'.");
        }

        if (type.IsNullPointer)
            return ConvertScalar(argument, _types.PointerTo(TypeCatalog.Void), syntax);
        if (type.IsBuiltin(BuiltinTypeKind.Float))
            return ConvertScalar(argument, TypeCatalog.Builtin(BuiltinTypeKind.Double), syntax);
        return type.IsIntegerOrUnscopedEnum ? Promote(argument) : argument;
    }

    private BoundExpression MakeConstruction(
        SyntaxNode? syntax,
        QualifiedType type,
        FunctionSymbol constructor,
        ImmutableArray<BoundExpression> arguments,
        ImmutableArray<ImplicitConversion> conversions,
        bool isZeroedFirst = false,
        bool isBracedList = false)
    {
        if (!UseFunction(syntax, constructor))
            return new BoundErrorExpression(syntax);

        ImmutableArray<BoundExpression> converted = ConvertArguments(syntax, constructor, arguments, conversions, isBracedList);
        return converted.Any(static argument => argument.HasErrors)
            ? new BoundErrorExpression(syntax)
            : new BoundConstruction(syntax, type, constructor, converted, isZeroedFirst);
    }

    /// <summary>Calls through a pointer or reference to a function</summary>
    private BoundExpression BindPointerCall(SyntaxNode syntax, BoundExpression callee, ImmutableArray<BoundExpression> arguments)
    {
        if (callee is BoundMemberPointerAccess access && access.Type.Type.IsFunction)
            return BindMemberPointerCall(syntax, access, arguments);

        callee = ToRValue(callee);
        if (callee.HasErrors || arguments.Any(static argument => argument.HasErrors))
            return new BoundErrorExpression(syntax);
        if (callee.Type.Type is not PointerTypeSymbol pointer || pointer.PointeeType.Type is not FunctionTypeSymbol function)
            return Error(syntax, $"A value of type '{callee.Type}' cannot be called.");
        if (ConvertPointerArguments(syntax, function, arguments) is not ImmutableArray<BoundExpression> converted)
            return new BoundErrorExpression(syntax);

        (QualifiedType type, ValueCategory category) = GetResult(function.ReturnType);
        return new BoundCall(syntax, null, callee, null, converted, false, type, category);
    }

    /// <summary>Converts the arguments of a call of which only the type of the function is known, and gives null after an error</summary>
    private ImmutableArray<BoundExpression>? ConvertPointerArguments(SyntaxNode syntax, FunctionTypeSymbol function, ImmutableArray<BoundExpression> arguments)
    {
        _canThrow |= !function.IsNoexcept;
        int count = function.ParameterTypes.Length;
        if (arguments.Length < count || (arguments.Length > count && !function.IsVariadic))
        {
            Report(syntax, $"'{function}' takes {count} argument{(count == 1 ? string.Empty : "s")}, not {arguments.Length}.");
            return null;
        }

        var converted = ImmutableArray.CreateBuilder<BoundExpression>(arguments.Length);
        for (int i = 0; i < arguments.Length; i++)
        {
            SyntaxNode place = arguments[i].Syntax ?? syntax;
            converted.Add(i < count ? ConvertImplicitly(arguments[i], function.ParameterTypes[i], place) : ConvertVariadicArgument(arguments[i], place));
            if (i < count)
                UseDestructor(place, function.ParameterTypes[i]);
        }

        QualifiedType result = function.ReturnType;
        return converted.Any(static argument => argument.HasErrors) || (result.Type is ClassSymbol && !RequireDefined(syntax, result)) ? null : converted.MoveToImmutable();
    }

    // Overloaded operators

    /// <summary>Binds an operator to a function that overloads it, and gives null when the built-in one is meant</summary>
    private BoundExpression? BindOperatorCall(SyntaxNode syntax, SyntaxKind kind, params ImmutableArray<BoundExpression> operands)
    {
        if (!operands.Any(static operand => operand.Type.Type is ClassSymbol or EnumSymbol))
            return null;

        List<Candidate> candidates = FindOperators(kind, operands, isRewritten: false);
        SyntaxKind origin = kind switch
        {
            SyntaxKind.EqualsEqualsToken or SyntaxKind.BangEqualsToken => SyntaxKind.EqualsEqualsToken,
            SyntaxKind.LessThanToken or SyntaxKind.LessThanEqualsToken or SyntaxKind.GreaterThanToken or SyntaxKind.GreaterThanEqualsToken
                or SyntaxKind.LessThanEqualsGreaterThanToken => SyntaxKind.LessThanEqualsGreaterThanToken,
            _ => SyntaxKind.None,
        };
        if (origin != SyntaxKind.None && operands.Length == 2)
        {
            if (kind != origin)
                candidates.AddRange(FindOperators(origin, operands, isRewritten: true));
            candidates.AddRange(FindOperators(origin, [operands[1], operands[0]], isRewritten: true)
                .Select(static candidate => candidate with { Conversions = [candidate.Conversions[1], candidate.Conversions[0]], IsReversed = true }));
        }

        // Without a class among the operands, the built-in operator needs no conversion through one
        if (!operands.Any(static operand => operand.Type.Type is ClassSymbol))
            candidates.RemoveAll(static candidate => candidate.Conversions.Any(static conversion => conversion?.Rank == ConversionRank.User));
        if (candidates.Count == 0)
            return null;

        OverloadResult result = ChooseCandidate([.. candidates]);
        if (result.Best is not Candidate best)
            return ReportOverloads(syntax, GetOperatorName(kind), [], null, operands, result);

        ImmutableArray<ImplicitConversion?> conversions = best.Conversions;
        if (best.IsReversed)
        {
            operands = [operands[1], operands[0]];
            conversions = [conversions[1], conversions[0]];
        }

        BoundExpression call = best.Function.IsMember
            ? MakeCall(syntax, best.Function, operands[0], operands[1..], [.. conversions.Skip(1)!], isQualified: false)
            : MakeCall(syntax, best.Function, null, operands, [.. conversions!], isQualified: false);
        if (call.HasErrors || (best.Function.OperatorKind == kind && !(best.IsReversed && kind == SyntaxKind.LessThanEqualsGreaterThanToken)))
            return call;

        // The order of the operands shows in which side zero is on
        if (best.Function.OperatorKind == SyntaxKind.LessThanEqualsGreaterThanToken)
        {
            var zero = new BoundLiteral(syntax, TypeCatalog.Int, ConstantValue.FromInteger(0));
            return best.IsReversed ? BindBinary(syntax, kind, zero, call) : BindBinary(syntax, kind, call, zero);
        }

        if (kind != SyntaxKind.BangEqualsToken)
            return call;

        BoundExpression value = ConvertToBool(call, syntax);
        return value.HasErrors ? value : new BoundUnaryExpression(syntax, UnaryOperatorKind.Not, value, TypeCatalog.Bool);
    }

    private List<Candidate> FindOperators(SyntaxKind kind, ImmutableArray<BoundExpression> operands, bool isRewritten)
    {
        string name = GetOperatorName(kind);
        var candidates = new List<Candidate>();
        if (operands[0].Type.Type is ClassSymbol @class)
        {
            EnsureComplete(@class);
            foreach (FunctionSymbol function in NameLookup.LookupMember(@class, name).OfType<FunctionSymbol>())
                Add(function, Match(function, operands[0], operands[1..]));
        }

        IEnumerable<FunctionSymbol> functions = NameLookup.Lookup(_scope.Namespace.Scope, name).OfType<FunctionSymbol>()
            .Union(FindArgumentDependent(name, operands));
        foreach (FunctionSymbol function in functions)
            Add(function, Match(function, null, operands));
        return candidates;

        void Add(FunctionSymbol function, Candidate? candidate)
        {
            if (candidate is not null && !(isRewritten && HasOwnNotEqual(function)))
                candidates.Add(candidate with { IsRewritten = isRewritten });
        }

        // A class from before C++20 that declares both operators means each as written
        static bool HasOwnNotEqual(FunctionSymbol function)
        {
            Scope? scope = GetMemberScope(function.ContainingSymbol);
            return function.OperatorKind == SyntaxKind.EqualsEqualsToken && scope is not null && scope.LookupLocal("operator!=").Any(other => other is FunctionSymbol different && IsSameFunction(different, function));
        }
    }
}
