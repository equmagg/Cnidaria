using System;
using System.Collections.Generic;

namespace Cnidaria.Cpp;

[Flags]
internal enum NameKinds : byte
{
    None = 0,
    Type = 1,
    Value = 2,
    Function = 4,
    Template = 8,
    Concept = 16,
    Namespace = 32,
}

internal enum NameMeaning : byte
{
    Unknown,
    Type,
    Value,

    // Looked up in a type that is known only once a template is instantiated
    Dependent,
}

internal sealed class NameEntry
{
    public NameKinds Kinds;

    /// <summary>Set for a member that was read ahead and is not declared yet</summary>
    public bool IsAhead;

    /// <summary>Names found after '::', null when the parser cannot tell them</summary>
    public NameScope? Members;

    public bool Has(NameKinds kinds) => (Kinds & kinds) != 0;

    // A name can be both when specializations of a template declare it differently
    public NameMeaning Meaning
        => (Has(NameKinds.Type), Has(NameKinds.Value | NameKinds.Function | NameKinds.Concept | NameKinds.Namespace)) switch
        {
            (true, false) => NameMeaning.Type,
            (false, true) => NameMeaning.Value,
            _ => NameMeaning.Unknown,
        };
}

///<summary>Holds the names one namespace, class, enumeration, parameter list or block declares</summary>
internal sealed class NameScope(NameTable table, NameScope? parent = null, string? className = null, bool isTemplateParameters = false)
{
    private readonly Dictionary<string, NameEntry> _entries = new(StringComparer.Ordinal);
    private List<NameScope>? _imports;
    private bool _isSearched;

    /// <summary>Gets the namespace or class around this one</summary>
    public NameScope? Parent { get; } = parent;
    public string? ClassName { get; } = className;
    public bool IsTemplateParameters { get; } = isTemplateParameters;

    /// <summary>Makes the names of a base class, inline namespace or using directive visible here</summary>
    public void Import(NameScope? scope)
    {
        if (scope is null || ReferenceEquals(scope, this))
            return;

        _imports ??= [];
        if (!_imports.Contains(scope))
            _imports.Add(scope);
    }

    public NameEntry? Find(string name)
    {
        if (_entries.TryGetValue(name, out NameEntry? entry) && (!entry.IsAhead || table.SeesAhead))
            return entry;

        // Using directives can form a cycle
        if (_imports is null || _isSearched)
            return null;

        _isSearched = true;
        foreach (NameScope scope in _imports)
        {
            entry = scope.Find(name);
            if (entry is not null)
                break;
        }

        _isSearched = false;
        return entry;
    }

    public NameEntry Declare(string name, NameKinds kinds, NameScope? members = null)
    {
        if (!_entries.TryGetValue(name, out NameEntry? entry))
            _entries.Add(name, entry = new NameEntry { IsAhead = table.IsReadingAhead });

        entry.IsAhead &= table.IsReadingAhead;
        entry.Kinds |= kinds;
        entry.Members ??= members;
        return entry;
    }
}

///<summary>Tracks which names are types and templates by lexical scope, as far as the grammar depends on it</summary>
internal sealed class NameTable
{
    private const NameKinds TypeTemplate = NameKinds.Type | NameKinds.Template;

    private readonly List<NameScope> _scopes = [];

    public NameTable()
    {
        Global = new NameScope(this);
        _scopes.Add(Global);

        foreach (string name in SyntaxFacts.BuiltinTypeNames)
            Global.Declare(name, NameKinds.Type);
        foreach (string name in SyntaxFacts.BuiltinTemplateNames)
            Global.Declare(name, TypeTemplate);
    }

    public NameScope Global { get; }

    /// <summary>Tells that members are only collected, for the bodies in their class to see</summary>
    public bool IsReadingAhead { get; set; }

    /// <summary>Tells whether names count that their class declares further down</summary>
    public bool SeesAhead { get; set; }

    public int Depth => _scopes.Count;

    /// <summary>Gets the scope a declaration adds its name to</summary>
    public NameScope Current
    {
        get
        {
            int index = _scopes.Count - 1;
            while (_scopes[index].IsTemplateParameters)
                index--;
            return _scopes[index];
        }
    }

    public void DeclareTemplateParameter(string name, NameKinds kinds)
        => _scopes[^1].Declare(name, kinds);

    // An unknown type in a template parameter list can turn out to be a concept, which makes the parameter a type
    public void DeclareParameter(string name, NameMeaning type)
        => _scopes[^1].Declare(name, _scopes[^1].IsTemplateParameters && type != NameMeaning.Type ? NameKinds.None : NameKinds.Value);

    public void Push(NameScope scope) => _scopes.Add(scope);

    /// <summary>Pushes a class or namespace named from outside along with the scopes around it</summary>
    public void Enter(NameScope scope)
    {
        if (_scopes.Contains(scope))
            return;

        if (scope.Parent is not null)
            Enter(scope.Parent);
        _scopes.Add(scope);
    }

    public void PopTo(int depth) => _scopes.RemoveRange(depth, _scopes.Count - depth);

    public NameEntry? Find(string name)
    {
        for (int i = _scopes.Count - 1; i >= 0; i--)
        {
            NameEntry? entry = _scopes[i].Find(name);
            if (entry is not null)
                return entry;
        }

        return C.RVVectorType.IsBuiltinName(name) ? Global.Declare(name, NameKinds.Type) : null;
    }
}
