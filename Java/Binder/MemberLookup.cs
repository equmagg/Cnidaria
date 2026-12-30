using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Cnidaria.Cs;

namespace Cnidaria.Java;

///<summary>Describes an interface that a lambda expression can implement</summary>
///<param name="Type">The interface without wildcards</param>
///<param name="Method">The only method that needs an implementation</param>
internal sealed record FunctionalInterface(TypeSymbol Type, MethodSymbol Method);

///<summary>Describes a property of a C# type with the accessors that it declares or inherits</summary>
internal sealed record PropertyAccessors(PropertySymbol Property, MethodSymbol? Getter, MethodSymbol? Setter);

///<summary>Finds the fields, methods and properties that a type has in Java</summary>
///<remarks>
///Usable once the supertypes and the members of the source types are known.
///Inside of a generic type its own members are the declared symbols, everywhere else their types have the type arguments
///</remarks>
internal sealed class MemberLookup(KnownTypes types)
{
    private readonly Dictionary<TypeSymbol, ImmutableArray<NamedTypeSymbol>> _containersByType = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<NamedTypeSymbol, ILookup<string, Symbol>> _membersByContainer = new(ReferenceEqualityComparer.Instance);

    ///<summary>Returns the types that declare the members of a type, in the order in which they hide each other</summary>
    ///<remarks>Classes come before interfaces, and a companion stands for its system type</remarks>
    public ImmutableArray<NamedTypeSymbol> GetContainers(TypeSymbol type)
    {
        if (_containersByType.TryGetValue(type, out ImmutableArray<NamedTypeSymbol> containers))
            return containers;

        List<NamedTypeSymbol> classes = [];
        List<NamedTypeSymbol> interfaces = [];
        AddContainers(type, classes, interfaces);
        if (types.GetCompanion(types.Object) is NamedTypeSymbol root && !classes.Contains(root))
            classes.Add(root);

        // An interface hides the members of Object, a class does not leave them to its interfaces
        containers = classes.Count == 1 ? [.. interfaces, .. classes] : [.. classes, .. interfaces];
        _containersByType.Add(type, containers);
        return containers;
    }

    private void AddContainers(TypeSymbol type, List<NamedTypeSymbol> classes, List<NamedTypeSymbol> interfaces)
    {
        if (TypeRelations.HasUpperBounds(type))
        {
            foreach (TypeSymbol bound in types.Relations.GetUpperBounds(type))
                AddContainers(bound, classes, interfaces);

            return;
        }

        for (TypeSymbol? current = types.Relations.Capture(type); current is not null; current = types.Relations.GetBaseType(current))
        {
            // The system members of the type are not Java members, and its supertypes only have those of Object
            if (types.GetCompanion(current) is NamedTypeSymbol companion)
            {
                if (!classes.Contains(companion))
                    classes.Add(companion);

                return;
            }

            if (TypeFacts.IsInterface(current))
            {
                AddInterfaces([current], interfaces);
                return;
            }

            if (current is NamedTypeSymbol named && !classes.Contains(named))
                classes.Add(named);

            AddInterfaces(types.Relations.GetInterfaces(current), interfaces);
        }
    }

    private void AddInterfaces(ImmutableArray<TypeSymbol> interfaces, List<NamedTypeSymbol> result)
    {
        foreach (TypeSymbol type in interfaces)
        {
            if (type is not NamedTypeSymbol @interface || result.Contains(@interface))
                continue;

            result.Add(@interface);
            AddInterfaces(types.Relations.GetInterfaces(@interface), result);
        }
    }

    public IEnumerable<Symbol> GetMembers(NamedTypeSymbol container, string name) => GetMemberLookup(container)[name];

    ///<summary>Returns the methods of one type, without the ones that it inherits</summary>
    public IEnumerable<MethodSymbol> GetMethods(NamedTypeSymbol container) => GetMemberLookup(container).SelectMany(static g => g).OfType<MethodSymbol>();

    private ILookup<string, Symbol> GetMemberLookup(NamedTypeSymbol container)
    {
        if (!_membersByContainer.TryGetValue(container, out ILookup<string, Symbol>? members))
            _membersByContainer.Add(container, members = GetDeclaredMembers(container).ToLookup(static m => m.Name, StringComparer.Ordinal));

        return members;
    }

    // A static member belongs to all instantiations of an erased type, the raw type erases the other ones
    private IEnumerable<Symbol> GetDeclaredMembers(NamedTypeSymbol container)
    {
        NamedTypeSymbol definition = container.OriginalDefinition;
        if (definition.Arity == 0 || !KnownTypes.IsErasedGeneric(definition))
            return definition is SourceTypeSymbol ? container.GetMembers() : container.GetMembers().Select(types.Relations.Import);
        if (types.Relations.GetThisType(definition) == container)
            return definition.GetMembers();
        if (!TypeRelations.IsRaw(container))
            return container.GetMembers().Zip(definition.GetMembers(), static (member, original) => IsStatic(original) ? original : member);

        return definition.GetMembers().Select(m => m switch
        {
            FieldSymbol field when !field.IsStatic => new RawFieldSymbol(field, definition, types.Relations.Erase(field.Type)),
            MethodSymbol method when !method.IsStatic => new DerivedMethodSymbol(
                method, definition, [], types.Relations.Erase(method.ReturnType), method.Parameters.Select(p => types.Relations.Erase(p.Type))),
            _ => m,
        });
    }

    private static bool IsStatic(Symbol member) => member is FieldSymbol field && field.IsStatic || member is MethodSymbol method && method.IsStatic || member is NamedTypeSymbol;

    ///<summary>Returns the methods with a name, without the ones that others override or hide</summary>
    public ImmutableArray<MethodSymbol> FindMethods(TypeSymbol type, string name)
    {
        ImmutableArray<MethodSymbol>.Builder methods = ImmutableArray.CreateBuilder<MethodSymbol>();
        foreach (NamedTypeSymbol container in GetContainers(type))
        {
            // Static methods of a superinterface are not inherited
            bool withoutStatics = TypeFacts.IsInterface(container) && container.OriginalDefinition != TypeRelations.GetDefinition(type);
            foreach (Symbol member in GetMembers(container, name))
            {
                if (member is MethodSymbol method && !method.IsConstructor && !(withoutStatics && method.IsStatic) && !methods.Any(m => IsSubsignature(m, method)))
                    methods.Add(method);
            }
        }

        return methods.ToImmutable();
    }

    ///<summary>Finds the method that a lambda expression with a target type implements, JLS 9.8 and 9.9</summary>
    ///<returns>Null when the type is not a functional interface</returns>
    public FunctionalInterface? FindFunctionalInterface(TypeSymbol type)
    {
        if (!(type is IntersectionTypeSymbol intersection ? intersection.Types.All(TypeFacts.IsInterface) : TypeFacts.IsInterface(type)))
            return null;
        if (type is NamedTypeSymbol named && TypeRelations.HasWildcard(named))
            type = types.Relations.Construct(named.OriginalDefinition, named.TypeArguments.Select((a, i) => a is WildcardTypeSymbol wildcard ? GetParameterization(wildcard, named, i) : a));

        MethodSymbol? function = null;
        List<MethodSymbol> methods = [];
        foreach (MethodSymbol method in GetContainers(type).Where(TypeFacts.IsInterface).SelectMany(GetMethods))
        {
            if (!types.IsInstanceMethod(method) || IsObjectMethod(method) || methods.Exists(m => m.Name == method.Name && IsSubsignature(m, method)))
                continue;

            methods.Add(method);
            if (!method.IsAbstract)
                continue;
            if (function is not null)
                return null;

            function = method;
        }

        return function is null ? null : new FunctionalInterface(type, function);
    }

    private TypeSymbol GetParameterization(WildcardTypeSymbol wildcard, NamedTypeSymbol type, int index)
    {
        if (wildcard.WildcardKind != WildcardKind.Unbounded)
            return wildcard.Bound;

        TypeSymbol bound = types.Relations.GetUpperBounds(type.OriginalDefinition.TypeParameters[index])[0];
        return bound is NamedTypeSymbol named && !TypeRelations.IsParameterized(named) ? bound : types.Relations.Erase(bound);
    }

    // Every class has an implementation of these methods
    private bool IsObjectMethod(MethodSymbol method)
        => GetMembers(types.GetCompanion(types.Object)!, method.Name).OfType<MethodSymbol>().Any(m => types.IsInstanceMethod(m) && HasSameParameters(method, m, static t => t));

    ///<summary>Returns the field with a name, or all of them when several supertypes declare one</summary>
    public ImmutableArray<FieldSymbol> FindFields(TypeSymbol type, string name)
    {
        if (types.GetCompanion(type) is NamedTypeSymbol companion)
            return [.. GetMembers(companion, name).OfType<FieldSymbol>()];
        if (TypeRelations.HasUpperBounds(type))
            return FindFields(types.Relations.GetUpperBounds(type), name);
        if (types.Relations.Capture(type) is not NamedTypeSymbol named)
            return [];
        if (GetMembers(named, name).OfType<FieldSymbol>().FirstOrDefault() is FieldSymbol field)
            return [field];

        ImmutableArray<TypeSymbol> interfaces = types.Relations.GetInterfaces(named);
        return FindFields(types.Relations.GetBaseType(named) is TypeSymbol baseType ? interfaces.Insert(0, baseType) : interfaces, name);
    }

    private ImmutableArray<FieldSymbol> FindFields(ImmutableArray<TypeSymbol> supertypes, string name)
    {
        List<FieldSymbol> fields = [];
        foreach (FieldSymbol field in supertypes.SelectMany(t => FindFields(t, name)))
        {
            if (!fields.Contains(field))
                fields.Add(field);
        }

        return [.. fields];
    }

    ///<summary>Finds a property without parameters</summary>
    public PropertyAccessors? FindProperty(TypeSymbol type, string name)
        => FindProperties(type, c => GetMembers(c, name).OfType<PropertySymbol>().Where(static p => p.Parameters.IsEmpty)).FirstOrDefault();

    ///<summary>Returns the indexers of a type, without the ones that others override or hide</summary>
    public List<PropertyAccessors> FindIndexers(TypeSymbol type)
        => FindProperties(type, c => GetMemberLookup(c).SelectMany(static g => g).OfType<PropertySymbol>().Where(static p => !p.Parameters.IsEmpty));

    private List<PropertyAccessors> FindProperties(TypeSymbol type, Func<NamedTypeSymbol, IEnumerable<PropertySymbol>> getProperties)
    {
        List<PropertyAccessors> found = [];
        foreach (NamedTypeSymbol container in GetContainers(type).SelectMany(GetSystemTypes))
        {
            bool withoutStatics = TypeFacts.IsInterface(container) && container.OriginalDefinition != TypeRelations.GetDefinition(type);
            foreach (PropertySymbol property in getProperties(container))
            {
                if (property.IsExplicitInterfaceImplementation || property.IsStatic && (withoutStatics || (property.GetMethod ?? property.SetMethod)?.IsAbstract == true))
                    continue;

                int index = found.FindIndex(f => f.Property.Parameters.Select(static p => p.Type).SequenceEqual(property.Parameters.Select(static p => p.Type)));
                if (index < 0)
                    found.Add(new PropertyAccessors(property, Import(property.GetMethod), Import(property.SetMethod)));
                // An override can declare only one of the accessors
                else if ((found[index].Getter ?? found[index].Setter)?.IsOverride == true)
                    found[index] = found[index] with { Getter = found[index].Getter ?? Import(property.GetMethod), Setter = found[index].Setter ?? Import(property.SetMethod) };
            }
        }

        return found;
    }

    private MethodSymbol? Import(MethodSymbol? accessor) => accessor is null ? null : (MethodSymbol)types.Relations.Import(accessor);

    // Java types have no properties, a companion stands for a system type that does
    private IEnumerable<NamedTypeSymbol> GetSystemTypes(NamedTypeSymbol container)
    {
        TypeSymbol? type = types.Unmap(container);
        if (type == container)
            return KnownTypes.IsErasedGeneric(container.OriginalDefinition) ? [] : [container];

        List<NamedTypeSymbol> systemTypes = [];
        while (type is NamedTypeSymbol named && TypeFacts.UnderlyingValueType(type) is null)
        {
            systemTypes.Add(named);
            type = type.BaseType;
        }

        return systemTypes;
    }

    ///<summary>Whether a type has an event with a name, which Java can only use through its methods</summary>
    public bool HasEvent(TypeSymbol type, string name) => GetContainers(type).Any(c => GetMembers(c, name).Any(static m => m.Kind == SymbolKind.Event));

    ///<summary>Whether a method overrides another one with the same name, JLS 8.4.2</summary>
    public bool IsSubsignature(MethodSymbol method, MethodSymbol other)
        => HasSameSignature(method, other) || method.TypeParameters.IsEmpty && HasSameParameters(method, other, types.Relations.Erase);

    ///<summary>Whether two methods with the same name have the same type parameters and parameter types</summary>
    public bool HasSameSignature(MethodSymbol first, MethodSymbol second)
    {
        if (first.TypeParameters.Length != second.TypeParameters.Length)
            return false;
        if (first.TypeParameters.IsEmpty)
            return HasSameParameters(first, second, static t => t);

        ImmutableDictionary<TypeParameterSymbol, TypeSymbol> map = TypeRelations.CreateMap(second.TypeParameters, first.TypeParameters);
        return first.TypeParameters.Zip(second.TypeParameters, HasSameBounds).All(static s => s) && HasSameParameters(first, second, Adapt);

        TypeSymbol Adapt(TypeSymbol type) => types.Relations.Substitute(type, map);

        bool HasSameBounds(TypeParameterSymbol parameter, TypeParameterSymbol other)
            => types.Relations.GetUpperBounds(parameter, first).ToHashSet().SetEquals(types.Relations.GetUpperBounds(other, second).Select(Adapt));
    }

    private bool HasSameParameters(MethodSymbol first, MethodSymbol second, Func<TypeSymbol, TypeSymbol> adapt)
        => types.GetParameters(first).Select(static p => p.Type).SequenceEqual(types.GetParameters(second).Select(p => adapt(p.Type)));

    ///<summary>Whether nothing but type arguments and type variables tells two methods with the same name apart</summary>
    public bool HasSameErasure(MethodSymbol first, MethodSymbol second)
        => types.GetParameters(first).Select(p => types.Relations.Erase(p.Type)).SequenceEqual(types.GetParameters(second).Select(p => types.Relations.Erase(p.Type)));

    ///<summary>Whether Java code can call the method</summary>
    public static bool IsExpressible(MethodSymbol method)
        => method.OriginalDefinition is SourceMethodSymbol || HasExpressibleTypes(method.OriginalDefinition) &&
            (KnownTypes.IsErasedGeneric((NamedTypeSymbol)method.ContainingSymbol!) || HasExpressibleTypes(method));

    private static bool HasExpressibleTypes(MethodSymbol method)
        => (TypeFacts.IsVoid(method.ReturnType) || TypeFacts.IsExpressible(method.ReturnType)) && method.Parameters.All(static p => TypeFacts.IsExpressible(p.Type));

    ///<summary>Finds the implementation that a non-virtual call of a virtual system method runs for a type</summary>
    public static MethodSymbol FindMostDerivedOverride(TypeSymbol type, MethodSymbol systemMethod)
    {
        for (TypeSymbol? current = type; current is NamedTypeSymbol named; current = current.BaseType)
        {
            foreach (Symbol member in named.GetMembers())
            {
                if (member is MethodSymbol method && !method.IsStatic && method.Name == systemMethod.Name &&
                    method.Parameters.Select(static p => p.Type).SequenceEqual(systemMethod.Parameters.Select(static p => p.Type)))
                {
                    return method;
                }
            }
        }

        return systemMethod;
    }

    ///<summary>Returns the package of a symbol declared in source</summary>
    public static NamespaceSymbol? GetSourcePackage(Symbol symbol)
    {
        Symbol? current = symbol;
        while (current is not null and not NamespaceSymbol)
            current = current.ContainingSymbol;

        return (NamespaceSymbol?)current;
    }
}
