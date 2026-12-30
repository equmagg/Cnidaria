using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Cnidaria.Cs;

namespace Cnidaria.Java;

///<summary>Describes a lambda expression in the emitted module</summary>
///<param name="Method">Contains the body</param>
///<param name="Type">The class whose objects have the interface and call the method</param>
///<param name="Constructor">Takes the current instance, unless the method is static, and the values of the captures</param>
///<param name="Instance">Holds the only object when it has no values</param>
internal sealed record LambdaFunction(
    EmittedMethodSymbol Method, ImmutableArray<Symbol> Captures, EmittedTypeSymbol Type, EmittedMethodSymbol Constructor, EmittedFieldSymbol? Instance);

internal sealed partial class ModuleEmitter
{
    // Every constructor of a class contains the initializers of its fields
    private readonly Dictionary<BoundLambdaExpression, LambdaFunction> _functions = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<EmittedTypeSymbol, int> _functionCounts = new(ReferenceEqualityComparer.Instance);

    ///<param name="caller">The method around the lambda expression</param>
    public LambdaFunction GetFunction(BoundLambdaExpression lambda, SourceTypeSymbol type, EmittedMethodSymbol caller)
    {
        if (_functions.TryGetValue(lambda, out LambdaFunction? function))
            return function;

        EmittedTypeSymbol host = caller.DeclaringType;
        int number = _functionCounts[host] = _functionCounts.GetValueOrDefault(host) + 1;
        var method = new EmittedMethodSymbol($"lambda${number}", host, Accessibility.Internal);
        method.ShareTypeParameters(caller);
        _bodies.Add(MethodLowerer.LowerLambdaBody(this, type, lambda, method, out ImmutableArray<Symbol> captures));
        host.AddMember(method);

        function = CreateFunctionType(lambda, method, captures, $"$Lambda${number}");
        _functions.Add(lambda, function);
        return function;
    }

    ///<summary>Creates an object of a lambda expression, or returns the only one</summary>
    public Cs.BoundExpression CreateFunctionObject(LambdaFunction function, EmittedMethodSymbol caller, ImmutableArray<Cs.BoundExpression> values)
    {
        NamedTypeSymbol type = Instantiate(function.Type, [.. caller.DeclaringType.TypeParameters, .. caller.TypeParameters]);
        return function.Instance is not null
            ? _factory.Field(null, Erasure.FindMember<FieldSymbol>(type, function.Instance))
            : _factory.New(type, Erasure.FindMember<MethodSymbol>(type, function.Constructor), values);
    }

    private NamedTypeSymbol Instantiate(EmittedTypeSymbol type, ImmutableArray<TypeSymbol> arguments) => type.Arity == 0 ? type : KnownTypes.Relations.Construct(type, arguments);

    private LambdaFunction CreateFunctionType(BoundLambdaExpression lambda, EmittedMethodSymbol method, ImmutableArray<Symbol> captures, string name)
    {
        EmittedTypeSymbol host = method.DeclaringType;
        ImmutableArray<TypeParameterSymbol> typeParameters = [.. host.TypeParameters, .. method.TypeParameters];
        EmittedTypeSymbol type = _erasure.AddFunctionType(host, name, typeParameters);
        ImmutableDictionary<TypeParameterSymbol, TypeSymbol> map = TypeRelations.CreateMap(typeParameters, type.TypeParameters);
        NamedTypeSymbol functionBase = _factory.GetRuntimeType("Function");
        type.EmittedBaseType = functionBase;
        type.EmittedInterfaces = [.. (lambda.Type is IntersectionTypeSymbol intersection ? intersection.Types : [lambda.Type]).Select(t => Substitute(_erasure.GetType(t)))];

        NamedTypeSymbol hostType = Instantiate(host, type.TypeParameters.Take(host.Arity).ToImmutableArray<TypeSymbol>());
        List<(string Name, TypeSymbol Type)> values = [.. captures.Select((c, i) => ($"val${c.Name}", Substitute(method.Parameters[method.Parameters.Length - captures.Length + i].Type)))];
        if (!method.IsStatic)
            values.Insert(0, ("this$0", hostType));

        Cs.BoundExpression current = _factory.This((NamedTypeSymbol)KnownTypes.Relations.GetThisType(type));
        var constructor = new EmittedMethodSymbol(".ctor", type, Accessibility.Internal);
        constructor.SetSignature(KnownTypes.Void, values);
        type.AddMember(constructor);
        ImmutableArray<EmittedFieldSymbol> fields = [.. values.Select(v => new EmittedFieldSymbol(v.Name, type, v.Type, Accessibility.Private) { IsFinal = true })];
        foreach (EmittedFieldSymbol field in fields)
            type.AddMember(field);

        EmittedFieldSymbol? instance = null;
        if (fields.IsEmpty)
        {
            instance = new EmittedFieldSymbol("Instance", type, current.Type, Accessibility.Internal) { HasNoInstance = true, IsFinal = true };
            type.AddMember(instance);
        }

        _bodies.Add(_factory.MethodBody(constructor,
        [
            _factory.Evaluate(_factory.Call(_factory.Base((NamedTypeSymbol)current.Type, functionBase), functionBase.GetMembers().OfType<MethodSymbol>().First(static m => m.IsConstructor), [])),
            .. fields.Select((f, i) => _factory.Evaluate(_factory.Assign(ReadField(f), _factory.Parameter(constructor.Parameters[i])))),
            _factory.Return(null),
        ]));
        if (instance is not null)
        {
            _bodies.Add(_factory.MethodBody(AddMethod(type, ".cctor", MethodKinds.Static, Accessibility.Private, KnownTypes.Void, []),
            [
                _factory.Evaluate(_factory.Assign(
                    _factory.Field(null, Erasure.FindMember<FieldSymbol>((NamedTypeSymbol)current.Type, instance)),
                    _factory.New((NamedTypeSymbol)current.Type, Erasure.FindMember<MethodSymbol>((NamedTypeSymbol)current.Type, constructor), []))),
                _factory.Return(null),
            ]));
        }

        MethodSymbol target = Erasure.FindMember<MethodSymbol>(hostType, method);
        if (!method.TypeParameters.IsEmpty)
            target = new ConstructedMethodSymbol(target, [.. type.TypeParameters.Skip(host.Arity)], _compilation.TypeManager);

        foreach (MethodSymbol implemented in GetImplementedMethods(lambda.Type))
        {
            MethodSymbol erased = _erasure.GetMethod(implemented);
            var container = (NamedTypeSymbol)Substitute((TypeSymbol)erased.ContainingSymbol!);
            erased = Erasure.FindMember(container, erased.OriginalDefinition);
            EmittedMethodSymbol implementation = AddMethod(type, erased.Name, MethodKinds.Virtual | MethodKinds.Final, Accessibility.Private, erased.ReturnType, erased.Parameters);
            implementation.ImplementedMethod = erased;
            Cs.BoundExpression call = _factory.CallWithConversions(
                method.IsStatic ? null : ReadField(fields[0]), target, [.. implementation.Parameters.Select(_factory.Parameter), .. fields.Skip(method.IsStatic ? 0 : 1).Select(ReadField)]);
            _bodies.Add(_factory.MethodBody(implementation, TypeFacts.IsVoid(erased.ReturnType)
                ? [_factory.Evaluate(call), _factory.Return(null)]
                : [_factory.Return(_factory.Coerce(call, erased.ReturnType))]));
        }

        return new LambdaFunction(method, captures, type, constructor, instance);

        TypeSymbol Substitute(TypeSymbol original) => KnownTypes.Relations.Substitute(original, map);

        Cs.BoundExpression ReadField(EmittedFieldSymbol field) => _factory.Field(current, Erasure.FindMember<FieldSymbol>((NamedTypeSymbol)current.Type, field));
    }

    ///<summary>Returns the method of a functional interface and the ones that it overrides</summary>
    private IEnumerable<MethodSymbol> GetImplementedMethods(TypeSymbol type)
    {
        MemberLookup lookup = _compilation.MemberLookup;
        MethodSymbol function = lookup.FindFunctionalInterface(type)!.Method;
        return lookup.GetContainers(type)
            .Where(TypeFacts.IsInterface)
            .SelectMany(lookup.GetMethods)
            .Where(m => m.IsAbstract && !m.IsStatic && m.Name == function.Name && (m == function || lookup.IsSubsignature(function, m)));
    }
}
