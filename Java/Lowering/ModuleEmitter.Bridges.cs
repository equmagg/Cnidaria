using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Cnidaria.Cs;

namespace Cnidaria.Java;

internal sealed partial class ModuleEmitter
{
    // Overridden methods

    ///<summary>Connects the methods of a class with the ones they override, whose erased signatures can be different ones</summary>
    private void ConnectOverrides(SourceTypeSymbol type)
    {
        foreach (SourceMethodSymbol method in type.GetMembers().OfType<SourceMethodSymbol>().ToArray())
        {
            EmittedMethodSymbol emitted = _erasure.GetEmittedMethod(method);
            for (int i = 0; i < method.OverriddenMethods.Length; i++)
            {
                MethodSymbol overridden = method.OverriddenMethods[i];
                if (method.OverriddenMethods.Take(i).Any(nearer => Overrides(nearer, overridden)))
                    continue;

                MethodSymbol erased = _erasure.GetMethod(overridden);
                if (!TryOverride(emitted, erased))
                    AddBridge(type, erased, _erasure.GetMethod(method), isExplicit: false);
            }
        }
    }

    private static bool Overrides(MethodSymbol method, MethodSymbol overridden)
        => method.OriginalDefinition is SourceMethodSymbol source
            ? source.OverriddenMethods.Any(o => o.OriginalDefinition == overridden.OriginalDefinition)
            : method.IsOverride;

    private bool TryOverride(EmittedMethodSymbol method, MethodSymbol overridden)
    {
        if (method.Overridden is not null || method.TypeParameters.Length != overridden.TypeParameters.Length)
            return false;

        MethodSymbol adapted = Instantiate(overridden, method.TypeParameters);
        if (!HasSameParameters(method, adapted))
            return false;

        // The runtime replaces a method by one with a more specific return type, but not in an instantiation
        bool isCovariant = overridden.ContainingSymbol is not SubstitutedNamedTypeSymbol && _erasure.IsSubtype(method.ReturnType, adapted.ReturnType);
        if (method.ReturnType != adapted.ReturnType && !isCovariant)
            return false;

        method.Overridden = method.ReturnType == adapted.ReturnType ? adapted : overridden;
        return true;
    }

    private static bool HasSameParameters(MethodSymbol first, MethodSymbol second)
        => first.Parameters.Select(static p => p.Type).SequenceEqual(second.Parameters.Select(static p => p.Type));

    // The bound of a type parameter can be erased in one of two methods only
    private MethodSymbol Instantiate(MethodSymbol method, ImmutableArray<TypeParameterSymbol> typeParameters)
    {
        if (method.TypeParameters.IsEmpty)
            return method;

        IEnumerable<TypeSymbol> arguments = method.TypeParameters.Length == typeParameters.Length ? typeParameters : method.TypeParameters.Select(_ => KnownTypes.Object);
        return new ConstructedMethodSymbol(method, [.. arguments], _compilation.TypeManager);
    }

    ///<summary>Adds a method that takes the place of a method of a supertype and calls its implementation</summary>
    private void AddBridge(SourceTypeSymbol type, MethodSymbol method, MethodSymbol implementation, bool isExplicit)
    {
        EmittedTypeSymbol emitted = _erasure.Declare(type);
        var bridge = new EmittedMethodSymbol(method.Name, emitted, method.DeclaredAccessibility) { MethodKinds = MethodKinds.Virtual };
        bridge.SetTypeParameters(method.TypeParameters.Select(static p => p.Name));
        MethodSymbol adapted = Instantiate(method, bridge.TypeParameters);
        bridge.SetSignature(adapted.ReturnType, adapted.Parameters.Select(static p => (p.Name, p.Type)));
        if (isExplicit)
            bridge.ImplementedMethod = method;
        else
            bridge.Overridden = adapted;

        emitted.AddMember(bridge);
        Cs.BoundExpression call = _factory.CallWithConversions(
            _factory.This(GetThisType(type)), Instantiate(implementation, bridge.TypeParameters), [.. bridge.Parameters.Select(_factory.Parameter)]);
        _bodies.Add(_factory.MethodBody(bridge, TypeFacts.IsVoid(adapted.ReturnType)
            ? [_factory.Evaluate(call), _factory.Return(null)]
            : [_factory.Return(_factory.Coerce(call, adapted.ReturnType))]));
    }

    // Interfaces

    ///<summary>Connects the methods of superinterfaces with implementations that the runtime does not find by name and signature</summary>
    private void AddInterfaceBridges(SourceTypeSymbol type)
    {
        bool isInterface = TypeFacts.IsInterface(type);
        EmittedTypeSymbol emitted = _erasure.Declare(type);
        foreach (NamedTypeSymbol container in _compilation.MemberLookup.GetContainers(KnownTypes.Relations.GetThisType(type)))
        {
            if (container.OriginalDefinition == type || !TypeFacts.IsInterface(container))
                continue;

            foreach (MethodSymbol method in _compilation.MemberLookup.GetMethods(container).ToArray())
            {
                if (method.IsStatic || !method.IsVirtual && !method.IsAbstract || method.ExplicitInterfaceImplementation is not null ||
                    method.OriginalDefinition is SourceMethodSymbol source && source.RepeatedObjectMethod is not null)
                {
                    continue;
                }

                MethodSymbol? implementation = isInterface ? FindDeclaredMethod(type, method) : FindClassMethod(type, method);
                if (implementation is null)
                    continue;

                TypeSymbol erasedContainer = _erasure.GetType(container);
                MethodSymbol erasedMethod = _erasure.GetMethod(method);
                MethodSymbol erasedImplementation = _erasure.GetMethod(implementation);
                if (!isInterface)
                {
                    // The runtime looks for an implementation only in a class that lists the interface or in its base classes
                    bool isDeclared = TypeRelations.GetDefinition((TypeSymbol)implementation.ContainingSymbol!) == type;
                    if (isDeclared && !emitted.Interfaces.Contains(erasedContainer) && FindClassMethod(type.BaseType, method) is null)
                        emitted.EmittedInterfaces = emitted.Interfaces.Add(erasedContainer);

                    // A base class that implements the interface has already connected the method
                    if (!isDeclared && Implements(emitted.BaseType, erasedContainer) || IsFoundByRuntime(erasedImplementation, erasedMethod))
                        continue;
                }

                AddBridge(type, erasedMethod, erasedImplementation, isExplicit: true);
            }
        }
    }

    private MethodSymbol? FindDeclaredMethod(SourceTypeSymbol type, MethodSymbol method)
        => _compilation.MemberLookup.GetMembers(type, method.Name).OfType<MethodSymbol>().FirstOrDefault(m =>
            !m.IsStatic && !m.IsAbstract && m.IsVirtual && _compilation.MemberLookup.IsSubsignature(m, method));

    private MethodSymbol? FindClassMethod(TypeSymbol? type, MethodSymbol method)
    {
        for (TypeSymbol? current = type is SourceTypeSymbol source ? KnownTypes.Relations.GetThisType(source) : type; current is NamedTypeSymbol named; current = KnownTypes.Relations.GetBaseType(current))
        {
            MethodSymbol? candidate = _compilation.MemberLookup.GetMembers(named, method.Name).OfType<MethodSymbol>().FirstOrDefault(m =>
                !m.IsStatic && _compilation.MemberLookup.IsSubsignature(m, method));
            if (candidate is not null)
                return candidate;
        }

        return null;
    }

    private bool IsFoundByRuntime(MethodSymbol implementation, MethodSymbol method)
    {
        if (implementation.MetadataName != method.MetadataName || implementation.TypeParameters.Length != method.TypeParameters.Length ||
            !(implementation.IsVirtual || implementation.IsAbstract || implementation.IsOverride) || implementation.DeclaredAccessibility != Accessibility.Public)
        {
            return false;
        }

        ImmutableArray<TypeParameterSymbol> typeParameters = implementation.TypeParameters;
        MethodSymbol adapted = Instantiate(method, typeParameters);
        return HasSameParameters(implementation, adapted) && implementation.ReturnType == adapted.ReturnType;
    }

    private static bool Implements(TypeSymbol? type, TypeSymbol @interface)
    {
        for (TypeSymbol? current = type; current is not null; current = current.BaseType)
        {
            if (current == @interface || current.Interfaces.Any(i => Implements(i, @interface)))
                return true;
        }

        return false;
    }
}
