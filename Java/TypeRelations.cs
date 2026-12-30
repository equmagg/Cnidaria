using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Cnidaria.Cs;

namespace Cnidaria.Java;

///<summary>Relates types to each other as Java sees them, JLS 4.5 to 4.10</summary>
///<remarks>
///The definition of a generic type stands for its raw type, inside of its own declaration the type is constructed with its parameters.
///A primitive type is a type argument of its own kind, no wildcard contains it and no raw type covers it
///</remarks>
internal sealed class TypeRelations(KnownTypes types, TypeManager typeManager, IReadOnlyDictionary<NamedTypeSymbol, SourceTypeSymbol> importedTypes)
{
    // Bounds that refer to themselves expand without an end
    private const int MaxDepth = 32;
    private const int MaxLubDepth = 2;

    private readonly Dictionary<(WildcardKind, TypeSymbol), WildcardTypeSymbol> _wildcards = [];
    private readonly Dictionary<TypeSymbol, ImmutableArray<TypeSymbol>> _interfaces = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<TypeParameterSymbol, bool> _specializable = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<Symbol, Symbol> _importedMembers = new(ReferenceEqualityComparer.Instance);
    private int _depth;

    // Construction

    public NamedTypeSymbol Construct(NamedTypeSymbol definition, IEnumerable<TypeSymbol> arguments) => typeManager.ConstructNamedType(definition, [.. arguments]);

    public WildcardTypeSymbol GetWildcard(WildcardKind kind, TypeSymbol bound)
    {
        if (!_wildcards.TryGetValue((kind, bound), out WildcardTypeSymbol? wildcard))
            _wildcards.Add((kind, bound), wildcard = new WildcardTypeSymbol(this, kind, bound));

        return wildcard;
    }

    public WildcardTypeSymbol UnboundedWildcard => GetWildcard(WildcardKind.Unbounded, types.Object);

    ///<summary>Returns the type of 'this' inside of a declaration</summary>
    public NamedTypeSymbol GetThisType(NamedTypeSymbol definition) => definition.Arity == 0 ? definition : Construct(definition, definition.TypeParameters);

    public TypeSymbol Substitute(TypeSymbol type, ImmutableArray<TypeParameterSymbol> parameters, IReadOnlyList<TypeSymbol> arguments)
        => Substitute(type, CreateMap(parameters, arguments));

    public TypeSymbol Substitute(TypeSymbol type, ImmutableDictionary<TypeParameterSymbol, TypeSymbol> map) => TypeSubstituter.Substitute(type, typeManager, map);

    public static ImmutableDictionary<TypeParameterSymbol, TypeSymbol> CreateMap(ImmutableArray<TypeParameterSymbol> parameters, IReadOnlyList<TypeSymbol> arguments)
        => parameters.Select((p, i) => KeyValuePair.Create(p, arguments[i])).ToImmutableDictionary();

    ///<summary>Returns the type that a member of a generic type has in one of its instantiations</summary>
    public TypeSymbol GetMemberType(TypeSymbol type, NamedTypeSymbol container)
        => IsRaw(container) ? Erase(type) : container is SubstitutedNamedTypeSymbol substituted ? Substitute(type, substituted.SubstitutionMap) : type;

    ///<summary>Returns the type of a record component in a pattern, where the unknown type arguments become their bounds</summary>
    public TypeSymbol GetComponentType(RecordComponent component, NamedTypeSymbol record)
        => ProjectUpwards(GetMemberType(component.Field.Type, (NamedTypeSymbol)Capture(record)));

    // Properties

    public static bool IsRaw(TypeSymbol type) => type is NamedTypeSymbol named && named.Arity != 0 && named is not SubstitutedNamedTypeSymbol;

    public static bool IsParameterized(TypeSymbol type)
        => type is SubstitutedNamedTypeSymbol named && !named.TypeArguments.IsEmpty && TypeFacts.UnderlyingValueType(type) is null;

    public static NamedTypeSymbol? GetDefinition(TypeSymbol type) => (type as NamedTypeSymbol)?.OriginalDefinition;

    public static bool HasPrimitiveArgument(TypeSymbol type) => IsParameterized(type) && ((NamedTypeSymbol)type).TypeArguments.Any(static a => !TypeFacts.IsReference(a));

    public static bool HasWildcard(TypeSymbol type) => IsParameterized(type) && ((NamedTypeSymbol)type).TypeArguments.Any(static a => a is WildcardTypeSymbol);

    ///<summary>Whether a type test can check everything that the type says, JLS 4.7</summary>
    public static bool IsReifiable(TypeSymbol type) => type switch
    {
        TypeParameterSymbol or CapturedTypeSymbol or IntersectionTypeSymbol => false,
        ArrayTypeSymbol array => IsReifiable(array.ElementType),
        _ => !IsParameterized(type) || !KnownTypes.IsErasedGeneric(((NamedTypeSymbol)type).OriginalDefinition) ||
            ((NamedTypeSymbol)type).TypeArguments.All(static a => !TypeFacts.IsReference(a) || a is WildcardTypeSymbol wildcard && wildcard.WildcardKind == WildcardKind.Unbounded),
    };

    ///<summary>Whether C# code can use the type as a type argument, which has to exist at run time</summary>
    public static bool HasRuntimeType(TypeSymbol type) => type switch
    {
        TypeParameterSymbol or CapturedTypeSymbol or IntersectionTypeSymbol or WildcardTypeSymbol => false,
        ArrayTypeSymbol array => HasRuntimeType(array.ElementType),
        NamedTypeSymbol named when IsParameterized(type) => KnownTypes.IsErasedGeneric(named.OriginalDefinition) || named.TypeArguments.All(HasRuntimeType),
        _ => true,
    };

    public ImmutableArray<TypeSymbol> GetUpperBounds(TypeSymbol type) => type switch
    {
        TypeParameterSymbol parameter => parameter.ConstraintTypes.IsEmpty ? [types.Object] : ImportSupertypes(parameter.ConstraintTypes),
        CapturedTypeSymbol captured => captured.UpperBounds,
        IntersectionTypeSymbol intersection => intersection.Types,
        WildcardTypeSymbol wildcard => [wildcard.WildcardKind == WildcardKind.Extends ? wildcard.Bound : types.Object],
        _ => [type],
    };

    ///<summary>Returns the bounds of a type parameter of a method, which can refer to the type arguments of the declaring type</summary>
    public ImmutableArray<TypeSymbol> GetUpperBounds(TypeParameterSymbol parameter, MethodSymbol method)
        => method.ContainingSymbol is SubstitutedNamedTypeSymbol container ? [.. GetUpperBounds(parameter).Select(b => Substitute(b, container.SubstitutionMap))] : GetUpperBounds(parameter);

    public static bool HasUpperBounds(TypeSymbol type) => type is TypeParameterSymbol or CapturedTypeSymbol or IntersectionTypeSymbol;

    ///<summary>Whether a primitive type can take the place of the type parameter, which gives it a type of its own at run time</summary>
    ///<remarks>Every other type parameter is erased to its bound like in Java</remarks>
    public bool IsSpecializable(TypeParameterSymbol parameter)
    {
        if (!_specializable.TryGetValue(parameter, out bool isSpecializable))
        {
            isSpecializable = parameter.ContainingSymbol is not MethodSymbol method || !method.IsConstructor;
            foreach (TypeSymbol bound in parameter.ConstraintTypes)
                isSpecializable &= bound is TypeParameterSymbol other ? IsSpecializable(other) : bound == types.Object || TypeFacts.IsInterface(bound) && IsImplementedByWrapper((NamedTypeSymbol)bound);

            _specializable.Add(parameter, isSpecializable);
        }

        return isSpecializable;
    }

    private bool IsImplementedByWrapper(NamedTypeSymbol @interface)
        => types.Wrappers.Any(w => AsSuper(w, @interface.OriginalDefinition) is not null);

    ///<summary>Whether the bounds of a type parameter allow a type argument, a primitive type counts as its wrapper</summary>
    public bool IsWithinBounds(TypeParameterSymbol parameter, TypeSymbol argument, ImmutableArray<TypeParameterSymbol> parameters, IReadOnlyList<TypeSymbol> arguments)
        => IsWithinBounds(parameter, ImportSupertypes(parameter.ConstraintTypes), argument, parameters, arguments);

    public bool IsWithinBounds(
        TypeParameterSymbol parameter, ImmutableArray<TypeSymbol> declaredBounds, TypeSymbol argument, ImmutableArray<TypeParameterSymbol> parameters, IReadOnlyList<TypeSymbol> arguments)
    {
        if (!TypeFacts.IsReference(argument) && !IsSpecializable(parameter))
            return false;

        TypeSymbol[] references = [.. arguments.Select(types.ToReference)];
        IEnumerable<TypeSymbol> bounds = declaredBounds.Select(b => Substitute(b, parameters, references));
        if (argument is WildcardTypeSymbol wildcard)
            return wildcard.WildcardKind == WildcardKind.Unbounded || bounds.All(b => types.Conversions.IsCastable(wildcard.Bound, b));

        TypeSymbol reference = types.ToReference(argument);
        return bounds.All(b => IsSubtype(reference, b) || IsUncheckedSubtype(reference, b));
    }

    // Supertypes

    public TypeSymbol? GetBaseType(TypeSymbol type)
    {
        if (TypeFacts.UnderlyingValueType(type) is not null)
            return types.Object;

        if (type.BaseType is not TypeSymbol baseType)
            return null;

        baseType = ImportSupertype(baseType);
        return IsRaw(type) ? Erase(baseType) : baseType;
    }

    public ImmutableArray<TypeSymbol> GetInterfaces(TypeSymbol type)
    {
        // The interfaces of source types appear while their declarations are bound
        if (GetDefinition(type) is SourceTypeSymbol)
            return IsRaw(type) ? [.. type.Interfaces.Select(Erase)] : type.Interfaces;
        if (_interfaces.TryGetValue(type, out ImmutableArray<TypeSymbol> interfaces))
            return interfaces;

        TypeSymbol implementing = TypeFacts.UnderlyingValueType(type) ?? type;
        interfaces = IsRaw(type) ? [.. ImportSupertypes(type.Interfaces).Select(Erase)] : ImportSupertypes(implementing.Interfaces);
        if (IsComparable(implementing))
            interfaces = interfaces.Add(Construct(types.Comparable, [type]));

        _interfaces.Add(type, interfaces);
        return interfaces;
    }

    // Java compares the values of a type to each other through Comparable, which lowering replaces by the interface of the system
    private static bool IsComparable(TypeSymbol type)
        => type.Interfaces.Any(IsSystemComparable) &&
            type.Interfaces.Any(i => i is SubstitutedNamedTypeSymbol generic && IsSystemComparable(generic.OriginalDefinition) && generic.TypeArguments is [TypeSymbol argument] && argument == type);

    private static bool IsSystemComparable(TypeSymbol type)
        => type.Name == "IComparable" && type.ContainingSymbol is NamespaceSymbol @namespace && TypeFacts.GetFullName(@namespace) == "System";

    ///<summary>Returns the supertype that a generic definition declares, or the type itself</summary>
    public TypeSymbol? AsSuper(TypeSymbol type, NamedTypeSymbol definition)
    {
        if (HasUpperBounds(type))
            return GetUpperBounds(type).Select(b => AsSuper(b, definition)).FirstOrDefault(static s => s is not null);

        for (TypeSymbol? current = type; current is not null; current = GetBaseType(current))
        {
            if (GetDefinition(current) == definition)
                return current;
            if (TypeFacts.IsInterface(definition) && GetInterfaces(current).Select(i => AsSuper(i, definition)).FirstOrDefault(static s => s is not null) is TypeSymbol found)
                return found;
        }

        return definition == types.Object && TypeFacts.IsReference(type) ? definition : null;
    }

    ///<summary>Returns a type with all its supertypes, classes come first</summary>
    public List<TypeSymbol> GetSupertypes(TypeSymbol type)
    {
        List<TypeSymbol> classes = [];
        List<TypeSymbol> interfaces = [];
        Add(type);
        if (!classes.Contains(types.Object))
            classes.Add(types.Object);

        return [.. classes, .. interfaces];

        void Add(TypeSymbol added)
        {
            if (HasUpperBounds(added))
            {
                foreach (TypeSymbol bound in GetUpperBounds(added))
                    Add(bound);

                return;
            }

            for (TypeSymbol? current = added; current is not null; current = GetBaseType(current))
            {
                List<TypeSymbol> list = TypeFacts.IsInterface(current) ? interfaces : classes;
                if (list.Contains(current))
                    return;

                list.Add(current);
                foreach (TypeSymbol @interface in GetInterfaces(current))
                    Add(@interface);
            }
        }
    }

    // Other modules

    ///<summary>Replaces the erased types of other Java modules, which C# code refers to, by their declarations</summary>
    ///<returns>An error type when C# code instantiates a Java type in a way that Java code never does</returns>
    public TypeSymbol Import(TypeSymbol type)
    {
        if (importedTypes.Count == 0)
            return type;
        if (type is ArrayTypeSymbol array)
        {
            TypeSymbol elementType = Import(array.ElementType);
            if (elementType == array.ElementType)
                return type;

            return TypeFacts.IsError(elementType) ? elementType : typeManager.GetArrayType(elementType, array.Rank, array.IsSZArray);
        }

        if (type is not NamedTypeSymbol named)
            return type;

        ImmutableArray<TypeSymbol> arguments = named is SubstitutedNamedTypeSymbol ? named.TypeArguments : [];
        if (importedTypes.TryGetValue(named.OriginalDefinition, out SourceTypeSymbol? definition))
        {
            if (arguments.Any(a => a != types.Object && !TypeFacts.IsPrimitive(a)))
                return BoundBadExpression.ErrorType;
            if (arguments.All(a => a == types.Object))
                return definition;

            var remaining = new Queue<TypeSymbol>(arguments);
            return Construct(definition, definition.TypeParameters.Select(p => IsSpecializable(p) && remaining.Dequeue() is TypeSymbol argument && argument != types.Object ? argument : UnboundedWildcard));
        }

        ImmutableArray<TypeSymbol> imported = [.. arguments.Select(Import)];
        if (imported.SequenceEqual(arguments))
            return type;

        return imported.FirstOrDefault(TypeFacts.IsError) ?? Construct(named.OriginalDefinition, imported);
    }

    ///<summary>Returns the declaration behind the definition of an erased type</summary>
    public NamedTypeSymbol ImportDefinition(NamedTypeSymbol definition) => importedTypes.TryGetValue(definition, out SourceTypeSymbol? type) ? type : definition;

    // A type that Java cannot express still has its place among the supertypes
    private TypeSymbol ImportSupertype(TypeSymbol type) => Import(type) is TypeSymbol imported && !TypeFacts.IsError(imported) ? imported : type;

    private ImmutableArray<TypeSymbol> ImportSupertypes(ImmutableArray<TypeSymbol> types) => importedTypes.Count == 0 ? types : [.. types.Select(ImportSupertype)];

    ///<summary>Returns a member from metadata with the declarations of the Java types in its signature</summary>
    public Symbol Import(Symbol member)
    {
        if (importedTypes.Count == 0 || member is not (FieldSymbol or MethodSymbol))
            return member;
        if (_importedMembers.TryGetValue(member, out Symbol? imported))
            return imported;

        imported = member;
        var container = (NamedTypeSymbol)member.ContainingSymbol!;
        if (member is FieldSymbol field && Import(field.Type) is TypeSymbol fieldType && fieldType != field.Type)
            imported = new RawFieldSymbol(field.OriginalDefinition, container, fieldType);
        else if (member is MethodSymbol method)
        {
            TypeSymbol returnType = Import(method.ReturnType);
            ImmutableArray<TypeSymbol> parameterTypes = [.. method.Parameters.Select(p => Import(p.Type))];
            if (returnType != method.ReturnType || !parameterTypes.SequenceEqual(method.Parameters.Select(static p => p.Type)))
                imported = new DerivedMethodSymbol(method, container, method.TypeParameters, returnType, parameterTypes);
        }

        _importedMembers.Add(member, imported);
        return imported;
    }

    // Subtypes

    ///<summary>Whether every value of the source type is one of the target type without any change of representation</summary>
    public bool IsSubtype(TypeSymbol source, TypeSymbol target)
    {
        if (source == target)
            return true;
        if (TypeFacts.IsNull(source))
            return TypeFacts.IsReference(target);
        if (!TypeFacts.IsReference(source) || !TypeFacts.IsReference(target) || _depth > MaxDepth)
            return false;
        if (target == types.Object)
            return true;

        _depth++;
        bool result = IsSubtypeCore(source, target);
        _depth--;
        return result;
    }

    private bool IsSubtypeCore(TypeSymbol source, TypeSymbol target)
    {
        if (target is CapturedTypeSymbol captured && captured.LowerBound is TypeSymbol lowerBound && IsSubtype(source, lowerBound))
            return true;
        if (target is IntersectionTypeSymbol intersection)
            return intersection.Types.All(t => IsSubtype(source, t));
        if (HasUpperBounds(source))
            return GetUpperBounds(source).Any(b => IsSubtype(b, target));
        if (source is ArrayTypeSymbol sourceArray && target is ArrayTypeSymbol targetArray)
        {
            return sourceArray.IsSZArray == targetArray.IsSZArray && sourceArray.Rank == targetArray.Rank &&
                TypeFacts.IsReference(sourceArray.ElementType) && IsSubtype(sourceArray.ElementType, targetArray.ElementType);
        }

        if (target is not NamedTypeSymbol namedTarget || AsSuper(Capture(source), namedTarget.OriginalDefinition) is not NamedTypeSymbol supertype)
            return false;
        if (IsRaw(target))
            return !HasPrimitiveArgument(supertype);
        if (supertype == target || !IsParameterized(target) || !IsParameterized(supertype))
            return supertype == target;

        // Whatever has a value type to compare with is compared through its wrapper
        bool isComparable = supertype.OriginalDefinition == types.Comparable;
        return supertype.TypeArguments.Zip(namedTarget.TypeArguments, (s, t) => isComparable ? IsContained(types.ToReference(s), types.ToReference(t)) : IsContained(s, t)).All(static c => c);
    }

    ///<summary>Whether one type argument stands for a part of what another one does, JLS 4.5.1</summary>
    private bool IsContained(TypeSymbol argument, TypeSymbol container)
    {
        if (argument == container)
            return true;
        if (container is not WildcardTypeSymbol target || !TypeFacts.IsReference(argument))
            return false;

        return target.WildcardKind switch
        {
            WildcardKind.Unbounded => true,
            WildcardKind.Extends => IsSubtype(argument, target.Bound),
            _ => IsSubtype(target.Bound, argument),
        };
    }

    ///<summary>Whether only the missing type arguments of a raw type are in the way of a conversion, JLS 5.1.9</summary>
    public bool IsUncheckedSubtype(TypeSymbol source, TypeSymbol target)
    {
        if (source is ArrayTypeSymbol sourceArray && target is ArrayTypeSymbol targetArray)
            return sourceArray.IsSZArray == targetArray.IsSZArray && IsUncheckedSubtype(sourceArray.ElementType, targetArray.ElementType);
        if (target is IntersectionTypeSymbol intersection)
            return intersection.Types.All(t => IsSubtype(source, t) || IsUncheckedSubtype(source, t));

        return IsParameterized(target) && !HasPrimitiveArgument(target) && AsSuper(source, ((NamedTypeSymbol)target).OriginalDefinition) is TypeSymbol supertype && IsRaw(supertype);
    }

    // Casts

    ///<summary>Whether no value can have both of two types because of their type arguments, JLS 4.5</summary>
    public bool HasDistinctArguments(NamedTypeSymbol first, NamedTypeSymbol second)
    {
        if (AsSuper(Capture(first), second.OriginalDefinition) is NamedTypeSymbol shared)
            return HaveDistinctArguments(shared, second);

        return AsSuper(Capture(second), first.OriginalDefinition) is NamedTypeSymbol other && HaveDistinctArguments(other, first);
    }

    private bool HaveDistinctArguments(NamedTypeSymbol first, NamedTypeSymbol second)
    {
        if (!IsParameterized(first) || !IsParameterized(second))
            return HasPrimitiveArgument(first) || HasPrimitiveArgument(second);

        return first.TypeArguments.Zip(second.TypeArguments, AreDistinct).Any(static d => d);
    }

    private bool AreDistinct(TypeSymbol first, TypeSymbol second)
    {
        if (first == second)
            return false;
        if (!TypeFacts.IsReference(first) || !TypeFacts.IsReference(second))
            return !(first is TypeParameterSymbol firstVariable && IsSpecializable(firstVariable) || second is TypeParameterSymbol secondVariable && IsSpecializable(secondVariable));
        if (!HasUpperBounds(first) && !HasUpperBounds(second) && first is not WildcardTypeSymbol && second is not WildcardTypeSymbol)
            return true;

        return !GetUpperBounds(first).All(f => GetUpperBounds(second).All(s => types.Conversions.IsCastable(f, s)));
    }

    ///<summary>Finds the type arguments that a subtype must have to belong to another type</summary>
    ///<returns>The raw type when the other type does not determine them, null when no arguments fit</returns>
    public TypeSymbol? InferSubtype(NamedTypeSymbol definition, TypeSymbol supertype)
    {
        if (definition.Arity == 0)
            return definition;

        foreach (TypeSymbol bound in HasUpperBounds(supertype) ? GetUpperBounds(supertype) : [supertype])
        {
            if (Capture(bound) is not NamedTypeSymbol target || !IsParameterized(target) || AsSuper(GetThisType(definition), target.OriginalDefinition) is not NamedTypeSymbol declared)
                continue;

            var inference = new TypeInference(types, this);
            return inference.InferEqual(definition.TypeParameters, declared, target) is ImmutableArray<TypeSymbol> arguments ? ProjectUpwards(Construct(definition, arguments)) : null;
        }

        return definition;
    }

    ///<summary>Whether a type test finds out everything that the static type of the value does not already tell</summary>
    public bool IsCheckedCast(TypeSymbol source, TypeSymbol target)
    {
        if (IsReifiable(target) || IsSubtype(source, target))
            return true;
        if (source is ArrayTypeSymbol sourceArray && target is ArrayTypeSymbol targetArray)
            return IsCheckedCast(sourceArray.ElementType, targetArray.ElementType);

        return target is NamedTypeSymbol named && InferSubtype(named.OriginalDefinition, source) is TypeSymbol inferred && IsParameterized(inferred) && IsSubtype(inferred, target);
    }

    // Conversions between forms

    ///<summary>Returns the type without its reference type arguments, JLS 4.6</summary>
    public TypeSymbol Erase(TypeSymbol type)
    {
        if (HasUpperBounds(type))
            return Erase(GetUpperBounds(type)[0]);
        if (type is ArrayTypeSymbol array)
            return typeManager.GetArrayType(Erase(array.ElementType), array.Rank, array.IsSZArray);
        if (!IsParameterized(type))
            return type;

        var named = (NamedTypeSymbol)type;
        if (!KnownTypes.IsErasedGeneric(named.OriginalDefinition))
            return Construct(named.OriginalDefinition, named.TypeArguments.Select(Erase));

        return HasPrimitiveArgument(type)
            ? Construct(named.OriginalDefinition, named.TypeArguments.Select(a => TypeFacts.IsReference(a) ? UnboundedWildcard : a))
            : named.OriginalDefinition;
    }

    ///<summary>Replaces the wildcards of a type by new types with their bounds, JLS 5.1.10</summary>
    public TypeSymbol Capture(TypeSymbol type)
    {
        if (!HasWildcard(type))
            return type;

        var named = (NamedTypeSymbol)type;
        ImmutableArray<TypeSymbol> arguments = [.. named.TypeArguments.Select(static a => a is WildcardTypeSymbol wildcard ? new CapturedTypeSymbol(wildcard) : a)];
        for (int i = 0; i < arguments.Length; i++)
        {
            if (arguments[i] is not CapturedTypeSymbol captured || named.TypeArguments[i] is not WildcardTypeSymbol wildcard)
                continue;

            List<TypeSymbol> bounds = [.. GetUpperBounds(named.TypeParameters[i]).Select(b => Substitute(b, named.TypeParameters, arguments))];
            if (wildcard.WildcardKind == WildcardKind.Extends)
            {
                bounds.RemoveAll(b => b == types.Object || b == wildcard.Bound || !MentionsCaptured(b) && IsSubtype(wildcard.Bound, b));
                bounds.Insert(!TypeFacts.IsInterface(wildcard.Bound) || bounds.TrueForAll(TypeFacts.IsInterface) ? 0 : bounds.Count, wildcard.Bound);
            }

            captured.UpperBounds = [.. bounds];
        }

        return Construct(named.OriginalDefinition, arguments);
    }

    private static bool MentionsCaptured(TypeSymbol type) => type switch
    {
        CapturedTypeSymbol => true,
        ArrayTypeSymbol array => MentionsCaptured(array.ElementType),
        WildcardTypeSymbol wildcard => MentionsCaptured(wildcard.Bound),
        NamedTypeSymbol named when IsParameterized(named) => named.TypeArguments.Any(MentionsCaptured),
        _ => false,
    };

    ///<summary>Returns the closest type that a declaration can have, JLS 4.10.5</summary>
    public TypeSymbol ProjectUpwards(TypeSymbol type) => ProjectUpwards(type, 0);

    private TypeSymbol ProjectUpwards(TypeSymbol type, int depth)
    {
        if (!MentionsCaptured(type))
            return type;
        if (depth > MaxLubDepth)
            return Erase(type);

        switch (type)
        {
            case CapturedTypeSymbol captured:
                return CreateIntersection([.. captured.UpperBounds.Select(b => ProjectUpwards(b, depth + 1))]);
            case ArrayTypeSymbol array:
                return typeManager.GetArrayType(ProjectUpwards(array.ElementType, depth), array.Rank, array.IsSZArray);
            default:
                var named = (NamedTypeSymbol)type;
                return Construct(named.OriginalDefinition, named.TypeArguments.Select(a => ProjectArgument(a, depth + 1)));
        }
    }

    private TypeSymbol ProjectArgument(TypeSymbol argument, int depth)
    {
        if (!MentionsCaptured(argument))
            return argument;
        if (argument is CapturedTypeSymbol captured && captured.Wildcard.WildcardKind != WildcardKind.Extends || depth > MaxLubDepth)
            return argument is CapturedTypeSymbol other && !MentionsCaptured(other.Wildcard.Bound) ? other.Wildcard : UnboundedWildcard;

        TypeSymbol bound = ProjectUpwards(argument is WildcardTypeSymbol wildcard ? wildcard.Bound : argument, depth);
        return bound == types.Object ? UnboundedWildcard : GetWildcard(WildcardKind.Extends, bound);
    }

    public TypeSymbol CreateIntersection(ImmutableArray<TypeSymbol> intersected)
    {
        ImmutableArray<TypeSymbol> minimal = [.. intersected.Distinct().Where(t => !intersected.Any(o => o != t && IsSubtype(o, t) && !(IsSubtype(t, o) && intersected.IndexOf(t) < intersected.IndexOf(o))))];
        return minimal.Length switch
        {
            0 => types.Object,
            1 => minimal[0],
            _ => new IntersectionTypeSymbol([.. minimal.OrderBy(static t => TypeFacts.IsInterface(t))]),
        };
    }

    // Least upper bounds

    ///<summary>Returns the smallest type that all the given reference types widen to, JLS 4.10.4</summary>
    public TypeSymbol GetLeastUpperBound(IEnumerable<TypeSymbol> candidates) => GetLeastUpperBound([.. candidates], 0);

    private TypeSymbol GetLeastUpperBound(List<TypeSymbol> candidates, int depth)
    {
        candidates.RemoveAll(TypeFacts.IsNull);
        if (candidates.Count == 0)
            return NullTypeSymbol.Instance;
        if (candidates.Find(c => candidates.TrueForAll(o => IsSubtype(o, c))) is TypeSymbol existing)
            return existing;
        if (candidates.TrueForAll(static c => c is ArrayTypeSymbol array && TypeFacts.IsReference(array.ElementType)))
            return typeManager.GetArrayType(GetLeastUpperBound([.. candidates.Select(static c => ((ArrayTypeSymbol)c).ElementType)], depth), 1);

        List<TypeSymbol> shared = GetSupertypes(candidates[0]).FindAll(s => s is NamedTypeSymbol named && candidates.TrueForAll(c => AsSuper(c, named.OriginalDefinition) is not null));
        List<TypeSymbol> minimal = shared.FindAll(s => !shared.Exists(o => o != s && AsSuper(o, ((NamedTypeSymbol)s).OriginalDefinition) is not null && GetDefinition(o) != GetDefinition(s)));
        ImmutableArray<TypeSymbol> merged = [.. minimal.Select(s => MergeSupertypes(candidates, (NamedTypeSymbol)s, depth)).OfType<TypeSymbol>()];
        return merged.Length switch
        {
            0 => types.Object,
            1 => merged[0],
            _ => new IntersectionTypeSymbol(merged),
        };
    }

    ///<returns>Null when a primitive type argument has no type in common with the others</returns>
    private TypeSymbol? MergeSupertypes(List<TypeSymbol> candidates, NamedTypeSymbol supertype, int depth)
    {
        if (!IsParameterized(supertype))
            return supertype;

        NamedTypeSymbol definition = supertype.OriginalDefinition;
        NamedTypeSymbol[] parameterizations = [.. candidates.Select(c => (NamedTypeSymbol)AsSuper(Capture(c), definition)!)];
        if (!KnownTypes.IsErasedGeneric(definition))
            return parameterizations.All(p => p == parameterizations[0]) ? supertype : null;
        if (parameterizations.Any(IsRaw))
            return parameterizations.Any(HasPrimitiveArgument) ? null : definition;

        var arguments = new List<TypeSymbol>();
        for (int i = 0; i < definition.Arity; i++)
        {
            TypeSymbol[] merged = [.. parameterizations.Select(p => p.TypeArguments[i]).Distinct()];
            if (merged.Length == 1)
                arguments.Add(merged[0]);
            else if (merged.Any(static a => !TypeFacts.IsReference(a)))
                return null;
            else if (depth >= MaxLubDepth || merged.Any(static a => a is WildcardTypeSymbol wildcard && wildcard.WildcardKind != WildcardKind.Extends))
                arguments.Add(UnboundedWildcard);
            else
            {
                TypeSymbol bound = GetLeastUpperBound([.. merged.Select(a => a is WildcardTypeSymbol wildcard ? wildcard.Bound : a)], depth + 1);
                arguments.Add(bound == types.Object ? UnboundedWildcard : GetWildcard(WildcardKind.Extends, bound));
            }
        }

        return Construct(definition, arguments);
    }
}
