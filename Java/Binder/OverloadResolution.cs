using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Cnidaria.Cs;

namespace Cnidaria.Java;

///<summary>Holds the outcome of an overload resolution</summary>
///<param name="Method">Absent when no method or no single method is the best one</param>
///<param name="IsExpanded">The trailing arguments become the elements of the last parameter</param>
///<param name="Ambiguous">The methods that match equally well, empty unless the call is ambiguous</param>
///<param name="Inference">What the arguments tell about the type arguments of a generic method, absent for any other one</param>
///<param name="Variables">Stand for the type parameters in the inference</param>
internal readonly record struct OverloadResult(
    MethodSymbol? Method, bool IsExpanded, ImmutableArray<MethodSymbol> Ambiguous, TypeInference? Inference = null, ImmutableArray<TypeParameterSymbol> Variables = default);

///<summary>Selects the method that a call refers to, as in JLS 15.12.2</summary>
internal sealed class OverloadResolution(KnownTypes types, Conversions conversions)
{
    private readonly record struct Candidate(MethodSymbol Method, TypeInference? Inference, ImmutableArray<TypeParameterSymbol> Variables);

    // Java never passes an array of primitive values to a parameter of type T[], so that only counts when nothing else fits
    private bool _infersPrimitiveArrays;

    public OverloadResult Resolve(IReadOnlyList<MethodSymbol> candidates, ImmutableArray<BoundExpression> arguments)
    {
        _infersPrimitiveArrays = false;
        OverloadResult result = Resolve(candidates, arguments, ConversionContext.StrictInvocation, isExpanded: false);
        if (result.Method is null && result.Ambiguous.IsEmpty)
            result = Resolve(candidates, arguments, ConversionContext.LooseInvocation, isExpanded: false);
        if (result.Method is null && result.Ambiguous.IsEmpty)
            result = Resolve(candidates, arguments, ConversionContext.LooseInvocation, isExpanded: true);
        if (result.Method is null && result.Ambiguous.IsEmpty)
        {
            _infersPrimitiveArrays = true;
            result = Resolve(candidates, arguments, ConversionContext.LooseInvocation, isExpanded: false);
        }

        return result;
    }

    private OverloadResult Resolve(IReadOnlyList<MethodSymbol> candidates, ImmutableArray<BoundExpression> arguments, ConversionContext context, bool isExpanded)
    {
        List<Candidate> applicable = [];
        foreach (MethodSymbol method in candidates)
        {
            if (Apply(method, arguments, context, isExpanded) is Candidate candidate)
                applicable.Add(candidate);
        }

        if (applicable.Count > 1 && arguments.Any(static a => a is BoundUnboundFunction))
        {
            // The errors of a lambda expression are better than none of the methods
            List<Candidate> fitting = applicable.FindAll(c => arguments.Where((a, i) => a is BoundUnboundLambda lambda && !HasFittingResults(lambda, GetParameterType(types.GetParameters(c.Method), i, isExpanded))).FirstOrDefault() is null);
            if (fitting.Count != 0)
                applicable = fitting;
        }

        if (applicable.Count == 0)
            return new OverloadResult(null, isExpanded, []);

        List<Candidate> best = applicable.Count == 1
            ? applicable
            : applicable.FindAll(m => applicable.TrueForAll(other => m.Method == other.Method || IsMoreSpecific(m.Method, other.Method, arguments, isExpanded)));
        return best.Count == 1
            ? new OverloadResult(best[0].Method, isExpanded, [], best[0].Inference, best[0].Variables)
            : new OverloadResult(null, isExpanded, [.. applicable.Select(static c => c.Method)]);
    }

    public static bool IsGeneric(MethodSymbol method) => !method.TypeParameters.IsEmpty && method is not ConstructedMethodSymbol;

    private TypeInference CreateInference(MethodSymbol method, out ImmutableArray<TypeParameterSymbol> variables)
    {
        var inference = new TypeInference(types, types.Relations) { InfersPrimitiveArrays = _infersPrimitiveArrays };
        variables = inference.AddVariables(method.TypeParameters, (method.ContainingSymbol as SubstitutedNamedTypeSymbol)?.SubstitutionMap);
        return inference;
    }

    ///<returns>Null when the method cannot take the arguments</returns>
    private Candidate? Apply(MethodSymbol method, ImmutableArray<BoundExpression> arguments, ConversionContext context, bool isExpanded)
    {
        ImmutableArray<ParameterSymbol> parameters = types.GetParameters(method);
        if (isExpanded ? !IsVarargs(parameters) || arguments.Length < parameters.Length - 1 : arguments.Length != parameters.Length)
            return null;

        bool allowBoxing = context != ConversionContext.StrictInvocation;
        TypeInference? inference = null;
        ImmutableArray<TypeParameterSymbol> variables = [];
        if (IsGeneric(method))
            inference = CreateInference(method, out variables);

        for (int i = 0; i < arguments.Length; i++)
        {
            // A parameter that failed to bind has already been reported, so it accepts everything
            TypeSymbol type = GetParameterType(parameters, i, isExpanded);
            if (TypeFacts.IsError(type))
                continue;

            if (arguments[i] is BoundUnboundFunction function)
            {
                if (inference is not null)
                {
                    type = types.Relations.Substitute(type, method.TypeParameters, variables);
                    inference.AddFunction(function, type);
                }

                if (!(inference is not null && type is TypeParameterSymbol && inference.Mentions(type)) && !HasShape(function, type))
                    return null;

                continue;
            }

            if (inference is not null)
            {
                type = types.Relations.Substitute(type, method.TypeParameters, variables);
                if (arguments[i] is BoundPendingCall nested)
                    inference.AddNested(nested.Inference);
                if ((arguments[i] is BoundPendingCall || inference.Mentions(type)) && !inference.ReduceConversion(arguments[i].Type, type, allowBoxing))
                    return null;
            }

            if (!(arguments[i] is BoundPendingCall pending ? inference is not null || IsApplicable(pending, type, allowBoxing) : inference is not null && inference.Mentions(type) || conversions.Classify(arguments[i], type, context).Exists))
                return null;
        }

        if (inference is null)
            return new Candidate(method, null, []);

        if (inference.Resolve() is not ImmutableDictionary<TypeParameterSymbol, TypeSymbol> solution)
            return null;

        // The bounds do not know whether a primitive type argument can hold a value
        TypeSymbol[] typeArguments = [.. variables.Select(v => solution[v])];
        for (int i = 0; i < arguments.Length; i++)
        {
            TypeSymbol type = types.Relations.Substitute(GetParameterType(parameters, i, isExpanded), method.TypeParameters, typeArguments);
            if (TypeFacts.IsPrimitive(type) && arguments[i] is not (BoundPendingCall or BoundUnboundFunction) && !conversions.Classify(arguments[i], type, context).Exists)
                return null;
        }

        return new Candidate(method, inference, variables);
    }

    private static bool IsApplicable(BoundPendingCall argument, TypeSymbol type, bool allowBoxing)
    {
        TypeInference inference = argument.Inference.Clone();
        return inference.ReduceConversion(argument.Type, type, allowBoxing) && inference.Resolve() is not null;
    }

    ///<summary>Whether the number of parameters and the presence of a result fit an interface, JLS 15.12.2.1</summary>
    private bool HasShape(BoundUnboundFunction function, TypeSymbol type)
    {
        if (conversions.FindFunctionalInterface(type) is not FunctionalInterface signature)
            return false;

        int count = types.GetParameters(signature.Method).Length;
        if (function is BoundUnboundLambda lambda)
            return lambda.Parameters.Length == count && LambdaShape.Fits(lambda.Lambda, TypeFacts.IsVoid(signature.Method.ReturnType));

        var reference = (BoundUnboundMethodReference)function;
        bool isType = reference.Qualifier is BoundTypeExpression;
        return reference.IsCreation && reference.Qualifier.Type is ArrayTypeSymbol ? count == 1 : reference.Binder.FindReferencedMethods(reference).Any(m => HasCount(m, count) || isType && HasCount(m, count - 1));

        bool HasCount(MethodSymbol method, int count)
        {
            ImmutableArray<ParameterSymbol> parameters = types.GetParameters(method);
            return parameters.Length == count || IsVarargs(parameters) && count >= parameters.Length - 1;
        }
    }

    // Only the results of a lambda expression with known parameter types select the method
    private bool HasFittingResults(BoundUnboundLambda lambda, TypeSymbol type)
    {
        if (!lambda.HasParameterTypes || conversions.FindFunctionalInterface(type) is not FunctionalInterface signature)
            return true;

        TypeSymbol result = signature.Method.ReturnType;
        return TypeFacts.IsVoid(result) || result is TypeParameterSymbol || TypeRelations.IsParameterized(result) ||
            lambda.Binder.GetResults(lambda, lambda.ParameterTypes).All(r => r is BoundPendingCall or BoundUnboundFunction || conversions.Classify(r, result, ConversionContext.Assignment).Exists);
    }

    public static bool IsVarargs(ImmutableArray<ParameterSymbol> parameters)
        => !parameters.IsEmpty && parameters[^1].IsParams && parameters[^1].Type is ArrayTypeSymbol array && array.IsSZArray;

    public static TypeSymbol GetParameterType(ImmutableArray<ParameterSymbol> parameters, int index, bool isExpanded)
        => isExpanded && index >= parameters.Length - 1 ? ((ArrayTypeSymbol)parameters[^1].Type).ElementType : parameters[index].Type;

    private bool IsMoreSpecific(MethodSymbol method, MethodSymbol other, ImmutableArray<BoundExpression> arguments, bool isExpanded)
    {
        ImmutableArray<ParameterSymbol> parameters = types.GetParameters(method);
        ImmutableArray<ParameterSymbol> otherParameters = types.GetParameters(other);
        // The variable part counts even when no argument belongs to it
        int count = isExpanded ? System.Math.Max(arguments.Length, System.Math.Max(parameters.Length, otherParameters.Length)) : arguments.Length;
        ImmutableArray<TypeParameterSymbol> variables = [];
        TypeInference? inference = IsGeneric(other) ? CreateInference(other, out variables) : null;
        for (int i = 0; i < count; i++)
        {
            TypeSymbol type = GetParameterType(parameters, i, isExpanded);
            TypeSymbol otherType = GetParameterType(otherParameters, i, isExpanded);
            if (i < arguments.Length && arguments[i] is BoundUnboundFunction function && IsMoreSpecific(function, type, otherType) is bool isMoreSpecific)
            {
                if (isMoreSpecific)
                    continue;

                return false;
            }

            if (inference is not null)
                otherType = types.Relations.Substitute(otherType, other.TypeParameters, variables);
            if (inference is not null && inference.Mentions(otherType) ? !inference.ReduceConversion(type, otherType, allowBoxing: true) : !IsMoreSpecific(type, otherType))
                return false;
        }

        return inference is null || inference.Resolve() is not null;
    }

    ///<returns>Null when the types themselves decide, JLS 15.12.2.5</returns>
    private bool? IsMoreSpecific(BoundUnboundFunction function, TypeSymbol type, TypeSymbol other)
    {
        if (conversions.FindFunctionalInterface(type) is not FunctionalInterface signature || conversions.FindFunctionalInterface(other) is not FunctionalInterface otherSignature ||
            types.Relations.AsSuper(type, TypeRelations.GetDefinition(otherSignature.Type)!) is not null || types.Relations.AsSuper(other, TypeRelations.GetDefinition(signature.Type)!) is not null)
        {
            return null;
        }

        TypeSymbol result = signature.Method.ReturnType;
        TypeSymbol otherResult = otherSignature.Method.ReturnType;
        ImmutableArray<TypeSymbol> parameterTypes = [.. types.GetParameters(signature.Method).Select(static p => p.Type)];
        if (function is BoundUnboundLambda lambda && !lambda.HasParameterTypes)
            return false;
        if (TypeFacts.IsVoid(otherResult) || TypeFacts.IsVoid(result))
            return TypeFacts.IsVoid(otherResult);
        if (TypeFacts.IsReference(result) == TypeFacts.IsReference(otherResult))
            return IsMoreSpecific(result, otherResult);

        return function.Binder.GetResults(function, parameterTypes).All(r => r is not BoundPendingCall && !TypeFacts.IsReference(r.Type)) == !TypeFacts.IsReference(result);
    }

    // Neither of int and unsigned int widens to the other one, so the signed type wins
    private bool IsMoreSpecific(TypeSymbol type, TypeSymbol other)
        => conversions.IsSubtype(type, other) || type == other || Conversions.IsWideningPrimitive(type, other) ||
            TypeFacts.IsIntegral(type) && TypeFacts.IsIntegral(other) && !TypeFacts.IsUnsigned(type) && TypeFacts.IsUnsigned(other) && !Conversions.IsWideningPrimitive(other, type);

    ///<summary>Writes a method with its parameter types as Java sees it</summary>
    public static string Describe(MethodSymbol method, KnownTypes types)
    {
        string name = method.IsConstructor ? TypeFacts.Display(types.GetDeclaringType(method)) : method.Name;
        return $"{name}({TypeFacts.Display(types.GetParameters(method).Select(static p => p.Type))})";
    }
}
