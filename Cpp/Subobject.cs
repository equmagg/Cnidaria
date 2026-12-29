using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;

namespace Cnidaria.Cpp;

///<summary>Represents an object of a class or one of the base class subobjects inside of it, where every virtual base appears once</summary>
internal sealed class Subobject
{
    private Subobject(ClassSymbol @class, Subobject? owner, bool isVirtual, List<Subobject> virtualBases)
    {
        (Class, Owner, IsVirtual) = (@class, owner, isVirtual);
        if (isVirtual)
            virtualBases.Add(this);
        Bases = [.. @class.Bases.Select(@base => (@base.IsVirtual ? virtualBases.Find(item => ReferenceEquals(item.Class, @base.Type)) : null)
            ?? new Subobject(@base.Type, this, @base.IsVirtual, virtualBases))];
    }

    public ClassSymbol Class { get; }

    /// <summary>Gets the subobject this one is a direct base of, which for a virtual base is the first of them</summary>
    public Subobject? Owner { get; }
    public bool IsVirtual { get; }
    public ImmutableArray<Subobject> Bases { get; }

    /// <summary>Gets all virtual bases of a whole object, a derived class in front of its bases</summary>
    public ImmutableArray<Subobject> VirtualBases { get; private init; } = [];

    /// <summary>Gets the distance from the start of the whole object</summary>
    public long Offset { get; private set; }

    /// <summary>Gets the subobject this one is the primary base of, so that both have the same table pointer</summary>
    public Subobject? Sharer { get; private set; }

    /// <summary>Gets the virtual base or whole object this one has a fixed place in</summary>
    public Subobject Root => IsVirtual || Owner is null ? this : Owner.Root;

    /// <summary>Tells that the place in the whole object depends on what the object is a part of</summary>
    public bool IsBehindVirtual => Root.IsVirtual;

    /// <summary>Gets this subobject and all inside of it, each once and in front of its bases</summary>
    public IEnumerable<Subobject> All
        => Bases.Where(@base => ReferenceEquals(@base.Owner, this)).SelectMany(static @base => @base.All).Prepend(this);

    public static Subobject Create(ClassSymbol @class)
    {
        var virtualBases = new List<Subobject>();
        return new Subobject(@class, null, isVirtual: false, virtualBases) { VirtualBases = [.. virtualBases] };
    }

    /// <summary>Creates the object the constructor of a base class sees, whose virtual bases are where the whole object has them</summary>
    public Subobject CreateView(Subobject whole)
    {
        Subobject result = Create(Class);
        result.Place(Class.Layout!, Offset);
        foreach (Subobject @base in result.VirtualBases)
            @base.Place(@base.Class.Layout!, whole.GetVirtualBase(@base.Class).Offset);
        result.SharePointers(Class.Layout!, isPlaced: true);
        return result;
    }

    public Subobject GetVirtualBase(ClassSymbol @class) => VirtualBases.First(@base => ReferenceEquals(@base.Class, @class));

    /// <summary>Gives the subobject and all in its fixed part their offsets</summary>
    public void Place(ClassLayout layout, long offset)
    {
        Offset = offset;
        foreach (Subobject @base in Bases)
        {
            if (!@base.IsVirtual && @base.Class.Layout is ClassLayout baseLayout)
                @base.Place(baseLayout, offset + layout.GetBaseOffset(@base.Class));
        }
    }

    /// <summary>Finds out which subobjects share their table pointers, where only the first that claims a virtual base gets it</summary>
    public void SharePointers(ClassLayout layout, bool isPlaced)
    {
        foreach (Subobject item in All)
        {
            if (GetPrimaryBase(item, ReferenceEquals(item, this) ? layout : item.Class.Layout) is Subobject primary && (!primary.IsVirtual || !isPlaced || primary.Offset == item.Offset))
                primary.Sharer ??= item;
        }
    }

    /// <summary>Gets the primary base of a subobject, even if another one has claimed it</summary>
    public Subobject? GetPrimaryBase(Subobject item, ClassLayout? layout)
    {
        if (layout?.PrimaryBase is not ClassSymbol primary)
            return null;
        return layout.IsPrimaryVirtual ? GetVirtualBase(primary) : item.Bases.First(@base => ReferenceEquals(@base.Class, primary) && !@base.IsVirtual);
    }

    public bool Contains(Subobject other) => ReferenceEquals(this, other) || Bases.Any(@base => @base.Contains(other));

    /// <summary>Finds what overrides a virtual function of a subobject, or null when no override is the last one</summary>
    public (FunctionSymbol Function, Subobject Subobject)? FindOverrider(FunctionSymbol function, Subobject declaring)
    {
        var found = new List<(FunctionSymbol Function, Subobject Subobject)>();
        Visit(this);
        foreach ((FunctionSymbol Function, Subobject Subobject) item in found)
        {
            if (found.TrueForAll(other => item.Subobject.Contains(other.Subobject)))
                return item;
        }

        return null;

        void Visit(Subobject item)
        {
            if (!item.Contains(declaring))
                return;

            if (item.Class.VirtualFunctions.FirstOrDefault(candidate => candidate.Overrides(function)) is FunctionSymbol overrider)
            {
                found.Add((overrider, item));
                return;
            }

            foreach (Subobject @base in item.Bases)
                Visit(@base);
        }
    }
}
