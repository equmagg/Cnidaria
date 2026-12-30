using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Cnidaria.Cs;

namespace Cnidaria.Java;

///<summary>Finds the type arguments of a call from the types of its arguments and of its context, JLS 18</summary>
///<remarks>
///Every type parameter gets a variable, and each relation between types that mention variables is reduced to bounds of single variables.
///An argument of a primitive type stays a primitive lower bound, so it fits a type argument of its own kind as well as a wrapper
///</remarks>
internal sealed class TypeInference(KnownTypes types, TypeRelations relations)
{
    // Bounds of recursive types can imply new ones without an end
    private const int MaxBoundCount = 64;

    private sealed class Bounds
    {
        public List<TypeSymbol> Equal { get; init; } = [];
        public List<TypeSymbol> Lower { get; init; } = [];
        public List<TypeSymbol> Upper { get; init; } = [];
        public int Count => Equal.Count + Lower.Count + Upper.Count;
        public IEnumerable<TypeSymbol> All => Equal.Concat(Lower).Concat(Upper);
        public Bounds Clone() => new() { Equal = [.. Equal], Lower = [.. Lower], Upper = [.. Upper] };
    }

    private readonly Dictionary<TypeParameterSymbol, Bounds> _bounds = new(ReferenceEqualityComparer.Instance);
    // The lambda expressions and method references whose results are not related to the types of their parameters yet
    private readonly List<(BoundUnboundFunction Function, TypeSymbol Target)> _functions = [];
    private ImmutableDictionary<TypeParameterSymbol, TypeSymbol> _solution = ImmutableDictionary.Create<TypeParameterSymbol, TypeSymbol>(ReferenceEqualityComparer.Instance);

    ///<summary>A raw type was used for a parameterized one, which also erases the result of the call</summary>
    public bool IsUnchecked { get; private set; }

    ///<summary>Lets an array of primitive values set a type argument, for which Java has no meaning</summary>
    public bool InfersPrimitiveArrays { get; init; }

    public TypeInference Clone()
    {
        var clone = new TypeInference(types, relations) { IsUnchecked = IsUnchecked, InfersPrimitiveArrays = InfersPrimitiveArrays, _solution = _solution };
        clone._functions.AddRange(_functions);
        foreach ((TypeParameterSymbol variable, Bounds bounds) in _bounds)
            clone._bounds.Add(variable, bounds.Clone());

        return clone;
    }

    ///<summary>Takes over the variables of a call that is an argument of this one</summary>
    public void AddNested(TypeInference nested)
    {
        foreach ((TypeParameterSymbol variable, Bounds bounds) in nested._bounds)
            _bounds.TryAdd(variable, bounds.Clone());

        _functions.AddRange(nested._functions);
    }

    public void AddFunction(BoundUnboundFunction function, TypeSymbol target) => _functions.Add((function, target));

    ///<param name="containerMap">The type arguments of the type that declares the method</param>
    public ImmutableArray<TypeParameterSymbol> AddVariables(ImmutableArray<TypeParameterSymbol> parameters, ImmutableDictionary<TypeParameterSymbol, TypeSymbol>? containerMap = null)
    {
        ImmutableArray<TypeParameterSymbol> variables = [.. parameters.Select(static p => new TypeParameterSymbol(p.Name, containing: null, p.Ordinal, []))];
        ImmutableDictionary<TypeParameterSymbol, TypeSymbol> map = TypeRelations.CreateMap(parameters, variables);
        for (int i = 0; i < variables.Length; i++)
        {
            IEnumerable<TypeSymbol> upper = relations.GetUpperBounds(parameters[i]).Select(b => containerMap is null ? b : relations.Substitute(b, containerMap));
            _bounds.Add(variables[i], new Bounds { Upper = [.. upper.Select(b => relations.Substitute(b, map))] });
        }

        return variables;
    }

    public bool Mentions(TypeSymbol type) => type switch
    {
        TypeParameterSymbol parameter => _bounds.ContainsKey(parameter),
        ArrayTypeSymbol array => Mentions(array.ElementType),
        WildcardTypeSymbol wildcard => Mentions(wildcard.Bound),
        CapturedTypeSymbol captured => Mentions(captured.Wildcard.Bound),
        IntersectionTypeSymbol intersection => intersection.Types.Any(Mentions),
        NamedTypeSymbol named when TypeRelations.IsParameterized(named) => named.TypeArguments.Any(Mentions),
        _ => false,
    };

    // Reduction

    ///<summary>Requires that a value of the source type converts to the target type</summary>
    public bool ReduceConversion(TypeSymbol source, TypeSymbol target, bool allowBoxing)
    {
        if (TypeFacts.IsVoid(source) || TypeFacts.IsError(source))
            return false;

        bool isSourceVariable = source is TypeParameterSymbol sourceVariable && _bounds.ContainsKey(sourceVariable);
        if (!TypeFacts.IsReference(source))
        {
            if (!allowBoxing)
                return false;

            if (target is TypeParameterSymbol variable && _bounds.ContainsKey(variable))
                return AddLower(variable, source);

            return TypeFacts.IsReference(target) ? ReduceSubtype(types.ToReference(source), target) : types.Conversions.Classify(source, target, allowBoxing).Exists;
        }

        if (TypeFacts.IsReference(target))
            return ReduceSubtype(source, target);
        if (!allowBoxing || !isSourceVariable)
            return false;

        // A result without any other bound becomes the wrapper of what the context needs
        Bounds bounds = _bounds[(TypeParameterSymbol)source];
        List<TypeSymbol> known = [.. bounds.Equal.Concat(bounds.Lower).Where(b => !Mentions(b))];
        return known.Count == 0
            ? AddEqual((TypeParameterSymbol)source, types.ToReference(target))
            : known.TrueForAll(k => types.Conversions.Classify(k, target, allowBoxing: true).Exists);
    }

    public bool ReduceSubtype(TypeSymbol source, TypeSymbol target)
    {
        bool isSourceProper = !Mentions(source);
        bool isTargetProper = !Mentions(target);
        if (isSourceProper && isTargetProper)
        {
            if (relations.IsSubtype(source, target))
                return true;
            if (!relations.IsUncheckedSubtype(source, target))
                return false;

            IsUnchecked = true;
            return true;
        }

        if (TypeFacts.IsNull(source))
            return true;
        if (source is TypeParameterSymbol sourceVariable && !isSourceProper)
            return AddUpper(sourceVariable, target) && (target is not TypeParameterSymbol other || isTargetProper || AddLower(other, source));
        if (target is TypeParameterSymbol targetVariable)
            return AddLower(targetVariable, source);
        if (target is IntersectionTypeSymbol intersection)
            return intersection.Types.All(t => ReduceSubtype(source, t));
        if (target is ArrayTypeSymbol targetArray)
        {
            TypeSymbol? sourceArray = TypeRelations.HasUpperBounds(source) ? relations.GetUpperBounds(source).FirstOrDefault(static b => b is ArrayTypeSymbol) : source;
            if (sourceArray is not ArrayTypeSymbol array)
                return false;

            return TypeFacts.IsReference(array.ElementType) && TypeFacts.IsReference(targetArray.ElementType)
                ? ReduceSubtype(array.ElementType, targetArray.ElementType)
                : InfersPrimitiveArrays && ReduceEqual(array.ElementType, targetArray.ElementType);
        }

        if (target is not NamedTypeSymbol named || relations.AsSuper(relations.Capture(source), named.OriginalDefinition) is not NamedTypeSymbol supertype)
            return false;
        if (!TypeRelations.IsParameterized(target))
            return true;
        if (TypeRelations.IsRaw(supertype))
        {
            IsUnchecked = true;
            return !TypeRelations.HasPrimitiveArgument(target);
        }

        bool isComparable = named.OriginalDefinition == types.Comparable;
        return supertype.TypeArguments.Zip(named.TypeArguments, (s, t) => isComparable ? ReduceContained(types.ToReference(s), types.ToReference(t)) : ReduceContained(s, t)).All(static r => r);
    }

    private bool ReduceContained(TypeSymbol argument, TypeSymbol container)
    {
        if (container is not WildcardTypeSymbol wildcard)
            return ReduceEqual(argument, container);
        if (!TypeFacts.IsReference(argument))
            return false;

        return wildcard.WildcardKind switch
        {
            WildcardKind.Unbounded => true,
            WildcardKind.Extends => ReduceSubtype(argument, wildcard.Bound),
            _ => ReduceSubtype(wildcard.Bound, argument),
        };
    }

    public bool ReduceEqual(TypeSymbol first, TypeSymbol second)
    {
        bool isFirstProper = !Mentions(first);
        bool isSecondProper = !Mentions(second);
        if (first == second || isFirstProper && isSecondProper)
            return first == second;
        if (first is WildcardTypeSymbol firstWildcard && second is WildcardTypeSymbol secondWildcard)
            return firstWildcard.WildcardKind == secondWildcard.WildcardKind && ReduceEqual(firstWildcard.Bound, secondWildcard.Bound);
        if (first is WildcardTypeSymbol || second is WildcardTypeSymbol)
            return false;
        if (first is TypeParameterSymbol firstVariable && !isFirstProper)
            return AddEqual(firstVariable, second) && (second is not TypeParameterSymbol other || isSecondProper || AddEqual(other, first));
        if (second is TypeParameterSymbol secondVariable && !isSecondProper)
            return AddEqual(secondVariable, first);
        if (first is ArrayTypeSymbol firstArray && second is ArrayTypeSymbol secondArray)
            return ReduceEqual(firstArray.ElementType, secondArray.ElementType);

        return TypeRelations.IsParameterized(first) && TypeRelations.IsParameterized(second) && TypeRelations.GetDefinition(first) == TypeRelations.GetDefinition(second) &&
            ((NamedTypeSymbol)first).TypeArguments.Zip(((NamedTypeSymbol)second).TypeArguments, ReduceEqual).All(static r => r);
    }

    // Bounds, each new one is related to all the others of the same variable

    private bool AddEqual(TypeParameterSymbol variable, TypeSymbol type)
    {
        Bounds bounds = _bounds[variable];
        if (type == variable || bounds.Equal.Contains(type) || bounds.Count > MaxBoundCount)
            return true;

        TypeSymbol[] equal = [.. bounds.Equal];
        TypeSymbol[] lower = [.. bounds.Lower];
        TypeSymbol[] upper = [.. bounds.Upper];
        bounds.Equal.Add(type);
        return equal.All(e => ReduceEqual(e, type)) && lower.All(l => ReduceLower(l, type)) && upper.All(u => ReduceEqualToUpper(variable, type, u));
    }

    private bool AddLower(TypeParameterSymbol variable, TypeSymbol type)
    {
        Bounds bounds = _bounds[variable];
        if (type == variable || TypeFacts.IsNull(type) || bounds.Lower.Contains(type) || bounds.Count > MaxBoundCount)
            return true;

        TypeSymbol[] equal = [.. bounds.Equal];
        TypeSymbol[] upper = [.. bounds.Upper];
        bounds.Lower.Add(type);
        return equal.All(e => ReduceLower(type, e)) && upper.All(u => ReduceLower(type, u));
    }

    private bool AddUpper(TypeParameterSymbol variable, TypeSymbol type)
    {
        Bounds bounds = _bounds[variable];
        if (type == variable || bounds.Upper.Contains(type) || bounds.Count > MaxBoundCount)
            return true;

        TypeSymbol[] equal = [.. bounds.Equal];
        TypeSymbol[] lower = [.. bounds.Lower];
        bounds.Upper.Add(type);
        return equal.All(e => ReduceEqualToUpper(variable, e, type)) && lower.All(l => ReduceLower(l, type));
    }

    private bool ReduceLower(TypeSymbol lower, TypeSymbol type)
    {
        if (type is TypeParameterSymbol variable && _bounds.ContainsKey(variable))
            return AddLower(variable, lower);
        // The conversion of the argument itself is checked once the types are known
        if (!TypeFacts.IsReference(type))
            return KnownTypes.Unbox(lower) is not null || lower == type || Mentions(lower);

        return ReduceSubtype(types.ToReference(lower), type);
    }

    private bool ReduceEqualToUpper(TypeParameterSymbol variable, TypeSymbol type, TypeSymbol upper)
    {
        if (Mentions(type))
            return ReduceSubtype(type, upper);

        // A primitive type satisfies the bounds of its wrapper
        ImmutableDictionary<TypeParameterSymbol, TypeSymbol> map = TypeRelations.CreateMap([variable], [type]);
        return ReduceSubtype(types.ToReference(type), relations.Substitute(upper, map));
    }

    // Resolution

    ///<summary>Chooses a type for every variable</summary>
    ///<returns>Null when the bounds contradict each other</returns>
    public ImmutableDictionary<TypeParameterSymbol, TypeSymbol>? Resolve()
    {
        TypeInference clone = Clone();
        return clone.ResolveAll([.. _bounds.Keys]) ? clone._solution : null;
    }

    ///<summary>Chooses a type for every variable, after the results of the lambda expressions were taken into account</summary>
    public ImmutableDictionary<TypeParameterSymbol, TypeSymbol>? ResolveWithFunctions()
    {
        TypeInference clone = Clone();
        return clone.ReduceFunctions() && clone.ResolveAll([.. clone._bounds.Keys]) ? clone._solution : null;
    }

    // Together with the given variables all the ones that they depend on get a type
    private bool ResolveAll(HashSet<TypeParameterSymbol> variables)
    {
        while (AddDependencies(variables))
        {
            // The variables that others depend on come first, those with a known type before the ones that only have limits
            TypeParameterSymbol variable = _bounds.Where(b => variables.Contains(b.Key)).OrderBy(b => b.Value.Equal.Exists(e => !Mentions(e)) ? -1 : b.Value.All.Count(t => t != b.Key && MentionsOther(t, b.Key)))
                .ThenBy(static b => b.Value.Lower.Count == 0).First().Key;
            TypeSymbol type = Choose(_bounds[variable]);
            if (!AddEqual(variable, type))
                return false;

            _bounds.Remove(variable);
            variables.Remove(variable);
            ImmutableDictionary<TypeParameterSymbol, TypeSymbol> map = TypeRelations.CreateMap([variable], [type]);
            foreach (Bounds bounds in _bounds.Values)
            {
                Substitute(bounds.Equal);
                Substitute(bounds.Lower);
                Substitute(bounds.Upper);
            }

            _solution = _solution.Add(variable, type);

            void Substitute(List<TypeSymbol> list)
            {
                for (int i = 0; i < list.Count; i++)
                    list[i] = relations.Substitute(list[i], map);
            }
        }

        return true;
    }

    ///<returns>Whether any variable is left</returns>
    private bool AddDependencies(HashSet<TypeParameterSymbol> variables)
    {
        variables.RemoveWhere(v => !_bounds.ContainsKey(v));
        int count;
        do
        {
            count = variables.Count;
            variables.UnionWith(_bounds.Keys.Where(k => !variables.Contains(k) && variables.Any(v => _bounds[v].All.Any(t => Mentions(t, k)))).ToArray());
        }
        while (variables.Count != count);

        return count != 0;
    }

    private bool Mentions(TypeSymbol type, TypeParameterSymbol variable) => relations.Substitute(type, TypeRelations.CreateMap([variable], [types.Object])) != type;

    // Lambda expressions and method references, JLS 18.5.2.2

    private bool ReduceFunctions()
    {
        while (_functions.Count != 0)
        {
            for (int i = 0; i < _functions.Count; i++)
                _functions[i] = (_functions[i].Function, relations.Substitute(_functions[i].Target, _solution));

            // One that does not need the results of another one comes first
            HashSet<TypeParameterSymbol>[] inputs = [.. _functions.Select(f => GetInputs(f.Function, f.Target))];
            int index = Math.Max(Array.FindIndex(inputs, set => !_functions.Where((_, i) => inputs[i] != set).Any(f => FindInterface(f.Target) is FunctionalInterface signature && set.Any(v => Mentions(signature.Method.ReturnType, v)))), 0);
            (BoundUnboundFunction function, TypeSymbol target) = _functions[index];
            _functions.RemoveAt(index);
            if (!ResolveAll(inputs[index]) || !ReduceFunction(function, relations.Substitute(target, _solution)))
                return false;
        }

        return true;
    }

    private FunctionalInterface? FindInterface(TypeSymbol target) => types.Conversions.FindFunctionalInterface(target);

    // The variables whose types the body needs
    private HashSet<TypeParameterSymbol> GetInputs(BoundUnboundFunction function, TypeSymbol target)
    {
        HashSet<TypeParameterSymbol> variables = new(ReferenceEqualityComparer.Instance);
        if (function is BoundUnboundLambda lambda && lambda.HasParameterTypes || FindExactMethod(function) is not null || FindInterface(target) is not FunctionalInterface signature)
            return variables;

        variables.UnionWith(_bounds.Keys.Where(v => types.GetParameters(signature.Method).Any(p => Mentions(p.Type, v))));
        AddDependencies(variables);
        return variables;
    }

    private bool ReduceFunction(BoundUnboundFunction function, TypeSymbol target)
    {
        if (FindInterface(target) is not FunctionalInterface signature)
            return false;

        TypeSymbol result = signature.Method.ReturnType;
        ImmutableArray<TypeSymbol> parameterTypes = [.. types.GetParameters(signature.Method).Select(static p => p.Type)];
        if (FindExactMethod(function) is MethodSymbol method)
            return ReduceExactReference((BoundUnboundMethodReference)function, method, parameterTypes, result);

        if (function is BoundUnboundLambda lambda)
        {
            if (lambda.Parameters.Length != parameterTypes.Length || lambda.HasParameterTypes && !lambda.ParameterTypes.Zip(parameterTypes, ReduceEqual).All(static r => r))
                return false;
            if (lambda.HasParameterTypes)
                parameterTypes = lambda.ParameterTypes;
        }

        return !Mentions(result) || function.Binder.GetResults(function, parameterTypes).All(r => ReduceResult(r, result));
    }

    private bool ReduceResult(BoundExpression result, TypeSymbol target)
    {
        // The body reports its own errors
        if (result.HasErrors)
            return true;
        if (result is BoundUnboundFunction function)
        {
            AddFunction(function, target);
            return true;
        }

        if (result is BoundPendingCall pending)
            AddNested(pending.Inference);

        return ReduceConversion(result.Type, target, allowBoxing: true);
    }

    ///<summary>Finds the only method that a reference can mean, JLS 15.13.1</summary>
    private MethodSymbol? FindExactMethod(BoundUnboundFunction function)
        => function is BoundUnboundMethodReference reference && !TypeRelations.IsRaw(reference.Qualifier.Type) &&
            reference.Binder.FindReferencedMethods(reference) is [MethodSymbol method] && method.TypeParameters.IsEmpty && !OverloadResolution.IsVarargs(types.GetParameters(method)) ? method : null;

    private bool ReduceExactReference(BoundUnboundMethodReference reference, MethodSymbol method, ImmutableArray<TypeSymbol> parameterTypes, TypeSymbol result)
    {
        ImmutableArray<ParameterSymbol> parameters = types.GetParameters(method);
        if (parameterTypes.Length == parameters.Length + 1 && reference.Qualifier is BoundTypeExpression)
        {
            if (!ReduceConversion(parameterTypes[0], reference.Qualifier.Type, allowBoxing: true))
                return false;

            parameterTypes = parameterTypes.RemoveAt(0);
        }

        if (parameterTypes.Length != parameters.Length || !parameterTypes.Zip(parameters, (t, p) => ReduceConversion(t, p.Type, allowBoxing: true)).All(static r => r))
            return false;
        if (TypeFacts.IsVoid(result))
            return true;

        return ReduceConversion(method.IsConstructor ? reference.Qualifier.Type : relations.Capture(method.ReturnType), result, allowBoxing: true);
    }

    private bool MentionsOther(TypeSymbol type, TypeParameterSymbol variable)
        => Mentions(relations.Substitute(type, TypeRelations.CreateMap([variable], [types.Object])));

    private TypeSymbol Choose(Bounds bounds)
    {
        if (bounds.Equal.Find(e => !Mentions(e)) is TypeSymbol equal)
            return equal;

        TypeSymbol[] lower = [.. bounds.Lower.Where(l => !Mentions(l)).Select(types.ToReference)];
        if (lower.Length != 0)
            return relations.GetLeastUpperBound(lower);

        ImmutableArray<TypeSymbol> upper = [.. bounds.Upper.Where(u => !Mentions(u))];
        if (upper.Any(u => u != types.Object) || bounds.Upper.Count == upper.Length)
            return relations.CreateIntersection(upper);

        // Only a bound that refers to the variable is left
        return relations.Erase(bounds.Upper.Find(u => u is not TypeParameterSymbol && Mentions(u)) ?? types.Object);
    }

    ///<summary>Finds the type arguments with which a declared type becomes another one</summary>
    ///<returns>An unbounded wildcard for each parameter that stays open, or null when the types cannot be equal</returns>
    public ImmutableArray<TypeSymbol>? InferEqual(ImmutableArray<TypeParameterSymbol> parameters, NamedTypeSymbol declared, NamedTypeSymbol target)
    {
        ImmutableArray<TypeParameterSymbol> variables = AddVariables(parameters);
        var mapped = (NamedTypeSymbol)relations.Substitute(declared, parameters, variables);
        for (int i = 0; i < mapped.TypeArguments.Length; i++)
        {
            // An unknown type can still turn out to be the declared one
            if (!ReduceEqual(mapped.TypeArguments[i], target.TypeArguments[i]) && !TypeRelations.HasUpperBounds(target.TypeArguments[i]))
                return null;
        }

        return [.. variables.Select(v => _bounds[v].Equal.Find(e => !Mentions(e)) ?? relations.UnboundedWildcard)];
    }
}
