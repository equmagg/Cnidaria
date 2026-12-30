using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Cnidaria.Cs;

namespace Cnidaria.Java;

///<summary>Maps the types and the members of Java to those that exist at run time</summary>
///<remarks>
///Every reference type argument becomes Object, so all of them share one instantiation, and every primitive one keeps an instantiation of its own.
///A type parameter that no primitive type can take the place of disappears, and its bound replaces it
///</remarks>
internal sealed class Erasure
{
    private readonly Compilation _compilation;
    private readonly NamedTypeSymbol _systemComparable;
    private readonly Dictionary<SourceTypeSymbol, EmittedTypeSymbol> _sourceTypes = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<SourceTypeSymbol, EmittedTypeSymbol> _staticHosts = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<TypeParameterSymbol, TypeParameterSymbol> _typeParameters = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<SourceTypeSymbol, string> _localTypeNames = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<SourceTypeSymbol, EmittedFieldSymbol> _outerInstances = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<SourceTypeSymbol, ImmutableArray<EmittedFieldSymbol>> _captures = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<SourceFieldSymbol, EmittedFieldSymbol> _fields = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<SourceMethodSymbol, EmittedMethodSymbol> _methods = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<SourceMethodSymbol, MethodSymbol> _metadataMethods = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<ParameterSymbol, ParameterSymbol> _parameters = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<TypeSymbol, TypeSymbol> _types = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<MethodSymbol, MethodSymbol> _calledMethods = new(ReferenceEqualityComparer.Instance);

    public Erasure(Compilation compilation)
    {
        _compilation = compilation;
        _systemComparable = compilation.FindNamespace("System")?.GetTypeMembers("IComparable", 0).FirstOrDefault()
            ?? throw new InvalidOperationException("The system library has no IComparable.");
        Enum = (NamedTypeSymbol)GetType(KnownTypes.Enum);
    }

    ///<summary>Contains all types of the module</summary>
    public SyntheticNamespaceSymbol GlobalNamespace { get; } = new("", containing: null, isGlobal: true);
    public NamedTypeSymbol Enum { get; }

    private KnownTypes KnownTypes => _compilation.KnownTypes;
    private TypeRelations Relations => KnownTypes.Relations;

    // Types

    public TypeSymbol GetType(TypeSymbol type)
    {
        // Every expression captures the wildcards in its type again
        if (type is CapturedTypeSymbol or IntersectionTypeSymbol)
            return GetBound(Relations.GetUpperBounds(type));
        if (_types.TryGetValue(type, out TypeSymbol? erased))
            return erased;

        erased = type switch
        {
            ArrayTypeSymbol array when array.IsSZArray => _compilation.TypeManager.GetArrayType(GetElementType(array.ElementType), array.Rank),
            TypeParameterSymbol parameter => Relations.IsSpecializable(parameter) ? GetTypeParameter(parameter) : GetType(Relations.GetUpperBounds(parameter)[0]),
            NamedTypeSymbol named => GetNamedType(named),
            _ => type,
        };
        _types.Add(type, erased);
        return erased;
    }

    private TypeParameterSymbol GetTypeParameter(TypeParameterSymbol parameter)
    {
        if (_typeParameters.TryGetValue(parameter, out TypeParameterSymbol? erased))
            return erased;

        switch (parameter.ContainingSymbol)
        {
            case SourceTypeSymbol type:
                AddTypeParameters(type.TypeParameters, type.MetadataType!.TypeParameters);
                break;
            case SourceMethodSymbol method:
                AddTypeParameters(method.TypeParameters, GetDefinition(method).TypeParameters);
                break;
            default:
                return parameter;
        }

        return _typeParameters[parameter];
    }

    private void AddTypeParameters(ImmutableArray<TypeParameterSymbol> declared, ImmutableArray<TypeParameterSymbol> erased)
    {
        foreach ((TypeParameterSymbol parameter, TypeParameterSymbol counterpart) in declared.Where(Relations.IsSpecializable).Zip(erased))
            _typeParameters.Add(parameter, counterpart);
    }

    // The bounds do not say which interface a value was seen as before
    private TypeSymbol GetBound(ImmutableArray<TypeSymbol> bounds)
        => bounds.Length == 1 || !TypeFacts.IsInterface(bounds[0]) ? GetType(bounds[0]) : KnownTypes.Object;

    // An array of wrappers is also one of any supertype, and only Object is a supertype of its elements at run time
    private TypeSymbol GetElementType(TypeSymbol type)
    {
        if (TypeRelations.GetDefinition(type) == KnownTypes.Comparable)
            return KnownTypes.Object;
        if (TypeFacts.UnderlyingValueType(type) is not TypeSymbol primitive)
            return GetType(type);

        return primitive.Interfaces.FirstOrDefault(i => i is SubstitutedNamedTypeSymbol named && named.OriginalDefinition.Name == "IComparable" && named.TypeArguments[0] == primitive) ?? KnownTypes.Object;
    }

    private TypeSymbol GetNamedType(NamedTypeSymbol type)
    {
        NamedTypeSymbol definition = type.OriginalDefinition;
        if (definition == KnownTypes.Comparable)
            return _systemComparable;
        if (definition is SourceTypeSymbol source)
        {
            NamedTypeSymbol erased = GetDefinition(source);
            return erased.Arity == 0 ? erased : Relations.Construct(erased, GetTypeArguments(source.TypeParameters, type));
        }

        if (TypeRelations.IsRaw(type))
            return Relations.Construct(definition, definition.TypeParameters.Select(_ => KnownTypes.Object));
        if (!TypeRelations.IsParameterized(type))
            return type;

        return Relations.Construct(definition, KnownTypes.IsErasedGeneric(definition) ? type.TypeArguments.Select(GetTypeArgument) : type.TypeArguments.Select(GetType));
    }

    private IEnumerable<TypeSymbol> GetTypeArguments(ImmutableArray<TypeParameterSymbol> parameters, NamedTypeSymbol type)
        => TypeRelations.IsRaw(type) ? parameters.Where(Relations.IsSpecializable).Select(_ => KnownTypes.Object) : GetTypeArguments(parameters, type.TypeArguments);

    private IEnumerable<TypeSymbol> GetTypeArguments(ImmutableArray<TypeParameterSymbol> parameters, ImmutableArray<TypeSymbol> arguments)
        => arguments.Where((_, i) => Relations.IsSpecializable(parameters[i])).Select(GetTypeArgument);

    private TypeSymbol GetTypeArgument(TypeSymbol argument) => argument switch
    {
        // A primitive type argument leaves nothing of a wildcard that is bounded by the type parameter
        CapturedTypeSymbol captured => GetTypeArgument(captured.Wildcard.Bound),
        WildcardTypeSymbol wildcard => GetTypeArgument(wildcard.Bound),
        TypeParameterSymbol parameter when Relations.IsSpecializable(parameter) => GetType(argument),
        _ => TypeFacts.IsReference(argument) ? KnownTypes.Object : GetType(argument),
    };

    ///<summary>Whether a value of one type at run time is one of the other type without a check</summary>
    public bool IsSubtype(TypeSymbol source, TypeSymbol target)
    {
        if (source == target)
            return true;
        if (source is TypeParameterSymbol || source.IsValueType)
            return false;
        if (target == KnownTypes.Object)
            return true;
        if (source is ArrayTypeSymbol sourceArray && target is ArrayTypeSymbol targetArray)
            return sourceArray.IsSZArray && targetArray.IsSZArray && IsSubtype(sourceArray.ElementType, targetArray.ElementType);

        return source.BaseType is TypeSymbol baseType && IsSubtype(baseType, target) || source.Interfaces.Any(i => IsSubtype(i, target));
    }

    // Declarations

    ///<summary>Gives local and anonymous classes the names that they have at run time</summary>
    public void NameLocalTypes(IEnumerable<SourceTypeSymbol> types)
    {
        foreach (IGrouping<SourceTypeSymbol, SourceTypeSymbol> group in types.Where(static t => t.EnclosingScope is not null).GroupBy(static t => (SourceTypeSymbol)t.ContainingSymbol!))
        {
            // The bodies of enum constants have taken the first numbers
            int anonymousCount = group.Key.GetNestedTypes().Count(static t => t is SourceTypeSymbol nested && nested.IsEnumConstantBody);
            Dictionary<string, int> counts = [];
            foreach (SourceTypeSymbol type in group.OrderBy(static t => t.Syntax.Span.Start))
            {
                int number = type.IsAnonymous ? ++anonymousCount : counts[type.Name] = counts.GetValueOrDefault(type.Name) + 1;
                _localTypeNames.Add(type, $"{number}{type.Name}");
            }
        }
    }

    ///<summary>Returns the type that exists at run time for one from Java, also from another module</summary>
    public NamedTypeSymbol GetDefinition(SourceTypeSymbol type) => type.MetadataType ?? Declare(type);

    ///<summary>Whether a variable of an erased type can hold a value that has no identity</summary>
    public bool CanHoldValue(TypeSymbol type)
        => type.IsValueType || type is TypeParameterSymbol || TypeFacts.IsInterface(type) || type is NamedTypeSymbol named && IsValueClass(named) ||
            type.SpecialType is SpecialType.System_Object or SpecialType.System_ValueType or SpecialType.System_Enum;

    public bool IsValueClass(NamedTypeSymbol type) => type.OriginalDefinition is EmittedTypeSymbol emitted
        ? emitted.IsValueClass
        : Relations.ImportDefinition(type.OriginalDefinition) is SourceTypeSymbol source && source.IsValueClass;

    ///<summary>Returns the emitted type without its members</summary>
    public EmittedTypeSymbol Declare(SourceTypeSymbol type)
    {
        if (_sourceTypes.TryGetValue(type, out EmittedTypeSymbol? emitted))
            return emitted;

        (string name, Symbol container) = Place(type);
        emitted = new EmittedTypeSymbol(name, container, type.TypeKind, GetAccessibility(type, type)) { IsFinal = type.IsSealed, HasNoInstances = type.IsAbstract, IsValueClass = type.IsValueClass };
        _sourceTypes.Add(type, emitted);
        emitted.EmittedTypeParameters = [.. type.TypeParameters.Where(Relations.IsSpecializable).Select((p, i) => new TypeParameterSymbol(p.Name, emitted, i, []))];
        AddTypeParameters(type.TypeParameters, emitted.EmittedTypeParameters);
        AddType(container, emitted);
        return emitted;
    }

    // A nested type has no access to the type parameters around it, so it cannot be nested in every instantiation
    private (string Name, Symbol Container) Place(SourceTypeSymbol type)
    {
        if (type.ContainingSymbol is not SourceTypeSymbol outer)
            return (type.Name, GetNamespace((NamespaceSymbol)type.ContainingSymbol!));

        return Place(Declare(outer), _localTypeNames.GetValueOrDefault(type, type.Name));
    }

    private static (string Name, Symbol Container) Place(EmittedTypeSymbol outer, string name)
        => outer.Arity == 0 ? (name, outer) : ($"{outer.Name}${name}", outer.ContainingSymbol);

    ///<summary>Adds the class of the objects that a lambda expression creates</summary>
    public EmittedTypeSymbol AddFunctionType(EmittedTypeSymbol outer, string name, ImmutableArray<TypeParameterSymbol> typeParameters)
    {
        (name, Symbol container) = Place(outer, name);
        var type = new EmittedTypeSymbol(name, container, TypeKind.Class, Accessibility.Internal) { IsFinal = true, HasRelaxedInitializer = true };
        type.EmittedTypeParameters = [.. typeParameters.Select((p, i) => new TypeParameterSymbol(p.Name, type, i, []))];
        AddType(container, type);
        return type;
    }

    private SyntheticNamespaceSymbol GetNamespace(NamespaceSymbol @namespace)
        => @namespace.ContainingSymbol is NamespaceSymbol parent ? GetNamespace(parent).GetOrAddNamespace(@namespace.Name) : GlobalNamespace;

    private static void AddType(Symbol container, EmittedTypeSymbol type)
    {
        if (container is EmittedTypeSymbol outer)
            outer.AddMember(type);
        else
            ((SyntheticNamespaceSymbol)container).AddType(type);
    }

    ///<summary>Returns the type with the static members, which all instantiations of a generic type share</summary>
    public EmittedTypeSymbol GetStaticHost(SourceTypeSymbol type)
    {
        EmittedTypeSymbol emitted = Declare(type);
        if (emitted.Arity == 0)
            return emitted;
        if (_staticHosts.TryGetValue(type, out EmittedTypeSymbol? host))
            return host;

        host = new EmittedTypeSymbol(GetStaticHostName(emitted), emitted.ContainingSymbol, TypeKind.Class, GetAccessibility(type, type))
        {
            IsFinal = true,
            HasNoInstances = true,
            EmittedBaseType = KnownTypes.Object,
        };
        _staticHosts.Add(type, host);
        AddType(emitted.ContainingSymbol, host);
        return host;
    }

    private static string GetStaticHostName(NamedTypeSymbol type) => $"<Static>{type.Name}";

    ///<summary>Finds the type with the static members of a type from another module</summary>
    private static NamedTypeSymbol FindStaticHost(NamedTypeSymbol type)
    {
        if (type.Arity == 0)
            return type;

        string name = GetStaticHostName(type);
        ImmutableArray<NamedTypeSymbol> hosts = type.ContainingSymbol is NamedTypeSymbol outer ? outer.GetTypeMembers(name, 0) : ((NamespaceSymbol)type.ContainingSymbol!).GetTypeMembers(name, 0);
        // A type without static members has no host
        return hosts.FirstOrDefault() ?? type;
    }

    // Classes nested in each other can use their private members in Java
    private Accessibility GetAccessibility(Symbol symbol, SourceTypeSymbol type)
        => symbol.DeclaredAccessibility == Accessibility.Private && (type.ContainingSymbol is SourceTypeSymbol || type.HasLocalTypes || type.GetNestedTypes().Any() || Declare(type).Arity != 0)
            ? Accessibility.Internal
            : symbol.DeclaredAccessibility;

    ///<summary>Sets the supertypes, once all types are declared</summary>
    public void DeclareSupertypes(SourceTypeSymbol type)
    {
        EmittedTypeSymbol emitted = Declare(type);
        emitted.EmittedBaseType = type.BaseType is null ? null : GetType(type.BaseType);
        emitted.EmittedInterfaces = [.. type.Interfaces.Select(GetType).Distinct()];
    }

    public void DeclareMembers(SourceTypeSymbol type)
    {
        EmittedTypeSymbol emitted = Declare(type);
        if (type.HasOuterInstance)
            _outerInstances.Add(type, AddField("this$0", GetOuterInstanceType(type)));
        _captures.Add(type, [.. type.CapturedVariables.Select(c => AddField($"val${c.Variable.Name}", GetVariableType(c.Variable)))]);

        foreach (Symbol member in type.GetMembers())
        {
            switch (member)
            {
                case SourceFieldSymbol field:
                    Declare(field);
                    break;
                case SourceMethodSymbol method:
                    Declare(method);
                    break;
            }
        }

        EmittedFieldSymbol AddField(string name, TypeSymbol fieldType)
        {
            var field = new EmittedFieldSymbol(name, emitted, GetType(Relations.Substitute(fieldType, type.OuterTypeMap)), Accessibility.Internal) { IsFinal = true };
            emitted.AddMember(field);
            return field;
        }
    }

    private EmittedTypeSymbol GetHost(SourceTypeSymbol type, bool isStatic) => isStatic ? GetStaticHost(type) : Declare(type);

    private void Declare(SourceFieldSymbol field)
    {
        EmittedTypeSymbol host = GetHost(field.DeclaringType, field.IsStatic);
        var emitted = new EmittedFieldSymbol(field.Name, host, GetType(field.Type), GetAccessibility(field, field.DeclaringType))
        {
            HasNoInstance = field.IsStatic,
            IsFinal = field.IsReadOnly,
            ConstantValue = field.ConstantValueOpt,
        };
        _fields.Add(field, emitted);
        host.AddMember(emitted);
    }

    private void Declare(SourceMethodSymbol method)
    {
        EmittedTypeSymbol host = GetHost(method.DeclaringType, method.IsStatic);
        MethodKinds kinds = (method.IsStatic ? MethodKinds.Static : 0) | (method.IsVirtual ? MethodKinds.Virtual : 0) |
            (method.IsAbstract ? MethodKinds.Abstract : 0) | (method.IsSealed ? MethodKinds.Final : 0);
        var emitted = new EmittedMethodSymbol(method.IsConstructor ? ".ctor" : method.Name, host, GetAccessibility(method, method.DeclaringType)) { MethodKinds = kinds };
        ImmutableArray<TypeParameterSymbol> typeParameters = [.. method.TypeParameters.Where(Relations.IsSpecializable)];
        emitted.SetTypeParameters(typeParameters.Select(static p => p.Name));
        AddTypeParameters(typeParameters, emitted.TypeParameters);

        // The constructors of an enum also take the name and the ordinal number of the constant, those of an inner class what its objects use of the code around it
        ImmutableArray<(string Name, TypeSymbol Type)> leading = [];
        IEnumerable<(string Name, TypeSymbol Type)> trailing = [];
        if (method.IsConstructor)
        {
            if (method.DeclaringType.IsEnum)
                leading = [("<name>", KnownTypes.String), ("<ordinal>", KnownTypes.Int)];
            else if (GetOuterInstance(method.DeclaringType) is EmittedFieldSymbol outerInstance)
                leading = [(outerInstance.Name, outerInstance.Type)];
            trailing = GetCaptures(method.DeclaringType).Select(static f => (f.Name, f.Type));
        }

        emitted.SetSignature(GetType(method.ReturnType), [.. leading, .. method.Parameters.Select(p => (p.Name, GetType(p.Type))), .. trailing]);
        int offset = leading.Length;
        for (int i = 0; i < method.Parameters.Length; i++)
            _parameters.Add(method.Parameters[i], emitted.Parameters[i + offset]);

        _methods.Add(method, emitted);
        host.AddMember(emitted);
    }

    private TypeSymbol GetOuterInstanceType(SourceTypeSymbol type) => Relations.GetThisType((SourceTypeSymbol)type.ContainingSymbol!);

    ///<summary>Finds a method of another module, whose signature was erased in the same way</summary>
    private MethodSymbol FindMetadataMethod(SourceMethodSymbol method)
    {
        SourceTypeSymbol type = method.DeclaringType;
        List<TypeSymbol> parameterTypes = [.. method.Parameters.Select(static p => p.Type)];
        if (method.IsConstructor && type.IsEnum)
            parameterTypes.InsertRange(0, [KnownTypes.String, KnownTypes.Int]);
        else if (method.IsConstructor && type.HasOuterInstance)
            parameterTypes.Insert(0, Relations.Substitute(GetOuterInstanceType(type), type.OuterTypeMap));

        // An override of a system method has taken over its name
        string[] names = method.IsConstructor ? [".ctor"] : [method.Name, .. method.OverriddenMethods.Select(o => GetMethod(o).MetadataName)];
        TypeParameterSymbol[] typeParameters = [.. method.TypeParameters.Where(Relations.IsSpecializable)];
        NamedTypeSymbol host = method.IsStatic ? FindStaticHost(type.MetadataType!) : type.MetadataType!;
        return host.GetMembers().OfType<MethodSymbol>().FirstOrDefault(IsCounterpart)
            ?? throw new InvalidOperationException($"The method '{type.Name}.{method.Name}' is missing in its module.");

        bool IsCounterpart(MethodSymbol candidate)
        {
            if (!names.Contains(candidate.MetadataName) || candidate.IsStatic != method.IsStatic || candidate.TypeParameters.Length != typeParameters.Length || candidate.Parameters.Length != parameterTypes.Count)
                return false;

            ImmutableDictionary<TypeParameterSymbol, TypeSymbol> map = TypeRelations.CreateMap([.. typeParameters], candidate.TypeParameters.CastArray<TypeSymbol>());
            return parameterTypes.Prepend(method.ReturnType).Select(t => GetType(Relations.Substitute(t, map))).SequenceEqual(candidate.Parameters.Select(static p => p.Type).Prepend(candidate.ReturnType));
        }
    }

    ///<summary>Gives a method in the emitted module the signature of a lambda expression</summary>
    public void DeclareLambda(LambdaSymbol lambda, EmittedMethodSymbol method)
    {
        method.SetSignature(GetType(lambda.ReturnType), lambda.Parameters.Select(p => (p.Name, GetType(p.Type))));
        for (int i = 0; i < lambda.Parameters.Length; i++)
            _parameters.Add(lambda.Parameters[i], method.Parameters[i]);
    }

    // Members

    ///<summary>Returns the field with the enclosing instance, which the first parameter of every constructor sets</summary>
    public EmittedFieldSymbol? GetOuterInstance(SourceTypeSymbol type) => _outerInstances.GetValueOrDefault(type);

    ///<summary>Returns the fields for the captured variables of a class, which the last parameters of every constructor set</summary>
    public ImmutableArray<EmittedFieldSymbol> GetCaptures(SourceTypeSymbol type) => _captures[type];

    ///<param name="variable">A local variable or a parameter</param>
    public static TypeSymbol GetVariableType(Symbol variable) => (variable as LocalVariableSymbol)?.Type ?? ((ParameterSymbol)variable).Type;

    ///<summary>Returns the method that this module contains for one of its own methods</summary>
    public EmittedMethodSymbol GetEmittedMethod(SourceMethodSymbol method) => _methods[method];

    ///<summary>Returns the method that exists at run time for one from Java, also from another module</summary>
    public MethodSymbol GetDefinition(SourceMethodSymbol method)
    {
        if (method.DeclaringType.MetadataType is null)
            return _methods[method];
        if (!_metadataMethods.TryGetValue(method, out MethodSymbol? found))
            _metadataMethods.Add(method, found = FindMetadataMethod(method));

        return found;
    }

    private FieldSymbol GetDefinition(SourceFieldSymbol field)
    {
        if (field.DeclaringType.MetadataType is not NamedTypeSymbol type)
            return _fields[field];

        return (field.IsStatic ? FindStaticHost(type) : type).GetMembers().OfType<FieldSymbol>().First(f => f.Name == field.Name);
    }

    ///<summary>Finds the method of another module that initializes a type when it is called</summary>
    ///<returns>Null when the type has nothing to initialize</returns>
    public static MethodSymbol? FindInitializationTrigger(NamedTypeSymbol metadataType, string name)
        => FindStaticHost(metadataType).GetMembers().OfType<MethodSymbol>().FirstOrDefault(m => m.Name == name);

    ///<summary>Returns a parameter of a method in source</summary>
    public ParameterSymbol GetParameter(ParameterSymbol parameter) => _parameters[parameter];

    public FieldSymbol GetField(FieldSymbol field)
    {
        if (field.OriginalDefinition is not SourceFieldSymbol source)
            return FindMember(GetContainer(field, isErased: field is RawFieldSymbol), field.OriginalDefinition);

        FieldSymbol definition = GetDefinition(source);
        return source.IsStatic ? definition : FindMember(GetContainer(field, isErased: field is RawFieldSymbol), definition);
    }

    public MethodSymbol GetMethod(MethodSymbol method)
    {
        if (!_calledMethods.TryGetValue(method, out MethodSymbol? erased))
            _calledMethods.Add(method, erased = FindMethod(method));

        return erased;
    }

    private MethodSymbol FindMethod(MethodSymbol method)
    {
        MethodSymbol original = method.OriginalDefinition;
        if (original.ContainingSymbol == KnownTypes.Comparable)
            return _systemComparable.GetMembers().OfType<MethodSymbol>().First();

        MethodSymbol definition = original is SourceMethodSymbol source ? GetDefinition(source) : original;
        bool isRaw = method is DerivedMethodSymbol;
        // Any instantiation of a library type has the same static methods
        MethodSymbol result = original is SourceMethodSymbol && method.IsStatic ? definition : FindMember(GetContainer(method, isRaw || method.IsStatic), definition);
        if (definition.TypeParameters.IsEmpty)
            return result;
        if (isRaw)
            return new ConstructedMethodSymbol(result, [.. definition.TypeParameters.Select(_ => KnownTypes.Object)], _compilation.TypeManager);
        if (method is not ConstructedMethodSymbol)
            return result;

        IEnumerable<TypeSymbol> arguments = original is SourceMethodSymbol
            ? GetTypeArguments(original.TypeParameters, method.TypeArguments)
            : method.TypeArguments.Select(a => KnownTypes.IsErasedGeneric((NamedTypeSymbol)original.ContainingSymbol!) ? GetTypeArgument(a) : GetType(a));
        return new ConstructedMethodSymbol(result, [.. arguments], _compilation.TypeManager);
    }

    // The definition of a generic type is its raw type, but its own declarations refer to the members of the current instantiation
    private NamedTypeSymbol GetContainer(Symbol member, bool isErased)
    {
        var container = (NamedTypeSymbol)member.ContainingSymbol!;
        return (NamedTypeSymbol)GetType(isErased || !TypeRelations.IsRaw(container) ? container : Relations.GetThisType(container));
    }

    ///<summary>Finds the member of an instantiation that belongs to a member of its definition</summary>
    public static T FindMember<T>(NamedTypeSymbol container, T definition) where T : Symbol
        => container.OriginalDefinition == container ? definition : container.GetMembers().OfType<T>().First(m => GetOriginalDefinition(m) == definition);

    private static Symbol GetOriginalDefinition(Symbol member) => member switch
    {
        FieldSymbol field => field.OriginalDefinition,
        MethodSymbol method => method.OriginalDefinition,
        _ => member,
    };
}
