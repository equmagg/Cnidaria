using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;

namespace Cnidaria.Cs
{
    /// <summary>Identifies predefined types recognized by the type system</summary>
    public enum SpecialType : byte
    {
        None,
        System_Object,
        System_Void,
        System_ValueType,
        System_Enum,
        System_Array,
        System_Boolean,
        System_Char,
        System_Int8,
        System_UInt8,
        System_Int16,
        System_UInt16,
        System_Int32,
        System_UInt32,
        System_Int64,
        System_UInt64,
        System_String,
        System_Single,
        System_Double,
        System_Decimal,
        System_IntPtr,
        System_UIntPtr,
        System_Exception,
    }
    /// <summary>Identifies the semantic category of a conversion</summary>
    public enum ConversionKind : byte
    {
        None,
        Identity,
        ImplicitNumeric,
        ImplicitConstant,
        ExplicitNumeric,
        ImplicitReference,
        ExplicitReference,
        Boxing,
        Unboxing,
        UserDefined,
        NullLiteral,
        ImplicitTuple,
        ExplicitTuple,
        ImplicitNullable,
        ExplicitNullable,
        ImplicitStackAlloc,
        ImplicitInlineArray,
    }
    /// <summary>Identifies the declaration form or semantic category of a type</summary>
    public enum TypeKind : byte { Class, Struct, Interface, Enum, Delegate, Error, Dynamic, Unknown, FunctionPointer }

    /// <summary>Identifies the semantic category of a symbol</summary>
    public enum SymbolKind : byte
    {
        Assembly, Module,
        Namespace,
        NamedType, TypeParameter,
        Method, Property, Field, Event,
        Parameter, Local, Label,
        Alias,
        ArrayType,
        PointerType,
        ByRefType,
        FunctionPointerType,
        Error
    }
    /// <summary>Identifies the operation performed by a bound binary expression</summary>
    internal enum BoundBinaryOperatorKind : byte
    {
        StringConcatenation,
        Add,
        Subtract,
        Multiply,
        Divide,
        Modulo,

        BitwiseAnd,
        BitwiseOr,
        ExclusiveOr,

        LogicalAnd,
        LogicalOr,

        Equals,
        NotEquals,
        LessThan,
        LessThanOrEqual,
        GreaterThan,
        GreaterThanOrEqual,

        LeftShift,
        RightShift,
        UnsignedRightShift,
    }
    /// <summary>Identifies the operation performed by a bound unary expression</summary>
    internal enum BoundUnaryOperatorKind : byte
    {
        UnaryPlus,
        UnaryMinus,
        LogicalNot,
        BitwiseNot,
    }
    /// <summary>Explains why symbol resolution did not select a unique usable symbol</summary>
    public enum CandidateReason : byte
    {
        None,
        NotAValue,
        NotInvocable,
        OverloadResolutionFailure,
        Inaccessible,
        Ambiguous,

    }
    /// <summary>Describes a classified conversion and optional user-defined operator</summary>
    /// <remarks>A default value represents no conversion</remarks>
    public readonly struct Conversion
    {
        public readonly ConversionKind Kind;
        public readonly MethodSymbol? UserDefinedMethod;
        public readonly bool UserDefinedIsImplicit;
        public bool Exists => Kind != ConversionKind.None;
        public bool IsImplicit =>
            Kind is ConversionKind.Identity
            or ConversionKind.ImplicitNumeric
            or ConversionKind.ImplicitConstant
            or ConversionKind.ImplicitReference
            or ConversionKind.Boxing
            or ConversionKind.ImplicitTuple
            or ConversionKind.ImplicitNullable
            or ConversionKind.ImplicitStackAlloc
            or ConversionKind.ImplicitInlineArray
            or ConversionKind.NullLiteral
            || (Kind == ConversionKind.UserDefined && UserDefinedIsImplicit);

        public Conversion(ConversionKind kind)
        {
            Kind = kind;
            UserDefinedMethod = null;
            UserDefinedIsImplicit = false;
        }
        public Conversion(ConversionKind kind, MethodSymbol userDefinedMethod, bool isImplicit)
        {
            Kind = kind;
            UserDefinedMethod = userDefinedMethod;
            UserDefinedIsImplicit = isImplicit;
        }
    }
    /// <summary>Identifies a source span within a syntax tree</summary>
    public readonly struct Location
    {
        public readonly SyntaxTree SyntaxTree;
        public readonly TextSpan Span;

        public Location(SyntaxTree syntaxTree, TextSpan span)
        {
            SyntaxTree = syntaxTree ?? throw new ArgumentNullException(nameof(syntaxTree));
            Span = span;
        }
        public override string ToString() => $"{Span}";
        public string ToString(string sorce) => Span.ToString(sorce);
    }
    /// <summary>Represents one diagnostic associated with a source location</summary>
    public readonly struct Diagnostic : IDiagnostic
    {
        public readonly string Id;
        public readonly DiagnosticSeverity Severity { get; }
        public readonly string Message { get; }
        public readonly Location Location;
        public readonly TextSpan Position => Location.Span;

        public Diagnostic(string id, DiagnosticSeverity severity, string message, Location location)
        {
            Id = id;
            Severity = severity;
            Message = message;
            Location = location;
        }
        public override string ToString() => $"{Id} {Severity}: {Message} {(Location.Span == default(TextSpan) ? "" : $"[{Location}])")}";
        public string GetMessage() => this.ToString();
        public string GetMessage(string souce)
            => $"{Id} {Severity}: {Message} {(Location.Span == default(TextSpan) ? "" : $"[{Location.ToString(souce)}])")}";
        public DiagnosticSeverity GetSeverity() => this.Severity;

    }
    /// <summary>Stores a value while distinguishing absence from the default value</summary>
    /// <remarks>A default instance represents absence</remarks>
    public readonly struct Optional<T>
    {
        public readonly bool HasValue;
        public readonly T Value;

        public Optional(T value)
        {
            HasValue = true;
            Value = value;
        }

        public static Optional<T> None => default;
    }
    /// <summary>Accumulates diagnostics before producing an immutable result</summary>
    public sealed class DiagnosticBag
    {
        private readonly List<Diagnostic> _items = new();
        public void Add(Diagnostic d)
        {
            if (d.Severity != DiagnosticSeverity.Warning || !IsDisabled(d))
                _items.Add(d);
        }

        // NoWarn holds for the whole tree, otherwise the last directive before the warning that names it decides
        private static bool IsDisabled(Diagnostic warning)
        {
            if (warning.Location.SyntaxTree is not SyntaxTree tree)
                return false;

            string? csharpId = CSharpWarningId(warning.Id);
            if (csharpId is not null && tree.NoWarn.Contains(csharpId))
                return true;

            bool disabled = false;
            foreach (PragmaWarningDirective directive in tree.Root.PragmaWarnings)
            {
                if (directive.Position > warning.Location.Span.Start)
                    break;
                if (directive.Ids.IsEmpty || directive.Ids.Contains(warning.Id) || (csharpId is not null && directive.Ids.Contains(csharpId)))
                    disabled = directive.IsDisable;
            }

            return disabled;
        }

        private static string? CSharpWarningId(string id) => id switch
        {
            "CN_PTRTYPE001" or "CN_ADDR002" => "CS8500",
            "CN_EXTERN000" => "CS0626",
            "CN_FIELD9258" => "CS9258",
            "CN_FNPTR_CMP001" => "CS8909",
            "CN_FNPTR_CALL005" => "CS9191",
            "CN_FNPTR_CALL006" => "CS9192",
            "CN_GENCONSTR_NOTNULL" => "CS8714",
            _ => null,
        };
        public void AddRange(DiagnosticBag other) => _items.AddRange(other._items);
        public ImmutableArray<Diagnostic> ToImmutable() => _items.ToImmutableArray();
        public bool IsEmpty => _items.Count == 0;
    }
    /// <summary>Pairs a parsed compilation unit with its source path</summary>
    public sealed class SyntaxTree
    {
        public CompilationUnitSyntax Root { get; }
        public string FilePath { get; }
        public string Text { get; }
        internal ImmutableArray<string> NoWarn { get; set; } = ImmutableArray<string>.Empty;

        public SyntaxTree(CompilationUnitSyntax root, string filePath, string text)
        {
            Root = root ?? throw new ArgumentNullException(nameof(root));
            FilePath = filePath ?? "";
            Text = text ?? throw new ArgumentNullException(nameof(text));
        }
    }
    /// <summary>Interns and constructs type symbols for one compilation context</summary>
    public sealed class TypeManager
    {
        /// <summary>Provides identity-based interning keys for function pointer types</summary>
        private readonly struct FunctionPointerTypeKey : IEquatable<FunctionPointerTypeKey>
        {
            public readonly FunctionPointerCallingConvention CallingConvention;
            public readonly TypeSymbol ReturnType;
            public readonly FunctionPointerRefKind ReturnRefKind;
            public readonly ImmutableArray<FunctionPointerParameter> Parameters;

            public FunctionPointerTypeKey(
                FunctionPointerCallingConvention callingConvention,
                TypeSymbol returnType,
                FunctionPointerRefKind returnRefKind,
                ImmutableArray<FunctionPointerParameter> parameters)
            {
                CallingConvention = callingConvention;
                ReturnType = returnType;
                ReturnRefKind = returnRefKind;
                Parameters = parameters.IsDefault ? ImmutableArray<FunctionPointerParameter>.Empty : parameters;
            }

            public bool Equals(FunctionPointerTypeKey other)
            {
                if (CallingConvention != other.CallingConvention ||
                    ReturnRefKind != other.ReturnRefKind ||
                    !ReferenceEquals(ReturnType, other.ReturnType) ||
                    Parameters.Length != other.Parameters.Length)
                    return false;

                for (int i = 0; i < Parameters.Length; i++)
                {
                    if (Parameters[i].RefKind != other.Parameters[i].RefKind ||
                        !ReferenceEquals(Parameters[i].Type, other.Parameters[i].Type))
                        return false;
                }

                return true;
            }

            public override bool Equals(object? obj) => obj is FunctionPointerTypeKey other && Equals(other);

            public override int GetHashCode()
            {
                unchecked
                {
                    int hash = (int)CallingConvention;
                    hash = (hash * 31) + (int)ReturnRefKind;
                    hash = (hash * 31) + System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(ReturnType);
                    for (int i = 0; i < Parameters.Length; i++)
                    {
                        hash = (hash * 31) + (int)Parameters[i].RefKind;
                        hash = (hash * 31) + System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(Parameters[i].Type);
                    }
                    return hash;
                }
            }
        }
        /// <summary>Provides identity-based interning keys for tuple types</summary>
        private readonly struct TupleTypeKey : IEquatable<TupleTypeKey>
        {
            public readonly ImmutableArray<TypeSymbol> Types;
            public readonly ImmutableArray<string?> Names;

            public TupleTypeKey(ImmutableArray<TypeSymbol> types, ImmutableArray<string?> names)
            {
                Types = types;
                Names = names;
            }

            public bool Equals(TupleTypeKey other)
            {
                if (Types.Length != other.Types.Length)
                    return false;
                if (Names.Length != other.Names.Length)
                    return false;

                for (int i = 0; i < Types.Length; i++)
                    if (!ReferenceEquals(Types[i], other.Types[i]))
                        return false;

                for (int i = 0; i < Names.Length; i++)
                    if (Names[i] != other.Names[i])
                        return false;

                return true;
            }

            public override bool Equals(object? obj)
                => obj is TupleTypeKey other && Equals(other);

            public override int GetHashCode()
            {
                unchecked
                {
                    int h = 17;
                    for (int i = 0; i < Types.Length; i++)
                        h = (h * 31) + System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(Types[i]);
                    for (int i = 0; i < Names.Length; i++)
                        h = (h * 31) + (Names[i] is null ? 0 : StringComparer.Ordinal.GetHashCode(Names[i]!));
                    return h;
                }
            }
        }
        /// <summary>Provides identity-based interning keys for substituted named types</summary>
        private readonly struct SubstitutedNamedTypeKey : IEquatable<SubstitutedNamedTypeKey>
        {
            public readonly NamedTypeSymbol Definition;
            public readonly NamedTypeSymbol? Containing;
            public readonly ImmutableArray<TypeSymbol> Args;

            public SubstitutedNamedTypeKey(NamedTypeSymbol def, NamedTypeSymbol? containing, ImmutableArray<TypeSymbol> args)
            {
                Definition = def;
                Containing = containing;
                Args = args.IsDefault ? ImmutableArray<TypeSymbol>.Empty : args;
            }
            public bool Equals(SubstitutedNamedTypeKey other)
            {
                if (!ReferenceEquals(Definition, other.Definition))
                    return false;
                if (!ReferenceEquals(Containing, other.Containing))
                    return false;
                if (Args.Length != other.Args.Length)
                    return false;

                for (int i = 0; i < Args.Length; i++)
                    if (!ReferenceEquals(Args[i], other.Args[i]))
                        return false;

                return true;
            }
            public override bool Equals(object? obj) => obj is SubstitutedNamedTypeKey o && Equals(o);
            public override int GetHashCode()
            {
                unchecked
                {
                    int h = 17;
                    h = (h * 31) + System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(Definition);
                    h = (h * 31) + (Containing is null ? 0 : System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(Containing));
                    for (int i = 0; i < Args.Length; i++)
                        h = (h * 31) + System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(Args[i]);
                    return h;
                }
            }
        }
        private readonly NamedTypeSymbol[] _specialTypes;
        private readonly Dictionary<(TypeSymbol elem, int rank, bool isSZArray), ArrayTypeSymbol> _arrayTypes = new();
        private readonly Dictionary<TypeSymbol, PointerTypeSymbol> _pointerTypes = new();
        private readonly Dictionary<FunctionPointerTypeKey, FunctionPointerTypeSymbol> _functionPointerTypes = new();
        private readonly Dictionary<TupleTypeKey, TupleTypeSymbol> _tupleTypes = new();
        private readonly Dictionary<TypeSymbol, ByRefTypeSymbol> _byRefTypes = new();
        private readonly Dictionary<SubstitutedNamedTypeKey, SubstitutedNamedTypeSymbol> _namedTypeInstantiations = new();
        private readonly NamedTypeSymbol?[] _valueTupleDefinitions = new NamedTypeSymbol?[TupleTypeSymbol.RestIndex + 2];
        private readonly bool _hasTupleElementNames;
        private NamespaceSymbol _globalNamespace;
        private NamedTypeSymbol? _arrayIEnumerable;
        private NamedTypeSymbol? _arrayICollection;
        private NamedTypeSymbol? _arrayIList;
        private NamedTypeSymbol? _arrayGenericIEnumerableDef;
        private NamedTypeSymbol? _arrayGenericICollectionDef;
        private NamedTypeSymbol? _arrayGenericIReadOnlyCollectionDef;
        private NamedTypeSymbol? _arrayGenericIReadOnlyListDef;
        private NamedTypeSymbol? _arrayGenericIListDef;

        private bool _arrayInterfacesBound;
        public NamespaceSymbol CoreGlobalNamespace { get; }

        public TypeManager(ICoreLibraryProvider? provider = null, bool hasTupleElementNames = true)
        {
            _hasTupleElementNames = hasTupleElementNames;
            CoreGlobalNamespace = BuildCoreLibrary(out _specialTypes);
            _globalNamespace = CoreGlobalNamespace;
            var builder = new CoreLibraryBuilder(this, (SyntheticNamespaceSymbol)CoreGlobalNamespace);
            provider?.Populate(builder);
        }
        internal NamedTypeSymbol SubstituteNamedType(NamedTypeSymbol originalDefinition, NamedTypeSymbol containingType)
            => GetOrCreateNamedType(originalDefinition, containingType, ImmutableArray<TypeSymbol>.Empty);
        internal NamedTypeSymbol ConstructNamedType(
            NamedTypeSymbol definition,
            NamedTypeSymbol? containingTypeOpt,
            ImmutableArray<TypeSymbol> typeArguments)
        {
            if (typeArguments.IsDefault)
                typeArguments = ImmutableArray<TypeSymbol>.Empty;

            if (definition is SubstitutedNamedTypeSymbol snt)
                definition = snt.OriginalDefinition;

            return GetOrCreateNamedType(definition, containingTypeOpt, typeArguments);
        }
        internal NamedTypeSymbol ConstructNamedType(NamedTypeSymbol type, ImmutableArray<TypeSymbol> typeArguments)
        {
            if (typeArguments.IsDefault)
                typeArguments = ImmutableArray<TypeSymbol>.Empty;

            if (type is SubstitutedNamedTypeSymbol snt)
                return GetOrCreateNamedType(snt.OriginalDefinition, snt.ContainingTypeOpt, typeArguments);

            return GetOrCreateNamedType(type, containingTypeOpt: null, typeArguments);
        }
        private NamedTypeSymbol GetOrCreateNamedType(
            NamedTypeSymbol definition, NamedTypeSymbol? containingTypeOpt, ImmutableArray<TypeSymbol> typeArguments)
        {
            // The declared container substitutes nothing, the same type must not get a second instance through it
            if (ReferenceEquals(containingTypeOpt, definition.ContainingSymbol))
                containingTypeOpt = null;

            if (containingTypeOpt is null && typeArguments.IsDefaultOrEmpty)
                return definition;

            if (!typeArguments.IsDefaultOrEmpty && typeArguments.Length != definition.Arity)
                throw new ArgumentException("Type argument count must match arity.");

            var key = new SubstitutedNamedTypeKey(definition, containingTypeOpt, typeArguments);
            if (_namedTypeInstantiations.TryGetValue(key, out var existing))
                return existing;

            ImmutableArray<TypeSymbol> elementTypes = IsValueTupleDefinition(definition) ? TupleTypeSymbol.GetElementTypes(typeArguments) : default;
            SubstitutedNamedTypeSymbol created;
            if (!elementTypes.IsDefault)
            {
                created = GetTupleType(elementTypes, default);
            }
            else
            {
                var map = containingTypeOpt is SubstitutedNamedTypeSymbol parent
                    ? parent.SubstitutionMap
                    : ImmutableDictionary<TypeParameterSymbol, TypeSymbol>.Empty;
                created = new SubstitutedNamedTypeSymbol(
                    this, definition, containingTypeOpt, typeArguments, AddTypeArguments(map, definition, typeArguments));
            }

            _namedTypeInstantiations[key] = created;
            return created;
        }
        private static ImmutableDictionary<TypeParameterSymbol, TypeSymbol> AddTypeArguments(
            ImmutableDictionary<TypeParameterSymbol, TypeSymbol> map, NamedTypeSymbol definition, ImmutableArray<TypeSymbol> typeArguments)
        {
            if (typeArguments.IsDefaultOrEmpty)
                return map;

            var b = map.ToBuilder();
            var tps = definition.TypeParameters;
            for (int i = 0; i < tps.Length; i++)
                b[tps[i]] = typeArguments[i];
            return b.ToImmutable();
        }
        private NamedTypeSymbol? FindValueTupleDefinition(int arity)
        {
            if (_valueTupleDefinitions[arity] is NamedTypeSymbol known)
                return known;

            NamespaceSymbol? system = FindNamespace(_globalNamespace, "System");
            return _valueTupleDefinitions[arity] = system?.GetTypeMembers("ValueTuple", arity).FirstOrDefault();
        }
        private bool IsValueTupleDefinition(NamedTypeSymbol type)
            => type.Name == "ValueTuple" && type.Arity > 0 && type.Arity < _valueTupleDefinitions.Length &&
               ReferenceEquals(type, FindValueTupleDefinition(type.Arity));
        public NamedTypeSymbol GetSpecialType(SpecialType st)
        {
            var i = (int)st;
            if ((uint)i >= (uint)_specialTypes.Length || _specialTypes[i] is null)
                return new ErrorTypeSymbol(st.ToString(), containing: null, ImmutableArray<Location>.Empty);

            return _specialTypes[i];
        }
        public ByRefTypeSymbol GetByRefType(TypeSymbol elementType)
        {
            if (!_byRefTypes.TryGetValue(elementType, out var br))
                _byRefTypes[elementType] = br = new ByRefTypeSymbol(elementType);
            return br;
        }
        public PointerTypeSymbol GetPointerType(TypeSymbol pointedAtType)
        {
            if (!_pointerTypes.TryGetValue(pointedAtType, out var pt))
                _pointerTypes[pointedAtType] = pt = new PointerTypeSymbol(pointedAtType);
            return pt;
        }
        public FunctionPointerTypeSymbol GetFunctionPointerType(
            FunctionPointerCallingConvention callingConvention,
            TypeSymbol returnType,
            FunctionPointerRefKind returnRefKind,
            ImmutableArray<FunctionPointerParameter> parameters)
        {
            var key = new FunctionPointerTypeKey(callingConvention, returnType, returnRefKind, parameters);
            if (!_functionPointerTypes.TryGetValue(key, out var type))
                _functionPointerTypes[key] = type = new FunctionPointerTypeSymbol(callingConvention, returnType, returnRefKind, parameters);
            return type;
        }
        public TupleTypeSymbol GetTupleType(ImmutableArray<TypeSymbol> elementTypes, ImmutableArray<string?> elementNames)
        {
            if (!_hasTupleElementNames || elementNames.IsDefault || elementNames.Length != elementTypes.Length)
                elementNames = ImmutableArray.CreateRange(elementTypes, _ => (string?)null);

            var key = new TupleTypeKey(elementTypes, elementNames);
            if (!_tupleTypes.TryGetValue(key, out var tt))
            {
                const int restIndex = TupleTypeSymbol.RestIndex;
                ImmutableArray<TypeSymbol> typeArguments = elementTypes.Length <= restIndex
                    ? elementTypes
                    : elementTypes[..restIndex].Add(GetTupleType(elementTypes[restIndex..], default));
                NamedTypeSymbol definition = FindValueTupleDefinition(typeArguments.Length)
                    ?? throw new InvalidOperationException($"Tuples require 'System.ValueTuple' with arity {typeArguments.Length}.");
                var map = AddTypeArguments(ImmutableDictionary<TypeParameterSymbol, TypeSymbol>.Empty, definition, typeArguments);
                _tupleTypes[key] = tt = new TupleTypeSymbol(this, definition, typeArguments, map, elementTypes, elementNames);
            }
            return tt;
        }
        public ArrayTypeSymbol GetArrayType(TypeSymbol elementType, int rank)
            => GetArrayType(elementType, rank, isSZArray: rank == 1);
        public ArrayTypeSymbol GetArrayType(TypeSymbol elementType, int rank, bool isSZArray)
        {
            if (rank <= 0)
                rank = 1;
            if (isSZArray && rank != 1)
                throw new ArgumentException("SZ array rank must be one.", nameof(rank));

            if (!_arrayTypes.TryGetValue((elementType, rank, isSZArray), out var at))
            {
                var arrayBase = GetSpecialType(SpecialType.System_Array);
                var ifaces = _arrayInterfacesBound
                    ? BuildArrayInterfaces(elementType, rank, isSZArray)
                    : ImmutableArray<TypeSymbol>.Empty;

                _arrayTypes[(elementType, rank, isSZArray)] = at =
                    new ArrayTypeSymbol(elementType, rank, isSZArray, arrayBase, ifaces);
            }

            return at;
        }
        private static NamespaceSymbol BuildCoreLibrary(out NamedTypeSymbol[] specialTypes)
        {
            specialTypes = new NamedTypeSymbol[(int)SpecialType.System_Exception + 1];

            var global = new SyntheticNamespaceSymbol("", containing: null, isGlobal: true);
            var system = global.GetOrAddNamespace("System");

            var objectType = new SpecialNamedTypeSymbol(
                "Object", system, TypeKind.Class,
                SpecialType.System_Object, isRef: true, isVal: false, baseType: null);
            specialTypes[(int)objectType.SpecialType] = objectType;
            system.AddType(objectType);

            var valueType = new SpecialNamedTypeSymbol(
                "ValueType", system, TypeKind.Class,
                SpecialType.System_ValueType, isRef: true, isVal: false, baseType: objectType);
            specialTypes[(int)valueType.SpecialType] = valueType;
            system.AddType(valueType);

            var enumType = new SpecialNamedTypeSymbol(
                "Enum", system, TypeKind.Class,
                SpecialType.System_Enum, isRef: true, isVal: false, baseType: valueType);
            specialTypes[(int)enumType.SpecialType] = enumType;
            system.AddType(enumType);

            var arrayType = new SpecialNamedTypeSymbol(
                "Array", system, TypeKind.Class,
                SpecialType.System_Array, isRef: true, isVal: false, baseType: objectType);
            specialTypes[(int)arrayType.SpecialType] = arrayType;
            system.AddType(arrayType);

            var voidType = new SpecialNamedTypeSymbol(
                "Void", system, TypeKind.Struct,
                SpecialType.System_Void, isRef: false, isVal: false, baseType: null);
            specialTypes[(int)voidType.SpecialType] = voidType;
            system.AddType(voidType);

            var stringType = new SpecialNamedTypeSymbol(
                "String", system, TypeKind.Class,
                SpecialType.System_String, isRef: true, isVal: false, baseType: objectType);
            specialTypes[(int)stringType.SpecialType] = stringType;
            system.AddType(stringType);

            var boolType = new SpecialNamedTypeSymbol(
                "Boolean", system, TypeKind.Struct,
                SpecialType.System_Boolean, isRef: false, isVal: true, baseType: valueType);
            specialTypes[(int)boolType.SpecialType] = boolType;
            system.AddType(boolType);

            var charType = new SpecialNamedTypeSymbol(
                "Char", system, TypeKind.Struct,
                SpecialType.System_Char, isRef: false, isVal: true, baseType: valueType);
            specialTypes[(int)charType.SpecialType] = charType;
            system.AddType(charType);

            var sbyteType = new SpecialNamedTypeSymbol(
                "SByte", system, TypeKind.Struct,
                SpecialType.System_Int8, isRef: false, isVal: true, baseType: valueType);
            specialTypes[(int)sbyteType.SpecialType] = sbyteType;
            system.AddType(sbyteType);

            var shortType = new SpecialNamedTypeSymbol(
                "Int16", system, TypeKind.Struct,
                SpecialType.System_Int16, isRef: false, isVal: true, baseType: valueType);
            specialTypes[(int)shortType.SpecialType] = shortType;
            system.AddType(shortType);

            var intType = new SpecialNamedTypeSymbol(
                "Int32", system, TypeKind.Struct,
                SpecialType.System_Int32, isRef: false, isVal: true, baseType: valueType);
            specialTypes[(int)intType.SpecialType] = intType;
            system.AddType(intType);

            var longType = new SpecialNamedTypeSymbol(
                "Int64", system, TypeKind.Struct,
                SpecialType.System_Int64, isRef: false, isVal: true, baseType: valueType);
            specialTypes[(int)longType.SpecialType] = longType;
            system.AddType(longType);

            var byteType = new SpecialNamedTypeSymbol(
                "Byte", system, TypeKind.Struct,
                SpecialType.System_UInt8, isRef: false, isVal: true, baseType: valueType);
            specialTypes[(int)byteType.SpecialType] = byteType;
            system.AddType(byteType);

            var ushortType = new SpecialNamedTypeSymbol(
                "UInt16", system, TypeKind.Struct,
                SpecialType.System_UInt16, isRef: false, isVal: true, baseType: valueType);
            specialTypes[(int)ushortType.SpecialType] = ushortType;
            system.AddType(ushortType);

            var uintType = new SpecialNamedTypeSymbol(
                "UInt32", system, TypeKind.Struct,
                SpecialType.System_UInt32, isRef: false, isVal: true, baseType: valueType);
            specialTypes[(int)uintType.SpecialType] = uintType;
            system.AddType(uintType);

            var ulongType = new SpecialNamedTypeSymbol(
                "UInt64", system, TypeKind.Struct,
                SpecialType.System_UInt64, isRef: false, isVal: true, baseType: valueType);
            specialTypes[(int)ulongType.SpecialType] = ulongType;
            system.AddType(ulongType);

            var floatType = new SpecialNamedTypeSymbol(
                "Single", system, TypeKind.Struct,
                SpecialType.System_Single, isRef: false, isVal: true, baseType: valueType);
            specialTypes[(int)floatType.SpecialType] = floatType;
            system.AddType(floatType);

            var doubleType = new SpecialNamedTypeSymbol(
                "Double", system, TypeKind.Struct,
                SpecialType.System_Double, isRef: false, isVal: true, baseType: valueType);
            specialTypes[(int)doubleType.SpecialType] = doubleType;
            system.AddType(doubleType);

            var decimalType = new SpecialNamedTypeSymbol(
                "Decimal", system, TypeKind.Struct,
                SpecialType.System_Decimal, isRef: false, isVal: true, baseType: valueType);
            specialTypes[(int)decimalType.SpecialType] = decimalType;
            system.AddType(decimalType);

            var intPtrType = new SpecialNamedTypeSymbol(
                "IntPtr", system, TypeKind.Struct,
                SpecialType.System_IntPtr, isRef: false, isVal: true, baseType: valueType);
            specialTypes[(int)intPtrType.SpecialType] = intPtrType;
            system.AddType(intPtrType);

            var uintPtrType = new SpecialNamedTypeSymbol(
                "UIntPtr", system, TypeKind.Struct,
                SpecialType.System_UIntPtr, isRef: false, isVal: true, baseType: valueType);
            specialTypes[(int)uintPtrType.SpecialType] = uintPtrType;
            system.AddType(uintPtrType);

            var exceptionType = new SpecialNamedTypeSymbol(
                "Exception", system, TypeKind.Class,
                SpecialType.System_Exception, isRef: true, isVal: false, baseType: objectType);
            specialTypes[(int)exceptionType.SpecialType] = exceptionType;
            system.AddType(exceptionType);

            return global;
        }
        internal void BindWellKnownArrayInterfaces(NamespaceSymbol globalNamespace)
        {
            _globalNamespace = globalNamespace;
            _arrayIEnumerable = FindType(globalNamespace, "System.Collections", "IEnumerable", 0);
            _arrayICollection = FindType(globalNamespace, "System.Collections", "ICollection", 0);
            _arrayIList = FindType(globalNamespace, "System.Collections", "IList", 0);

            _arrayGenericIEnumerableDef = FindType(globalNamespace, "System.Collections.Generic", "IEnumerable", 1);
            _arrayGenericICollectionDef = FindType(globalNamespace, "System.Collections.Generic", "ICollection", 1);
            _arrayGenericIReadOnlyCollectionDef = FindType(globalNamespace, "System.Collections.Generic", "IReadOnlyCollection", 1);
            _arrayGenericIReadOnlyListDef = FindType(globalNamespace, "System.Collections.Generic", "IReadOnlyList", 1);
            _arrayGenericIListDef = FindType(globalNamespace, "System.Collections.Generic", "IList", 1);

            _arrayInterfacesBound = true;

            foreach (var arr in _arrayTypes.Values)
                arr.SetInterfaces(BuildArrayInterfaces(arr.ElementType, arr.Rank, arr.IsSZArray));
        }
        private ImmutableArray<TypeSymbol> BuildArrayInterfaces(TypeSymbol elementType, int rank, bool isSZArray)
        {
            var b = ImmutableArray.CreateBuilder<TypeSymbol>(8);

            AddIfPresent(_arrayIEnumerable);
            AddIfPresent(_arrayICollection);
            AddIfPresent(_arrayIList);

            if (isSZArray)
            {
                AddConstructedIfPresent(_arrayGenericIEnumerableDef, elementType);
                AddConstructedIfPresent(_arrayGenericICollectionDef, elementType);
                AddConstructedIfPresent(_arrayGenericIReadOnlyCollectionDef, elementType);
                AddConstructedIfPresent(_arrayGenericIReadOnlyListDef, elementType);
                AddConstructedIfPresent(_arrayGenericIListDef, elementType);
            }

            return b.Count == 0 ? ImmutableArray<TypeSymbol>.Empty : b.ToImmutable();

            void AddIfPresent(NamedTypeSymbol? t)
            {
                if (t is null)
                    return;

                for (int i = 0; i < b.Count; i++)
                    if (ReferenceEquals(b[i], t))
                        return;

                b.Add(t);
            }

            void AddConstructedIfPresent(NamedTypeSymbol? def, TypeSymbol arg)
            {
                if (def is null)
                    return;

                var constructed = ConstructNamedType(def, ImmutableArray.Create(arg));

                for (int i = 0; i < b.Count; i++)
                    if (ReferenceEquals(b[i], constructed))
                        return;

                b.Add(constructed);
            }
        }
        private static NamedTypeSymbol? FindType(
    NamespaceSymbol root,
    string fullNamespace,
    string name,
    int arity)
        {
            var ns = FindNamespace(root, fullNamespace);
            if (ns is null)
                return null;

            var types = ns.GetTypeMembers(name, arity);
            if (types.IsDefaultOrEmpty)
                return null;

            for (int i = 0; i < types.Length; i++)
            {
                if (types[i].TypeKind == TypeKind.Interface)
                    return types[i];
            }

            return null;
        }

        private static NamespaceSymbol? FindNamespace(NamespaceSymbol root, string fullNamespace)
        {
            if (string.IsNullOrEmpty(fullNamespace))
                return root;

            NamespaceSymbol current = root;
            var parts = fullNamespace.Split('.', StringSplitOptions.RemoveEmptyEntries);

            for (int i = 0; i < parts.Length; i++)
            {
                var members = current.GetNamespaceMembers();
                NamespaceSymbol? next = null;

                for (int j = 0; j < members.Length; j++)
                {
                    if (members[j].Name == parts[i])
                    {
                        next = members[j];
                        break;
                    }
                }

                if (next is null)
                    return null;

                current = next;
            }

            return current;
        }
    }
    /// <summary>Stores target-specific options used to create and emit a compilation</summary>
    public sealed class CompilationOptions
    {
        public TargetInfo Target { get; }
        public CancellationToken CancellationToken { get; }
        public CompilationOptions(TargetInfo? target = null, CancellationToken cancellationToken = default)
        {
            Target = target ?? TargetInfo.Default;
            CancellationToken = cancellationToken;
        }
    }
    /// <summary>Builds compilations from syntax trees and optional library providers</summary>
    public static class CompilationFactory
    {
        public static Compilation Create(ImmutableArray<SyntaxTree> trees, out ImmutableArray<Diagnostic> diagnostics)
            => Create(trees, coreLib: null, options: null, out diagnostics);
        public static Compilation Create(
            ImmutableArray<SyntaxTree> trees,
            CompilationOptions? options,
            out ImmutableArray<Diagnostic> diagnostics)
            => Create(trees, coreLib: null, options: options, out diagnostics);
        public static Compilation Create(
            ImmutableArray<SyntaxTree> trees,
            ICoreLibraryProvider? coreLib,
            out ImmutableArray<Diagnostic> diagnostics)
            => Create(trees, coreLib, options: null, out diagnostics);
        public static Compilation Create(
            ImmutableArray<SyntaxTree> trees,
            ICoreLibraryProvider? coreLib,
             CompilationOptions? options,
            out ImmutableArray<Diagnostic> diagnostics)
        {
            options ??= new CompilationOptions();
            var bag = new DiagnosticBag();
            var types = new TypeManager(coreLib);
            if (AnonymousTypeBuilder.CreateTree(trees, out ImmutableDictionary<string, string> anonymousTypeNames) is SyntaxTree anonymousTypes)
                trees = trees.Add(anonymousTypes);

            var decl = new DeclarationBuilder(bag, types, isCoreLibrary: false);
            var declResult = decl.Build(trees);
            options.CancellationToken.ThrowIfCancellationRequested();

            var compilation = new Compilation(
                syntaxTrees: trees,
                sourceGlobalNamespace: declResult.GlobalNamespace,
                entryPoint: decl.SynthesizedEntryPoint,
                declaredSymbolsByTree: declResult.DeclaredSymbolsByTree,
                types: types,
                options: options)
            {
                AnonymousTypeNames = anonymousTypeNames,
            };

            GenericConstraintBinder.BindAll(compilation, trees, bag);
            MemberSignatureBinder.BindAll(compilation, trees, bag);
            NameConflictBinder.BindAll(compilation, bag);
            BaseTypeBinder.BindAll(compilation, trees, bag);
            ExplicitInterfaceImplementationBinder.BindAll(compilation, trees, bag);
            AttributeBinder.BindAll(compilation, trees, bag);
            PlatformInvokeBinder.ValidateAll(compilation, trees, bag);
            compilation.DeclarationsBound = true;
            GenericConstraintChecker.CheckDeclarations(compilation, trees, bag);

            diagnostics = bag.ToImmutable();
            return compilation;
        }
        public static Compilation CreateCoreLibrary(ImmutableArray<SyntaxTree> trees, CompilationOptions? options, out ImmutableArray<Diagnostic> diagnostics)
        {
            options ??= new CompilationOptions();
            // The upstream build disables this one for the whole library
            foreach (SyntaxTree tree in trees)
                tree.NoWarn = ImmutableArray.Create("CS8500");
            var bag = new DiagnosticBag();
            var types = new TypeManager(provider: null);
            if (AnonymousTypeBuilder.CreateTree(trees, out ImmutableDictionary<string, string> anonymousTypeNames) is SyntaxTree anonymousTypes)
                trees = trees.Add(anonymousTypes);
            var decl = new DeclarationBuilder(bag, types, isCoreLibrary: true);
            var declResult = decl.Build(trees);

            var compilation = new Compilation(
                trees,
                declResult.GlobalNamespace,
                entryPoint: decl.SynthesizedEntryPoint,
                declResult.DeclaredSymbolsByTree,
                types,
                options)
            {
                AnonymousTypeNames = anonymousTypeNames,
            };

            GenericConstraintBinder.BindAll(compilation, trees, bag);
            MemberSignatureBinder.BindAll(compilation, trees, bag);
            NameConflictBinder.BindAll(compilation, bag);
            BaseTypeBinder.BindAll(compilation, trees, bag);
            ExplicitInterfaceImplementationBinder.BindAll(compilation, trees, bag);
            AttributeBinder.BindAll(compilation, trees, bag);
            PlatformInvokeBinder.ValidateAll(compilation, trees, bag);
            compilation.DeclarationsBound = true;
            GenericConstraintChecker.CheckDeclarations(compilation, trees, bag);

            diagnostics = bag.ToImmutable();
            return compilation;
        }
    }
    /// <summary>Owns symbols, binding state, and emission for a set of syntax trees</summary>
    public sealed class Compilation
    {
        private readonly ImmutableArray<SyntaxTree> _syntaxTrees;
        private readonly TypeManager _types;
        public MethodSymbol? EntryPoint { get; }
        public NamespaceSymbol SourceGlobalNamespace { get; }
        public NamespaceSymbol GlobalNamespace { get; }
        public ImmutableArray<SyntaxTree> SyntaxTrees => _syntaxTrees;
        public CompilationOptions Options { get; }
        public TargetInfo Target => Options.Target;
        internal bool DeclarationsBound { get; set; }
        internal ImmutableDictionary<string, string> AnonymousTypeNames { get; init; } = ImmutableDictionary<string, string>.Empty;
        internal Dictionary<MethodSymbol, List<MethodGroupWrapper>> MethodGroupWrappers { get; } = new(ReferenceEqualityComparer<MethodSymbol>.Instance);
        internal TypeManager TypeManager => _types;
        internal IReadOnlyDictionary<SyntaxTree, IReadOnlyDictionary<SyntaxNode, Symbol>> DeclaredSymbolsByTree { get; }
        private readonly Dictionary<(SyntaxTree Tree, bool IgnoreAccessibility), SemanticModel> _semanticModelCache = new();
        private readonly Dictionary<MethodSymbol, IRLowering.IteratorStateMachineInfo> _iteratorStateMachines =
            new(ReferenceEqualityComparer<MethodSymbol>.Instance);
        public Compilation(
            ImmutableArray<SyntaxTree> syntaxTrees,
            NamespaceSymbol sourceGlobalNamespace,
            MethodSymbol? entryPoint,
            IReadOnlyDictionary<SyntaxTree, IReadOnlyDictionary<SyntaxNode, Symbol>> declaredSymbolsByTree,
            TypeManager types,
            CompilationOptions? options = null)
        {
            _syntaxTrees = syntaxTrees;
            _types = types;
            Options = options ?? new CompilationOptions();
            SourceGlobalNamespace = sourceGlobalNamespace;
            EntryPoint = entryPoint;
            DeclaredSymbolsByTree = declaredSymbolsByTree;

            GlobalNamespace = new MergedNamespaceSymbol((NamespaceSymbol)SourceGlobalNamespace, types.CoreGlobalNamespace);
            _types.BindWellKnownArrayInterfaces(GlobalNamespace);
        }
        internal NamedTypeSymbol ConstructNamedType(NamedTypeSymbol type, ImmutableArray<TypeSymbol> typeArguments)
            => _types.ConstructNamedType(type, typeArguments);
        public NamedTypeSymbol GetSpecialType(SpecialType st) => _types.GetSpecialType(st);
        public PointerTypeSymbol CreatePointerType(TypeSymbol pointedAtType)
            => _types.GetPointerType(pointedAtType);
        public FunctionPointerTypeSymbol CreateFunctionPointerType(
            FunctionPointerCallingConvention callingConvention,
            TypeSymbol returnType,
            FunctionPointerRefKind returnRefKind,
            ImmutableArray<FunctionPointerParameter> parameters)
            => _types.GetFunctionPointerType(callingConvention, returnType, returnRefKind, parameters);
        public ArrayTypeSymbol CreateArrayType(TypeSymbol elementType, int rank)
            => _types.GetArrayType(elementType, rank);
        internal ArrayTypeSymbol CreateArrayType(TypeSymbol elementType, int rank, bool isSZArray)
            => _types.GetArrayType(elementType, rank, isSZArray);
        public TupleTypeSymbol CreateTupleType(ImmutableArray<TypeSymbol> elementTypes, ImmutableArray<string?> elementNames)
            => _types.GetTupleType(elementTypes, elementNames);
        public ByRefTypeSymbol CreateByRefType(TypeSymbol elementType)
            => TypeManager.GetByRefType(elementType);
        /// <summary>Creates a semantic query view for the given syntax tree</summary>
        public SemanticModel GetSemanticModel(SyntaxTree tree, bool ignoreAccessibility = false)
        {
            var key = (tree, ignoreAccessibility);

            if (_semanticModelCache.TryGetValue(key, out var model))
                return model;

            model = new SourceSemanticModel(this, tree, ignoreAccessibility);
            _semanticModelCache.Add(key, model);
            return model;
        }
        internal void RegisterIteratorStateMachine(MethodSymbol method, IRLowering.IteratorStateMachineInfo info)
        {
            _iteratorStateMachines[method] = info;
        }
        internal bool TryGetIteratorStateMachine(MethodSymbol method, out IRLowering.IteratorStateMachineInfo info)
            => _iteratorStateMachines.TryGetValue(method, out info!);
        internal ImmutableArray<IRLowering.IteratorStateMachineInfo> GetIteratorStateMachinesForTree(SyntaxTree tree)
        {
            var b = ImmutableArray.CreateBuilder<IRLowering.IteratorStateMachineInfo>();

            foreach (var kv in _iteratorStateMachines)
            {
                if (ReferenceEquals(kv.Value.SyntaxTree, tree))
                    b.Add(kv.Value);
            }

            return b.ToImmutable();
        }
        /// <summary>Enumerates declarations that can own executable bodies</summary>
        public IEnumerable<SyntaxNode> EnumerateMethodBodyOwners(SyntaxTree tree)
        {
            Compilation c = this;
            if (!c.DeclaredSymbolsByTree.TryGetValue(tree, out var declMap))
                yield break;
            foreach (var kv in declMap)
            {
                switch (kv.Key)
                {
                    case MethodDeclarationSyntax md when md.Body != null || md.ExpressionBody != null:
                        yield return md;
                        break;

                    case ConstructorDeclarationSyntax cd when cd.Body != null || cd.ExpressionBody != null:
                        yield return cd;
                        break;

                    case DestructorDeclarationSyntax dd when dd.Body is not null || dd.ExpressionBody is not null:
                        yield return dd;
                        break;

                    case PropertyDeclarationSyntax pd when kv.Value is PropertySymbol property:
                        {
                            if (pd.ExpressionBody != null)
                            {
                                if (property.GetMethod is not null)
                                    yield return pd;
                                break;
                            }

                            var al = pd.AccessorList;
                            if (al == null) break;

                            var backingField = (property as SourcePropertySymbol)?.BackingFieldOpt;
                            foreach (var acc in al.Accessors)
                            {
                                switch (acc.Kind)
                                {
                                    case SyntaxKind.GetAccessorDeclaration when property.GetMethod is not null:
                                        if (acc.Body != null || acc.ExpressionBody != null || backingField is not null)
                                            yield return acc;
                                        break;

                                    case SyntaxKind.SetAccessorDeclaration:
                                    case SyntaxKind.InitAccessorDeclaration:
                                        if (property.SetMethod is not null &&
                                            (acc.Body != null || acc.ExpressionBody != null || backingField is not null))
                                            yield return acc;
                                        break;
                                }
                            }
                        }
                        break;
                    case EventDeclarationSyntax eds when kv.Value is EventSymbol:
                        foreach (AccessorDeclarationSyntax accessor in eds.AccessorList.Accessors)
                        {
                            if ((accessor.Kind is SyntaxKind.AddAccessorDeclaration or SyntaxKind.RemoveAccessorDeclaration) &&
                                (accessor.Body is not null || accessor.ExpressionBody is not null))
                            {
                                yield return accessor;
                            }
                        }
                        break;
                    case IndexerDeclarationSyntax ids:
                        {
                            if (ids.ExpressionBody != null)
                            {
                                yield return ids;
                                break;
                            }

                            var ial = ids.AccessorList;
                            if (ial == null) break;
                            foreach (var acc in ial.Accessors)
                            {
                                if (acc.Body != null || acc.ExpressionBody != null)
                                    yield return acc;
                            }
                        }
                        break;
                    case OperatorDeclarationSyntax od when od.Body != null || od.ExpressionBody != null:
                        yield return od;
                        break;

                    case ConversionOperatorDeclarationSyntax cod when cod.Body != null || cod.ExpressionBody != null:
                        yield return cod;
                        break;
                }
            }
        }

        public (MetadataImage md, ImmutableArray<Diagnostic> diags, Exception? exception) BuildModule(
            string moduleName,
            bool includeCoreTypesInTypeDefs,
            string defaultExternalAssemblyName,
            Func<NamedTypeSymbol, string?>? externalAssemblyResolver = null,
            bool print = false)
        {
            Compilation compilation = this;
            var rootNs = includeCoreTypesInTypeDefs
                ? compilation.GlobalNamespace
                : compilation.SourceGlobalNamespace;
            var systemObject = compilation.GetSpecialType(SpecialType.System_Object);
            MetadataTokenProvider? tokens = null;

            MetadataTokenProvider CreateTokenProvider(SynthesizedMemberCollector? synthesized)
                => new MetadataTokenProvider(
                    moduleName,
                    rootNs,
                    systemObject,
                    defaultExternalAssemblyName,
                    externalAssemblyResolver,
                    synthesizedMethods: synthesized?.MethodsByType,
                    staticData: synthesized?.StaticData);

            var diagnostics = ImmutableArray<Diagnostic>.Empty;

            try
            {
                var allDiagnostics = ImmutableArray.CreateBuilder<Diagnostic>();
                foreach (var tree in compilation.SyntaxTrees)
                    allDiagnostics.AddRange(compilation.GetSemanticModel(tree).GetDiagnostics());
                var primaryDiagnostics = new DiagnosticBag();
                BuildPrimaryConstructorBodies(compilation, primaryDiagnostics);
                allDiagnostics.AddRange(primaryDiagnostics.ToImmutable());
                diagnostics = allDiagnostics.ToImmutable();
                if (print && diagnostics.Length > 0)
                {
                    foreach (var diagnostic in diagnostics)
                        Console.WriteLine(diagnostic);
                }
                if (diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error))
                {
                    tokens = CreateTokenProvider(null);
                    return (tokens.Image, diagnostics, null);
                }

                var loweredBodies = new List<BoundMethodBody>();
                var loweredMethods = new HashSet<MethodSymbol>(ReferenceEqualityComparer<MethodSymbol>.Instance);
                var loweringDiagnostics = new DiagnosticBag();
                void Lower(BoundMethodBody body, bool closuresLowered = false)
                {
                    compilation.Options.CancellationToken.ThrowIfCancellationRequested();
                    if (print)
                        Console.WriteLine(Cnidaria.Cs.BoundTreePrinter.Print(body));
                    loweredBodies.Add(IRLowering.Rewrite(compilation, body, loweringDiagnostics, closuresLowered));
                    loweredMethods.Add(body.Method);
                }
                foreach (var tree in compilation.SyntaxTrees)
                {
                    var model = compilation.GetSemanticModel(tree);
                    if (model.GetBoundNode(tree.Root) is BoundCompilationUnit cu &&
                        cu.TopLevelMethodBodyOpt is BoundMethodBody topLevelBody)
                    {
                        Lower(topLevelBody);
                    }
                    foreach (var owner in compilation.EnumerateMethodBodyOwners(tree))
                    {
                        var body = (BoundMethodBody)model.GetBoundNode(owner);
                        if (body.Method.IsStatic &&
                            body.Method.Parameters.Length == 0 &&
                            body.Method.Name == ".cctor")
                        {
                            body = PrependTypeInitializerStatements(compilation, tree, model, body, loweringDiagnostics);
                        }
                        else if (RunsInstanceFieldInitializers(body.Method, owner))
                        {
                            body = PrependInstanceInitializerStatements(compilation, tree, model, body,
                                hasBaseInitializer: owner is ConstructorDeclarationSyntax constructorSyntax && constructorSyntax.Initializer is not null,
                                loweringDiagnostics);
                        }
                        Lower(body);
                    }
                    foreach (PrimaryConstructorInfo primary in GetPrimaryConstructors(compilation).Where(p => ReferenceEquals(p.Tree, tree)))
                    {
                        if (primary.Body is BoundMethodBody primaryBody)
                            Lower(primaryBody);
                    }
                    foreach (var record in RecordBinder.GetRecords(compilation).Where(r => ReferenceEquals(r.Tree, tree)))
                        foreach (var body in record.Bodies)
                            Lower(body);
                    if (compilation.DeclaredSymbolsByTree.TryGetValue(tree, out IReadOnlyDictionary<SyntaxNode, Symbol>? declaredInTree))
                    {
                        foreach (Symbol declared in declaredInTree.Values)
                        {
                            if (declared is not SourceEventSymbol fieldLikeEvent || fieldLikeEvent.BackingFieldOpt is not FieldSymbol backingField)
                                continue;

                            foreach (bool isAdd in new[] { true, false })
                            {
                                if (BuildFieldLikeEventAccessor(compilation, fieldLikeEvent, backingField, isAdd, loweringDiagnostics) is BoundMethodBody accessorBody)
                                    Lower(accessorBody);
                            }
                        }
                    }
                    foreach (var ctor in EnumerateSynthesizedInstanceCtorsInTree(rootNs, tree))
                    {
                        if (loweredMethods.Contains(ctor))
                            continue;
                        var stmts = ImmutableArray.CreateBuilder<BoundStatement>();
                        stmts.AddRange(BuildInstanceInitializerStatements(compilation, tree, model, ctor, loweringDiagnostics));
                        if (IRLowering.CreateImplicitBaseConstructorCall(ctor, tree.Root) is BoundStatement baseCall)
                            stmts.Add(baseCall);
                        stmts.Add(new BoundReturnStatement(tree.Root, expression: null));
                        var block = new BoundBlockStatement(tree.Root, stmts.ToImmutable());
                        Lower(new BoundMethodBody(tree.Root, ctor, block));
                    }
                    foreach (var cctor in EnumerateSynthesizedStaticCctorsInTree(rootNs, tree))
                    {
                        if (loweredMethods.Contains(cctor))
                            continue;
                        Lower(BuildSynthesizedTypeInitializerBody(compilation, tree, model, cctor, loweringDiagnostics));
                    }
                    foreach (IRLowering.IteratorStateMachineInfo iteratorInfo in compilation.GetIteratorStateMachinesForTree(tree))
                    {
                        foreach (BoundMethodBody body in IRLowering.GetIteratorStateMachineBodies(compilation, iteratorInfo))
                            Lower(body, closuresLowered: true);
                    }
                }

                if (BuildAsyncEntryPoint(compilation) is BoundMethodBody asyncEntryPoint)
                    Lower(asyncEntryPoint);

                // Initializers bind once per constructor, so an error in one repeats across the constructors
                ImmutableArray<Diagnostic> loweringResults = loweringDiagnostics.ToImmutable().DistinctBy(d => d.ToString()).ToImmutableArray();
                diagnostics = diagnostics.AddRange(loweringResults);
                if (print)
                {
                    foreach (Diagnostic diagnostic in loweringResults)
                        Console.WriteLine(diagnostic);
                }
                if (diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error))
                {
                    tokens = CreateTokenProvider(null);
                    return (tokens.Image, diagnostics, null);
                }

                var synthesized = new SynthesizedMemberCollector();
                foreach (var body in loweredBodies)
                    synthesized.Collect(body);

                var tokenProvider = CreateTokenProvider(synthesized);
                tokens = tokenProvider;

                void EmitIL(BoundMethodBody body)
                {
                    compilation.Options.CancellationToken.ThrowIfCancellationRequested();
                    if (!HasMethodBody(body.Method))
                        return;
                    int rid = MetadataToken.Rid(tokenProvider.GetMethodDefinitionToken(body.Method));
                    // The upstream build compiles the library under SkipLocalsInit, whose stackallocs count on it for speed
                    bool initLocals = !includeCoreTypesInTypeDefs && !MethodAttributeFacts.SkipsLocalsInit(body.Method);
                    tokenProvider.BeginMethodBody(body.Method);
                    tokenProvider.Image.MethodBodies.Add(rid, ILEmitter.Emit(body, tokenProvider, compilation.Target, initLocals));
                }
                foreach (var body in loweredBodies)
                    EmitIL(body);
                foreach (var body in synthesized.Bodies)
                    EmitIL(body);

                tokenProvider.Finish();
                return (tokenProvider.Image, diagnostics, null);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                if (print)
                    Console.WriteLine(ex.Message);
                tokens ??= CreateTokenProvider(null);
                return (tokens.Image, diagnostics, ex);
            }
        }
        // <Main> runs an awaitable Main to completion, the way the runtime expects to enter a program
        private static BoundMethodBody? BuildAsyncEntryPoint(Compilation compilation)
        {
            if (FindAsyncMain(compilation) is not MethodSymbol main || main.ContainingSymbol is not SourceNamedTypeSymbol type)
                return null;

            NamedTypeSymbol helpers = LocalScopeBinder.GetWellKnownType(compilation, new[] { "System", "Runtime", "CompilerServices" }, "AsyncHelpers", 0)
                ?? throw new InvalidOperationException("Required type 'System.Runtime.CompilerServices.AsyncHelpers' was not found.");
            LocalScopeBinder.TryGetTaskResultType(main.ReturnType, out TypeSymbol? result);
            bool returnsValue = result is not null;
            MethodSymbol handler = helpers.GetMembers().OfType<MethodSymbol>().First(m =>
                m.Name == "HandleAsyncEntryPoint" && (m.ReturnType.SpecialType == SpecialType.System_Int32) == returnsValue);

            var wrapper = new SourceMethodSymbol(
                name: "<Main>",
                containing: type,
                returnType: handler.ReturnType,
                typeParameters: default,
                isStatic: true,
                isConstructor: false,
                isAsync: false,
                locations: main.Locations,
                declaredAccessibility: Accessibility.Private);
            wrapper.SetTypeParameters(ImmutableArray<TypeParameterSymbol>.Empty);

            var parameters = ImmutableArray.CreateBuilder<ParameterSymbol>(main.Parameters.Length);
            foreach (ParameterSymbol parameter in main.Parameters)
                parameters.Add(new ParameterSymbol(parameter.Name, wrapper, parameter.Type, parameter.Locations));
            wrapper.SetParameters(parameters.ToImmutable());
            type.AddMember(wrapper);

            CompilationUnitSyntax syntax = compilation.SyntaxTrees[0].Root;
            var arguments = ImmutableArray.CreateBuilder<BoundExpression>(parameters.Count);
            foreach (ParameterSymbol parameter in parameters)
                arguments.Add(new BoundParameterExpression(syntax, parameter));
            var call = new BoundCallExpression(syntax, receiverOpt: null, main, arguments.ToImmutable());
            var handled = new BoundCallExpression(syntax, receiverOpt: null, handler, ImmutableArray.Create<BoundExpression>(call));
            BoundStatement body = returnsValue
                ? new BoundReturnStatement(syntax, handled)
                : new BoundBlockStatement(syntax, ImmutableArray.Create<BoundStatement>(new BoundExpressionStatement(syntax, handled), new BoundReturnStatement(syntax, expression: null)));
            return new BoundMethodBody(syntax, wrapper, body);
        }

        private static MethodSymbol? FindAsyncMain(Compilation compilation)
        {
            if (compilation.EntryPoint is MethodSymbol topLevel)
                return topLevel.IsAsync ? topLevel : null;

            MethodSymbol? candidate = null;
            foreach (IReadOnlyDictionary<SyntaxNode, Symbol> symbols in compilation.DeclaredSymbolsByTree.Values)
            {
                foreach (Symbol symbol in symbols.Values)
                {
                    if (symbol is not MethodSymbol method || method.Name != "Main" || !method.IsStatic || !method.TypeParameters.IsDefaultOrEmpty)
                        continue;
                    if (method.Parameters.Length > 1 ||
                        (method.Parameters.Length == 1 &&
                         (method.Parameters[0].Type is not ArrayTypeSymbol arguments || !arguments.IsSZArray || arguments.ElementType.SpecialType != SpecialType.System_String)))
                    {
                        continue;
                    }

                    // An ordinary Main takes precedence over an awaitable one
                    if (method.ReturnType.SpecialType is SpecialType.System_Void or SpecialType.System_Int32)
                        return null;

                    if (LocalScopeBinder.TryGetTaskResultType(method.ReturnType, out TypeSymbol? result) &&
                        method.ReturnType is NamedTypeSymbol returnType && returnType.OriginalDefinition.Name == "Task" &&
                        (result is null || result.SpecialType == SpecialType.System_Int32))
                    {
                        candidate ??= method;
                    }
                }
            }

            return candidate;
        }

        // Each attempt combines from the value it read and publishes only if the field still holds that value, so concurrent subscribers never lose each other
        private static BoundMethodBody? BuildFieldLikeEventAccessor(Compilation compilation, SourceEventSymbol fieldLikeEvent, FieldSymbol field, bool isAdd, DiagnosticBag diagnostics)
        {
            MethodSymbol accessor = isAdd ? fieldLikeEvent.AddMethod : fieldLikeEvent.RemoveMethod;
            MethodSymbol? compareExchangeDefinition = null;
            NamedTypeSymbol? interlocked = LocalScopeBinder.GetWellKnownType(compilation, new[] { "System", "Threading" }, "Interlocked", 0);
            if (interlocked is not null)
            {
                foreach (Symbol member in interlocked.GetMembers())
                {
                    if (member is MethodSymbol method && method.Name == "CompareExchange" && method.TypeParameters.Length == 1)
                        compareExchangeDefinition = method;
                }
            }

            if (!LocalScopeBinder.TryFindSystemDelegateMethod(compilation, isAdd ? "Combine" : "Remove", out MethodSymbol combine) || compareExchangeDefinition is null)
            {
                diagnostics.Add(new Diagnostic(
                    "CN_EVENT005",
                    DiagnosticSeverity.Error,
                    "System.Delegate.Combine, System.Delegate.Remove and System.Threading.Interlocked.CompareExchange<T> are required for field-like events.",
                    fieldLikeEvent.Locations[0]));
                return null;
            }

            var syntax = new ThisExpressionSyntax(default);
            TypeSymbol delegateType = fieldLikeEvent.Type;
            TypeSymbol objectType = compilation.GetSpecialType(SpecialType.System_Object);
            TypeSymbol delegateBase = combine.Parameters[0].Type;
            var compareExchange = new ConstructedMethodSymbol(compareExchangeDefinition, ImmutableArray.Create(delegateType), compilation.TypeManager);
            BoundExpression? receiver = field.IsStatic || fieldLikeEvent.ContainingSymbol is not NamedTypeSymbol containingType
                ? null
                : new BoundThisExpression(syntax, containingType);

            LocalSymbol NewLocal(string name) => new LocalSymbol(name, accessor, delegateType, ImmutableArray<Location>.Empty);
            BoundExpression Read(LocalSymbol local) => new BoundLocalExpression(syntax, local);
            BoundExpression Convert(TypeSymbol type, BoundExpression value, ConversionKind kind)
                => new BoundConversionExpression(syntax, type, value, new Conversion(kind), isChecked: false);
            BoundMemberAccessExpression FieldAccess(bool isLValue)
                => new BoundMemberAccessExpression(syntax, receiver, field, delegateType, isLValue);
            BoundStatement Store(LocalSymbol local, BoundExpression value)
                => new BoundExpressionStatement(syntax, new BoundAssignmentExpression(syntax, Read(local), value));

            LocalSymbol current = NewLocal("current");
            LocalSymbol read = NewLocal("read");
            LocalSymbol updated = NewLocal("updated");
            LabelSymbol retry = LabelSymbol.CreateGenerated("retry", accessor);

            BoundExpression combined = new BoundCallExpression(
                syntax,
                receiverOpt: null,
                combine,
                ImmutableArray.Create(
                    Convert(delegateBase, Read(read), ConversionKind.ImplicitReference),
                    Convert(delegateBase, new BoundParameterExpression(syntax, accessor.Parameters[0]), ConversionKind.ImplicitReference)));
            BoundExpression exchanged = new BoundCallExpression(
                syntax,
                receiverOpt: null,
                compareExchange,
                ImmutableArray.Create<BoundExpression>(
                    new BoundRefExpression(syntax, compilation.CreateByRefType(delegateType), FieldAccess(isLValue: true)),
                    Read(updated),
                    Read(read)));
            BoundExpression changed = new BoundBinaryExpression(
                syntax,
                BoundBinaryOperatorKind.NotEquals,
                compilation.GetSpecialType(SpecialType.System_Boolean),
                Convert(objectType, Read(current), ConversionKind.ImplicitReference),
                Convert(objectType, Read(read), ConversionKind.ImplicitReference),
                default);

            var body = new BoundBlockStatement(syntax, ImmutableArray.Create<BoundStatement>(
                new BoundLocalDeclarationStatement(syntax, current, FieldAccess(isLValue: false)),
                new BoundLocalDeclarationStatement(syntax, read, null),
                new BoundLocalDeclarationStatement(syntax, updated, null),
                new BoundLabelStatement(syntax, retry),
                Store(read, Read(current)),
                Store(updated, Convert(delegateType, combined, ConversionKind.ExplicitReference)),
                Store(current, exchanged),
                new BoundConditionalGotoStatement(syntax, changed, retry, jumpIfTrue: true),
                new BoundReturnStatement(syntax, expression: null)));
            return new BoundMethodBody(syntax, accessor, body);
        }

        private static bool HasMethodBody(MethodSymbol method)
        {
            if (method.IsAbstract || method.IsExtern || method.GetDllImportData() is not null)
                return false;
            var implFlags = MethodAttributeFacts.GetMethodImplFlags(method);
            return (implFlags & (MetadataFlagBits.InternalCall | (int)System.Reflection.MethodImplAttributes.CodeTypeMask)) == 0;
        }
        private sealed class SynthesizedMemberCollector : BoundTreeRewriterWithStackGuard
        {
            private readonly Dictionary<NamedTypeSymbol, List<MethodSymbol>> _methodsByType = new(ReferenceEqualityComparer<NamedTypeSymbol>.Instance);
            private readonly HashSet<MethodSymbol> _seen = new(ReferenceEqualityComparer<MethodSymbol>.Instance);
            private readonly HashSet<byte[]> _staticData = new(ByteArrayComparer.Instance);
            private NamedTypeSymbol? _containingType;

            public List<BoundMethodBody> Bodies { get; } = new();
            public List<byte[]> StaticData { get; } = new();
            public Dictionary<NamedTypeSymbol, IReadOnlyList<MethodSymbol>> MethodsByType
            {
                get
                {
                    var result = new Dictionary<NamedTypeSymbol, IReadOnlyList<MethodSymbol>>(ReferenceEqualityComparer<NamedTypeSymbol>.Instance);
                    foreach (var (type, methods) in _methodsByType)
                        result.Add(type, methods);
                    return result;
                }
            }

            public void Collect(BoundMethodBody body)
            {
                Symbol? owner = body.Method.ContainingSymbol;
                while (owner is MethodSymbol method)
                    owner = method.ContainingSymbol;
                _containingType = owner as NamedTypeSymbol
                    ?? throw new InvalidOperationException($"Method '{body.Method.Name}' has no containing type.");
                RewriteStatement(body.Body);
            }
            private void Add(SyntaxNode syntax, MethodSymbol method, BoundStatement body)
            {
                if (!_seen.Add(method))
                    return;
                if (!_methodsByType.TryGetValue(_containingType!, out var methods))
                {
                    methods = new List<MethodSymbol>();
                    _methodsByType.Add(_containingType!, methods);
                }
                methods.Add(method);
                Bodies.Add(new BoundMethodBody(syntax, method, body));
            }
            protected override BoundExpression RewriteLambdaExpression(BoundLambdaExpression node)
            {
                Add(node.Syntax, node.Method, node.Body);
                return base.RewriteLambdaExpression(node);
            }
            protected override BoundStatement RewriteLocalFunctionStatement(BoundLocalFunctionStatement node)
            {
                Add(node.Syntax, node.LocalFunction, node.Body);
                return base.RewriteLocalFunctionStatement(node);
            }
            protected override BoundExpression RewriteStaticDataExpression(BoundStaticDataExpression node)
            {
                var data = StaticDataEncoding.Encode(node);
                if (_staticData.Add(data))
                    StaticData.Add(data);
                return node;
            }
        }

        private static IEnumerable<PrimaryConstructorInfo> GetPrimaryConstructors(Compilation compilation)
            => compilation.DeclaredSymbolsByTree.Values.SelectMany(m => m.Values).OfType<SourceNamedTypeSymbol>()
                .Distinct().Select(t => t.PrimaryConstructorInfo).OfType<PrimaryConstructorInfo>();

        private static void BuildPrimaryConstructorBodies(Compilation compilation, DiagnosticBag diagnostics)
        {
            foreach (PrimaryConstructorInfo primary in GetPrimaryConstructors(compilation))
            {
                if (primary.Body is not null)
                    continue;
                SemanticModel model = compilation.GetSemanticModel(primary.Tree);
                IBindingRecorder recorder = model is IBindingRecorder bindingRecorder ? bindingRecorder : NullRecorder.Instance;
                ImportScopeMap imports = ImportsBuilder.BuildImportScopeMap(compilation, primary.Tree, recorder, new DiagnosticBag());
                var typeBinder = new TypeBinder(null, BinderFlags.None, compilation, imports);
                var binder = new LocalScopeBinder(typeBinder, BinderFlags.InMethod | BinderFlags.InConstructor, primary.Constructor);
                var context = new BindingContext(compilation, model, primary.Constructor, recorder);
                var statements = ImmutableArray.CreateBuilder<BoundStatement>();
                var self = new BoundThisExpression(new ThisExpressionSyntax(default), primary.Type, isLValue: true);
                if (primary.Type.IsValueType)
                {
                    var zero = new LocalSymbol("$zero", primary.Constructor, primary.Type, ImmutableArray<Location>.Empty);
                    statements.Add(new BoundLocalDeclarationStatement(primary.Syntax, zero, null));
                    statements.Add(new BoundExpressionStatement(primary.Syntax,
                        new BoundAssignmentExpression(primary.Syntax, self, new BoundLocalExpression(primary.Syntax, zero))));
                }
                foreach (ParameterSymbol parameter in primary.Constructor.Parameters)
                {
                    if (primary.Captures.TryGetValue(parameter, out SynthesizedBackingFieldSymbol? field))
                    {
                        var target = new BoundMemberAccessExpression((ExpressionSyntax)self.Syntax, self, field, field.Type, isLValue: true);
                        statements.Add(new BoundExpressionStatement(primary.Syntax,
                            new BoundAssignmentExpression(primary.Syntax, target, new BoundParameterExpression(primary.Syntax, parameter))));
                    }
                }
                statements.AddRange(Compilation.BuildFieldInitializerStatements(compilation, primary.Tree, model, primary.Constructor, false, diagnostics));
                if (primary.Type.IsReferenceType)
                {
                    var syntax = (ClassDeclarationSyntax)primary.Syntax;
                    PrimaryConstructorBaseTypeSyntax? baseSyntax = syntax.BaseList?.Types.OfType<PrimaryConstructorBaseTypeSyntax>().FirstOrDefault();
                    ArgumentListSyntax arguments = baseSyntax?.ArgumentList ?? new ArgumentListSyntax(default, default, default);
                    var token = new SyntaxToken(SyntaxKind.BaseKeyword, primary.Syntax.Span, "base", null, Array.Empty<SyntaxTrivia>(), Array.Empty<SyntaxTrivia>());
                    var initializer = new ConstructorInitializerSyntax(SyntaxKind.BaseConstructorInitializer, default, token, arguments);
                    if (binder.BindConstructorInitializer(initializer, context, diagnostics) is BoundStatement statement)
                        statements.Add(statement);
                }
                statements.Add(new BoundReturnStatement(primary.Syntax, null));
                primary.Body = new BoundMethodBody(primary.Syntax, primary.Constructor, new BoundBlockStatement(primary.Syntax, statements.ToImmutable()));
            }
        }

        private static BoundMethodBody BuildSynthesizedTypeInitializerBody(
            Compilation compilation,
            SyntaxTree tree,
            SemanticModel model,
            MethodSymbol cctor,
            DiagnosticBag diagnostics)
        {
            var stmts = ImmutableArray.CreateBuilder<BoundStatement>();
            stmts.AddRange(BuildTypeInitializerStatements(compilation, tree, model, cctor, diagnostics));
            stmts.Add(new BoundReturnStatement(tree.Root, expression: null));
            var block = new BoundBlockStatement(tree.Root, stmts.ToImmutable());
            return new BoundMethodBody(tree.Root, cctor, block);
        }

        private static BoundMethodBody PrependTypeInitializerStatements(
            Compilation compilation,
            SyntaxTree tree,
            SemanticModel model,
            BoundMethodBody body,
            DiagnosticBag diagnostics)
            => PrependInitializerStatements(body, BuildTypeInitializerStatements(compilation, tree, model, body.Method, diagnostics));

        private static BoundMethodBody PrependInstanceInitializerStatements(
            Compilation compilation,
            SyntaxTree tree,
            SemanticModel model,
            BoundMethodBody body,
            bool hasBaseInitializer,
            DiagnosticBag diagnostics)
        {
            ImmutableArray<BoundStatement> initializers = BuildInstanceInitializerStatements(compilation, tree, model, body.Method, diagnostics);
            if (!hasBaseInitializer &&
                !initializers.IsEmpty &&
                IRLowering.CreateImplicitBaseConstructorCall(body.Method, body.Syntax) is BoundStatement baseCall)
            {
                initializers = initializers.Add(baseCall);
            }
            return PrependInitializerStatements(body, initializers);
        }

        private static BoundMethodBody PrependInitializerStatements(
            BoundMethodBody body,
            ImmutableArray<BoundStatement> initializers)
        {
            if (initializers.IsDefaultOrEmpty)
                return body;

            int bodyStatementCount = body.Body is BoundBlockStatement block ? block.Statements.Length : 1;
            var stmts = ImmutableArray.CreateBuilder<BoundStatement>(initializers.Length + bodyStatementCount);
            stmts.AddRange(initializers);
            if (body.Body is BoundBlockStatement bodyBlock)
                stmts.AddRange(bodyBlock.Statements);
            else
                stmts.Add(body.Body);

            return new BoundMethodBody(body.Syntax, body.Method, new BoundBlockStatement(body.Body.Syntax, stmts.ToImmutable()));
        }

        // Instance field initializers run ahead of the base constructor call in every constructor
        // that does not chain to this(...), which runs them instead.
        private static bool RunsInstanceFieldInitializers(MethodSymbol method, SyntaxNode ownerSyntax)
        {
            if (method.IsStatic || !method.IsConstructor || RecordBinder.IsCopyConstructor(method))
                return false;

            return ownerSyntax is not ConstructorDeclarationSyntax ctorSyntax ||
                   ctorSyntax.Initializer is null ||
                   ctorSyntax.Initializer.ThisOrBaseKeyword.Kind != SyntaxKind.ThisKeyword;
        }

        private static ImmutableArray<BoundStatement> BuildTypeInitializerStatements(
            Compilation compilation,
            SyntaxTree tree,
            SemanticModel model,
            MethodSymbol cctor,
            DiagnosticBag diagnostics)
            => BuildFieldInitializerStatements(compilation, tree, model, cctor, staticFields: true, diagnostics);

        private static ImmutableArray<BoundStatement> BuildInstanceInitializerStatements(
            Compilation compilation,
            SyntaxTree tree,
            SemanticModel model,
            MethodSymbol ctor,
            DiagnosticBag diagnostics)
            => BuildFieldInitializerStatements(compilation, tree, model, ctor, staticFields: false, diagnostics);

        internal static ImmutableArray<BoundStatement> BuildFieldInitializerStatements(
            Compilation compilation,
            SyntaxTree tree,
            SemanticModel model,
            MethodSymbol initializerOwner,
            bool staticFields,
            DiagnosticBag diagnostics)
        {
            IBindingRecorder recorder =
                model is IBindingRecorder r ? r : NullRecorder.Instance;

            // The imports were already reported when the tree was bound
            ImportScopeMap importScopeMap = ImportsBuilder.BuildImportScopeMap(compilation, tree, recorder, new DiagnosticBag());
            var typeBinder = new TypeBinder(parent: null, flags: BinderFlags.None, compilation: compilation, importScopeMap: importScopeMap);
            var binderFlags = staticFields ? BinderFlags.InMethod : BinderFlags.InMethod | BinderFlags.InConstructor;
            var exprBinder = new LocalScopeBinder(parent: typeBinder, flags: binderFlags, containing: initializerOwner);

            var ctx = new BindingContext(compilation, model, initializerOwner, recorder);
            var stmts = ImmutableArray.CreateBuilder<BoundStatement>();

            var ownerType = (NamedTypeSymbol)initializerOwner.ContainingSymbol!;
            var members = ownerType.GetMembers();

            for (int i = 0; i < members.Length; i++)
            {
                if (!TryGetMemberInitializer(members[i], staticFields, out var fs, out var declaration, out var initializer))
                    continue;

                var initializerTree = members[i].DeclaringSyntaxReferences[0].SyntaxTree;
                if (!ReferenceEquals(tree, initializerTree))
                {
                    tree = initializerTree;
                    model = compilation.GetSemanticModel(tree);
                    recorder = model is IBindingRecorder initializerRecorder ? initializerRecorder : NullRecorder.Instance;
                    importScopeMap = ImportsBuilder.BuildImportScopeMap(compilation, tree, recorder, new DiagnosticBag());
                    typeBinder = new TypeBinder(parent: null, flags: BinderFlags.None, compilation: compilation, importScopeMap: importScopeMap);
                    exprBinder = new LocalScopeBinder(parent: typeBinder, flags: binderFlags, containing: initializerOwner);
                    ctx = new BindingContext(compilation, model, initializerOwner, recorder);
                }
                var rhsSyntax = initializer.Value;
                // The initializer binds under the constructor, which does not see the field's unsafe modifier
                LocalScopeBinder initializerBinder = fs is SourceFieldSymbol sourceField && sourceField.IsUnsafe
                    ? new LocalScopeBinder(parent: typeBinder, flags: binderFlags | BinderFlags.UnsafeRegion, containing: initializerOwner)
                    : exprBinder;
                BoundExpression rhsBound = initializerBinder.BindExpressionWithTargetType(
                    exprSyntax: rhsSyntax,
                    targetType: fs.Type,
                    diagnosticNode: initializer,
                    context: ctx,
                    diagnostics: diagnostics,
                    requireImplicit: true);

                var lhs = new BoundMemberAccessExpression(
                    syntax: rhsSyntax,
                    receiverOpt: staticFields ? null : new BoundThisExpression(rhsSyntax, ownerType, isLValue: true),
                    member: fs,
                    type: fs.Type,
                    isLValue: true);

                var ass = new BoundAssignmentExpression(declaration, lhs, rhsBound);
                stmts.Add(new BoundExpressionStatement(declaration, ass));
            }

            return stmts.ToImmutable();
        }
        // An auto-property initializer assigns the backing field directly, like a field initializer.
        private static bool TryGetMemberInitializer(
            Symbol member,
            bool staticMembers,
            out FieldSymbol field,
            out SyntaxNode declaration,
            out EqualsValueClauseSyntax initializer)
        {
            switch (member)
            {
                case SourceFieldSymbol sourceField when !sourceField.IsConst && sourceField.IsStatic == staticMembers &&
                    !sourceField.DeclaringSyntaxReferences.IsDefaultOrEmpty &&
                    sourceField.DeclaringSyntaxReferences[0].Node is VariableDeclaratorSyntax declarator && declarator.Initializer is EqualsValueClauseSyntax fieldInitializer:
                    field = sourceField;
                    declaration = declarator;
                    initializer = fieldInitializer;
                    return true;
                case SourcePropertySymbol property when property.BackingFieldOpt is FieldSymbol backingField && property.IsStatic == staticMembers &&
                    !property.DeclaringSyntaxReferences.IsDefaultOrEmpty &&
                    property.DeclaringSyntaxReferences[0].Node is PropertyDeclarationSyntax propertyDeclaration && propertyDeclaration.Initializer is EqualsValueClauseSyntax propertyInitializer:
                    field = backingField;
                    declaration = propertyDeclaration;
                    initializer = propertyInitializer;
                    return true;
                case SourceEventSymbol fieldLikeEvent when fieldLikeEvent.IsStatic == staticMembers &&
                    fieldLikeEvent.BackingFieldOpt is FieldSymbol eventField &&
                    fieldLikeEvent.DeclaringSyntaxReferences[0].Node is VariableDeclaratorSyntax eventDeclarator &&
                    eventDeclarator.Initializer is EqualsValueClauseSyntax eventInitializer:
                    field = eventField;
                    declaration = eventDeclarator;
                    initializer = eventInitializer;
                    return true;
                default:
                    field = null!;
                    declaration = null!;
                    initializer = null!;
                    return false;
            }
        }
        private static IEnumerable<SynthesizedConstructorSymbol> EnumerateSynthesizedInstanceCtorsInTree(NamespaceSymbol moduleGlobalNamespace, SyntaxTree tree)
        {
            static bool IsDeclaredInTree(SourceNamedTypeSymbol t, SyntaxTree tree)
            {
                var refs = t.DeclaringSyntaxReferences;
                if (refs.IsDefaultOrEmpty)
                    return false;
                for (int i = 0; i < refs.Length; i++)
                {
                    if (ReferenceEquals(refs[i].SyntaxTree, tree))
                        return true;
                }
                return false;
            }
            static void AddTypeAndNested(
                NamedTypeSymbol t,
                SyntaxTree tree,
                List<SourceNamedTypeSymbol> dst)
            {
                if (t is SourceNamedTypeSymbol st && IsDeclaredInTree(st, tree))
                    dst.Add(st);

                var members = t.GetMembers();
                for (int i = 0; i < members.Length; i++)
                {
                    if (members[i] is NamedTypeSymbol nested)
                        AddTypeAndNested(nested, tree, dst);
                }
            }
            static void VisitNs(
                NamespaceSymbol ns,
                SyntaxTree tree,
                List<SourceNamedTypeSymbol> dst)
            {
                var types = ns.GetTypeMembers();
                for (int i = 0; i < types.Length; i++)
                    AddTypeAndNested(types[i], tree, dst);
                var nss = ns.GetNamespaceMembers();
                for (int i = 0; i < nss.Length; i++)
                    VisitNs(nss[i], tree, dst);
            }
            var list = new List<SourceNamedTypeSymbol>();
            VisitNs(moduleGlobalNamespace, tree, list);
            for (int ti = 0; ti < list.Count; ti++)
            {
                var members = list[ti].GetMembers();
                for (int i = 0; i < members.Length; i++)
                {
                    if (members[i] is SynthesizedConstructorSymbol ctor && !ctor.IsStatic)
                        yield return ctor;
                }
            }
        }
        private static IEnumerable<MethodSymbol> EnumerateSynthesizedStaticCctorsInTree(NamespaceSymbol moduleGlobalNamespace, SyntaxTree tree)
        {
            static bool IsDeclaredInTree(SourceNamedTypeSymbol t, SyntaxTree tree)
            {
                var refs = t.DeclaringSyntaxReferences;
                if (refs.IsDefaultOrEmpty) return false;
                for (int i = 0; i < refs.Length; i++)
                    if (ReferenceEquals(refs[i].SyntaxTree, tree))
                        return true;
                return false;
            }

            static void AddTypeAndNested(NamedTypeSymbol t, SyntaxTree tree, List<SourceNamedTypeSymbol> dst)
            {
                if (t is SourceNamedTypeSymbol st && IsDeclaredInTree(st, tree))
                    dst.Add(st);

                var mem = t.GetMembers();
                for (int i = 0; i < mem.Length; i++)
                    if (mem[i] is NamedTypeSymbol nested)
                        AddTypeAndNested(nested, tree, dst);
            }

            static void VisitNs(NamespaceSymbol ns, SyntaxTree tree, List<SourceNamedTypeSymbol> dst)
            {
                var types = ns.GetTypeMembers();
                for (int i = 0; i < types.Length; i++)
                    AddTypeAndNested(types[i], tree, dst);

                var nss = ns.GetNamespaceMembers();
                for (int i = 0; i < nss.Length; i++)
                    VisitNs(nss[i], tree, dst);
            }

            var list = new List<SourceNamedTypeSymbol>();
            VisitNs(moduleGlobalNamespace, tree, list);

            for (int ti = 0; ti < list.Count; ti++)
            {
                var members = list[ti].GetMembers();
                for (int i = 0; i < members.Length; i++)
                {
                    if (members[i] is MethodSymbol ms &&
                        ms.IsStatic &&
                        ms.Parameters.Length == 0 &&
                        ms.Name == ".cctor" &&
                        (ms.DeclaringSyntaxReferences.IsDefaultOrEmpty))
                    {
                        yield return ms;
                    }
                }
            }
        }
    }
    /// <summary>Captures namespaces, aliases, and static types visible in one scope</summary>
    internal sealed class Imports
    {
        public static readonly Imports Empty = new Imports(
         containers: ImmutableArray<Symbol>.Empty,
         aliases: ImmutableDictionary<string, AliasSymbol>.Empty.WithComparers(StringComparer.Ordinal),
         staticTypes: ImmutableArray<NamedTypeSymbol>.Empty);
        /// <summary>Imported namespaces and named types</summary>
        public ImmutableArray<Symbol> Containers { get; }
        public ImmutableDictionary<string, AliasSymbol> Aliases { get; }
        public ImmutableArray<NamedTypeSymbol> StaticTypes { get; }

        public Imports(
            ImmutableArray<Symbol> containers,
            ImmutableDictionary<string, AliasSymbol> aliases,
            ImmutableArray<NamedTypeSymbol> staticTypes)
        {
            Containers = containers.IsDefault ? ImmutableArray<Symbol>.Empty : containers;
            Aliases = aliases ?? ImmutableDictionary<string, AliasSymbol>.Empty.WithComparers(StringComparer.Ordinal);
            StaticTypes = staticTypes.IsDefault ? ImmutableArray<NamedTypeSymbol>.Empty : staticTypes;
        }

        public bool TryGetAlias(string name, out AliasSymbol? alias)
            => Aliases.TryGetValue(name, out alias);
    }
    /// <summary>Maps source scopes and containing symbols to their visible imports</summary>
    internal sealed class ImportScopeMap
    {
        private readonly ImmutableArray<(TextSpan Span, Imports Imports)> _scopes;

        public Imports RootImports { get; }

        public ImportScopeMap(
            Imports rootImports,
            ImmutableArray<(TextSpan Span, Imports Imports)> scopes)
        {
            RootImports = rootImports ?? throw new ArgumentNullException(nameof(rootImports));
            _scopes = scopes.IsDefault ? ImmutableArray<(TextSpan Span, Imports Imports)>.Empty : scopes;
        }

        public Imports GetImportsForPosition(int position)
        {
            // Select the smallest scope containing the position
            Imports best = RootImports;
            int bestLen = int.MaxValue;

            for (int i = 0; i < _scopes.Length; i++)
            {
                var (span, imports) = _scopes[i];

                if (position < span.Start || position >= span.End)
                    continue;

                int len = span.Length;
                if (len < bestLen)
                {
                    bestLen = len;
                    best = imports;
                }
            }

            return best;
        }

        public Imports GetImportsForSymbol(Symbol containingSymbol)
        {
            if (containingSymbol is null)
                return RootImports;

            var refs = containingSymbol.DeclaringSyntaxReferences;
            if (refs.IsDefaultOrEmpty)
                return RootImports;

            var node = refs[0].Node;
            return GetImportsForPosition(node.Span.Start);
        }

        public Imports GetImportsForNode(SyntaxNode node)
        {
            if (node is null)
                return RootImports;

            return GetImportsForPosition(node.Span.Start);
        }
    }
    /// <summary>Links a declaration to its syntax tree and syntax node</summary>
    public readonly struct SyntaxReference
    {
        public readonly SyntaxTree SyntaxTree;
        public readonly SyntaxNode Node;

        public SyntaxReference(SyntaxTree syntaxTree, SyntaxNode node)
        {
            SyntaxTree = syntaxTree;
            Node = node;
        }
    }
    /// <summary>Reports the selected symbol and alternative resolution candidates</summary>
    public readonly struct SymbolInfo
    {
        /// <summary>Best symbol selected by resolution</summary>
        public readonly Symbol? Symbol;
        /// <summary>Alternative symbols considered by resolution</summary>
        public readonly ImmutableArray<Symbol> CandidateSymbols;
        /// <summary>Reason no unique usable symbol was selected</summary>
        public readonly CandidateReason CandidateReason;

        public SymbolInfo(Symbol? symbol, ImmutableArray<Symbol> candidates, CandidateReason reason)
        {
            Symbol = symbol;
            CandidateSymbols = candidates;
            CandidateReason = reason;
        }

        public bool IsEmpty => Symbol is null && CandidateSymbols.IsDefaultOrEmpty;
        public static SymbolInfo None => new(null, ImmutableArray<Symbol>.Empty, CandidateReason.None);
    }
    /// <summary>Reports an expression type before and after contextual conversion</summary>
    public readonly struct TypeInfo
    {
        public readonly TypeSymbol? Type;
        /// <summary>Type after contextual conversion</summary>
        public readonly TypeSymbol? ConvertedType;
        public TypeInfo(TypeSymbol? type, TypeSymbol? convertedType)
        {
            Type = type;
            ConvertedType = convertedType;
        }
    }




    /// <summary>Provides semantic queries for one syntax tree</summary>
    public abstract class SemanticModel
    {
        public Compilation Compilation { get; }
        public SyntaxTree SyntaxTree { get; }
        public bool IgnoresAccessibility { get; }

        protected SemanticModel(Compilation compilation, SyntaxTree tree, bool ignoresAccessibility)
        {
            Compilation = compilation;
            SyntaxTree = tree;
            IgnoresAccessibility = ignoresAccessibility;
        }

        /// <summary>Returns diagnostics produced while binding this syntax tree</summary>
        public abstract ImmutableArray<Diagnostic> GetDiagnostics(TextSpan? span = null, CancellationToken cancellationToken = default);

        /// <summary>Returns the symbol declared by the given syntax node</summary>
        public abstract Symbol? GetDeclaredSymbol(SyntaxNode declaration, CancellationToken cancellationToken = default);

        /// <summary>Returns symbol resolution results for the given syntax node</summary>
        public abstract SymbolInfo GetSymbolInfo(SyntaxNode node, CancellationToken cancellationToken = default);

        /// <summary>Returns the alias referenced by the given name</summary>
        public abstract Symbol? GetAliasInfo(NameSyntax nameSyntax, CancellationToken cancellationToken = default);

        /// <summary>Returns the natural and converted types of an expression</summary>
        public abstract TypeInfo GetTypeInfo(ExpressionSyntax expr, CancellationToken cancellationToken = default);

        /// <summary>Returns the compile-time value of an expression when available</summary>
        public abstract Optional<object> GetConstantValue(ExpressionSyntax expr, CancellationToken cancellationToken = default);

        /// <summary>Returns the conversion applied to an expression</summary>
        public abstract Conversion GetConversion(ExpressionSyntax expr, CancellationToken cancellationToken = default);

        /// <summary>Returns the symbol containing the source position</summary>
        public abstract Symbol? GetEnclosingSymbol(int position, CancellationToken cancellationToken = default);

        /// <summary>Returns symbols visible at the source position</summary>
        public abstract ImmutableArray<Symbol> LookupSymbols(int position, string? name = null, CancellationToken cancellationToken = default);

        /// <summary>Returns the bound node associated with syntax</summary>
        internal abstract BoundNode GetBoundNode(SyntaxNode node, CancellationToken cancellationToken = default);
    }
    /// <summary>Records bound nodes and declarations associated with syntax</summary>
    public interface IBindingRecorder
    {
        void RecordBound(SyntaxNode syntax, BoundNode bound);
        void RecordDeclared(SyntaxNode syntax, Symbol symbol);
    }
    /// <summary>Binds source on demand and caches semantic query results</summary>
    internal sealed class SourceSemanticModel : SemanticModel, IBindingRecorder
    {
        private readonly Dictionary<SyntaxNode, BoundNode> _boundNodeCache = new();
        private readonly Dictionary<SyntaxNode, Symbol> _declaredSymbolCache = new();
        private ImmutableArray<Diagnostic>? _diagnosticsCache;
        void IBindingRecorder.RecordBound(SyntaxNode syntax, BoundNode bound)
        => _boundNodeCache[syntax] = bound;

        void IBindingRecorder.RecordDeclared(SyntaxNode syntax, Symbol symbol)
            => _declaredSymbolCache[syntax] = symbol;
        public SourceSemanticModel(Compilation compilation, SyntaxTree tree, bool ignoresAccessibility)
            : base(compilation, tree, ignoresAccessibility)
        {
        }
        public override ImmutableArray<Diagnostic> GetDiagnostics(TextSpan? span = null, CancellationToken cancellationToken = default)
        {
            EnsureBoundTreeFor(SyntaxTree.Root, cancellationToken);
            return _diagnosticsCache ?? ImmutableArray<Diagnostic>.Empty;
        }
        public override Symbol? GetDeclaredSymbol(SyntaxNode declaration, CancellationToken cancellationToken = default)
        {
            if (_declaredSymbolCache.TryGetValue(declaration, out var s))
                return s;

            if (Compilation.DeclaredSymbolsByTree.TryGetValue(SyntaxTree, out var map) &&
                map.TryGetValue(declaration, out var declSym))
            {
                return declSym;
            }

            return null;
        }
        public override SymbolInfo GetSymbolInfo(SyntaxNode node, CancellationToken cancellationToken = default)
        {
            if (node is ExpressionSyntax es)
            {
                var b = GetBoundNode(es, cancellationToken);

                while (b is BoundConversionExpression conv)
                    b = conv.Operand;

                switch (b)
                {
                    case BoundLocalExpression le:
                        return new SymbolInfo(le.Local, ImmutableArray<Symbol>.Empty, CandidateReason.None);

                    case BoundParameterExpression pe:
                        return new SymbolInfo(pe.Parameter, ImmutableArray<Symbol>.Empty, CandidateReason.None);

                    case BoundCallExpression call:
                        return new SymbolInfo(call.Method, ImmutableArray<Symbol>.Empty, CandidateReason.None);

                    case BoundMemberAccessExpression ma:
                        return new SymbolInfo(ma.Member, ImmutableArray<Symbol>.Empty, CandidateReason.None);

                    case BoundMethodGroupExpression mg:
                        {
                            var candidates = mg.Methods.Cast<Symbol>().ToImmutableArray();
                            return new SymbolInfo(
                                mg.Methods.Length == 1 ? mg.Methods[0] : null,
                                candidates,
                                candidates.IsDefaultOrEmpty ? CandidateReason.None : CandidateReason.OverloadResolutionFailure);
                        }

                    case BoundLabelExpression l:
                        return new SymbolInfo(l.Label, ImmutableArray<Symbol>.Empty, CandidateReason.None);

                    case BoundObjectCreationExpression oc when oc.ConstructorOpt is not null:
                        return new SymbolInfo(oc.ConstructorOpt, ImmutableArray.Create<Symbol>(oc.ConstructorOpt), CandidateReason.None);
                }

            }

            return SymbolInfo.None;
        }

        public override Symbol? GetAliasInfo(NameSyntax nameSyntax, CancellationToken cancellationToken = default)
        {
            return null;
        }

        public override TypeInfo GetTypeInfo(ExpressionSyntax expr, CancellationToken cancellationToken = default)
        {
            var b = GetBoundNode(expr, cancellationToken);
            if (b is not BoundExpression be)
                return new TypeInfo(type: null, convertedType: null);

            if (be is BoundMethodGroupExpression)
                return new TypeInfo(type: null, convertedType: null);

            if (be is BoundConversionExpression conv)
                return new TypeInfo(type: conv.Operand.Type, convertedType: conv.Type);

            if (be is BoundFixedInitializerExpression fixedInit)
                return new TypeInfo(type: fixedInit.Expression.Type, convertedType: fixedInit.Type);

            return new TypeInfo(type: be.Type, convertedType: be.Type);
        }

        public override Optional<object> GetConstantValue(ExpressionSyntax expr, CancellationToken cancellationToken = default)
        {
            var b = GetBoundNode(expr, cancellationToken);
            if (b is BoundConversionExpression conv)
            {
                if (expr is CastExpressionSyntax)
                    return conv.ConstantValueOpt;

                return conv.Operand.ConstantValueOpt;
            }

            return b is BoundExpression be ? be.ConstantValueOpt : Optional<object>.None;
        }

        public override Conversion GetConversion(ExpressionSyntax expr, CancellationToken cancellationToken = default)
        {
            var b = GetBoundNode(expr, cancellationToken);
            if (b is BoundConversionExpression conv)
                return conv.Conversion;

            if (b is BoundFixedInitializerExpression fixedInit)
                return fixedInit.ElementPointerConversion;

            if (b is BoundMethodGroupExpression)
                return new Conversion(ConversionKind.None);

            if (b is BoundExpression be && be.Type is not null)
                return new Conversion(ConversionKind.Identity);

            return new Conversion(ConversionKind.None);
        }

        public override Symbol? GetEnclosingSymbol(int position, CancellationToken cancellationToken = default)
        {
            return null;
        }

        public override ImmutableArray<Symbol> LookupSymbols(int position, string? name = null, CancellationToken cancellationToken = default)
        {
            return ImmutableArray<Symbol>.Empty;
        }

        internal override BoundNode GetBoundNode(SyntaxNode node, CancellationToken cancellationToken = default)
        {
            if (_boundNodeCache.TryGetValue(node, out var b))
                return b;

            EnsureBoundTreeFor(node, cancellationToken);

            if (_boundNodeCache.TryGetValue(node, out b))
                return b;

            throw new KeyNotFoundException($"No bound node for syntax: {node.Kind}");

        }
        private void EnsureBoundTreeFor(SyntaxNode node, CancellationToken ct)
        {
            if (_diagnosticsCache != null) return;

            var bag = new DiagnosticBag();
            var recorder = (IBindingRecorder)this;

            var importScopeMap = ImportsBuilder.BuildImportScopeMap(Compilation, SyntaxTree, recorder, bag);
            var typeBinder = new TypeBinder(parent: null, flags: BinderFlags.None, compilation: Compilation, importScopeMap: importScopeMap);

            // Bind top-level statements when present
            var entryPoint = Compilation.EntryPoint;
            var hasTopLevel = SyntaxTree.Root.Members.Any(m => m is GlobalStatementSyntax);

            if (entryPoint != null && hasTopLevel)
            {
                var binder = new LocalScopeBinder(
                    parent: typeBinder,
                    flags: BinderFlags.InMethod,
                    containing: entryPoint);

                var ctx = new BindingContext(Compilation, this, entryPoint, recorder);
                var stmtSyntaxes = ImmutableArray.CreateBuilder<StatementSyntax>();
                foreach (var m in SyntaxTree.Root.Members)
                {
                    if (m is GlobalStatementSyntax gs)
                        stmtSyntaxes.Add(gs.Statement);
                }
                binder.PredeclareLocalFunctionsInStatementList(stmtSyntaxes.ToImmutable(), ctx, bag);
                var stmts = ImmutableArray.CreateBuilder<BoundStatement>();
                foreach (var m in SyntaxTree.Root.Members)
                {
                    if (m is GlobalStatementSyntax gs)
                    {
                        var bound = binder.BindStatement(gs.Statement, ctx, bag);
                        recorder.RecordBound(gs, bound);
                        stmts.Add(bound);
                    }
                }
                binder.ReportControlFlowDiagnostics(ctx, bag);
                binder.DeclareLocalFunctionDelegates(stmts, SyntaxTree.Root);
                var bodyStmt = new BoundStatementList(SyntaxTree.Root, stmts.ToImmutable());
                var topLevelBody = new BoundMethodBody(SyntaxTree.Root, entryPoint, bodyStmt);

                var root = new BoundCompilationUnit(SyntaxTree.Root, ImmutableArray<BoundStatement>.Empty, topLevelBody);
                recorder.RecordBound(SyntaxTree.Root, root);
            }
            else
            {
                var root = new BoundCompilationUnit(SyntaxTree.Root, ImmutableArray<BoundStatement>.Empty);
                recorder.RecordBound(SyntaxTree.Root, root);
            }
            // Bind bodies of declared methods and constructors
            if (Compilation.DeclaredSymbolsByTree.TryGetValue(SyntaxTree, out var declMap))
            {
                foreach (var kv in declMap)
                {
                    if (kv.Key is MethodDeclarationSyntax md && kv.Value is MethodSymbol ms)
                    {
                        BindMethodLikeBody(md, md.Body, md.ExpressionBody, ms, typeBinder, recorder, bag);
                    }
                    else if (kv.Key is ConstructorDeclarationSyntax cd && kv.Value is MethodSymbol ctor)
                    {
                        BindMethodLikeBody(cd, cd.Body, cd.ExpressionBody, ctor, typeBinder, recorder, bag);
                    }
                    else if (kv.Key is DestructorDeclarationSyntax dd && kv.Value is MethodSymbol finalizer)
                    {
                        BindMethodLikeBody(dd, dd.Body, dd.ExpressionBody, finalizer, typeBinder, recorder, bag);
                    }
                    else if (kv.Key is PropertyDeclarationSyntax pd && kv.Value is PropertySymbol prop)
                    {
                        BindPropertyBodies(pd, prop, typeBinder, recorder, bag);
                    }
                    else if (kv.Key is EventDeclarationSyntax eds && kv.Value is EventSymbol declaredEvent)
                    {
                        BindEventBodies(eds, declaredEvent, typeBinder, recorder, bag);
                    }
                    else if (kv.Key is OperatorDeclarationSyntax od && kv.Value is MethodSymbol opMethod)
                    {
                        BindMethodLikeBody(od, od.Body, od.ExpressionBody, opMethod, typeBinder, recorder, bag);
                    }
                    else if (kv.Key is ConversionOperatorDeclarationSyntax cod && kv.Value is MethodSymbol convMethod)
                    {
                        BindMethodLikeBody(cod, cod.Body, cod.ExpressionBody, convMethod, typeBinder, recorder, bag);
                    }
                    else if (kv.Key is IndexerDeclarationSyntax ids && kv.Value is PropertySymbol idxProp)
                    {
                        BindIndexerBodies(ids, idxProp, typeBinder, recorder, bag);
                    }
                }
            }
            foreach (var record in RecordBinder.GetRecords(Compilation).Where(r => ReferenceEquals(r.Tree, SyntaxTree)))
                RecordBinder.BindBodies(Compilation, record, this, typeBinder, recorder, bag);
            _diagnosticsCache = bag.ToImmutable();
        }
        private static bool HasModifier(SyntaxTokenList modifiers, SyntaxKind kind)
        {
            foreach (var t in modifiers)
                if (t.Kind == kind)
                    return true;
            return false;
        }

        private void BindEventBodies(
            EventDeclarationSyntax eventSyntax,
            EventSymbol declaredEvent,
            TypeBinder typeBinder,
            IBindingRecorder recorder,
            DiagnosticBag diagnostics)
        {
            bool isUnsafe = HasModifier(eventSyntax.Modifiers, SyntaxKind.UnsafeKeyword);
            foreach (AccessorDeclarationSyntax accessor in eventSyntax.AccessorList.Accessors)
            {
                if (accessor.Kind is not (SyntaxKind.AddAccessorDeclaration or SyntaxKind.RemoveAccessorDeclaration))
                    continue;

                BindAccessorBody(
                    ownerSyntax: accessor,
                    isUnsafeRegion: isUnsafe,
                    body: accessor.Body,
                    exprBody: accessor.ExpressionBody,
                    method: accessor.Kind == SyntaxKind.AddAccessorDeclaration ? declaredEvent.AddMethod : declaredEvent.RemoveMethod,
                    typeBinder: typeBinder,
                    recorder: recorder,
                    diagnostics: diagnostics);
            }
        }

        private void BindPropertyBodies(
            PropertyDeclarationSyntax propertySyntax,
            PropertySymbol property,
            TypeBinder typeBinder,
            IBindingRecorder recorder,
            DiagnosticBag diagnostics)
        {
            if (propertySyntax.ExpressionBody is not null)
            {
                if (property.GetMethod is MethodSymbol getMethod)
                {
                    BindAccessorBody(
                        ownerSyntax: propertySyntax,
                        isUnsafeRegion: HasModifier(propertySyntax.Modifiers, SyntaxKind.UnsafeKeyword),
                        body: null,
                        exprBody: propertySyntax.ExpressionBody,
                        method: getMethod,
                        typeBinder: typeBinder,
                        recorder: recorder,
                        diagnostics: diagnostics);
                }
                return;
            }

            var accessorList = propertySyntax.AccessorList;
            if (accessorList is null)
                return;

            var isUnsafe = HasModifier(propertySyntax.Modifiers, SyntaxKind.UnsafeKeyword);
            var backingField = (property is SourcePropertySymbol sp) ? sp.BackingFieldOpt : null;
            for (int i = 0; i < accessorList.Accessors.Count; i++)
            {
                var acc = accessorList.Accessors[i];

                switch (acc.Kind)
                {
                    case SyntaxKind.GetAccessorDeclaration:
                        if (property.GetMethod is MethodSymbol getMethod)
                        {
                            if (acc.Body != null || acc.ExpressionBody != null)
                            {
                                BindAccessorBody(
                                    ownerSyntax: acc,
                                    isUnsafeRegion: isUnsafe,
                                    body: acc.Body,
                                    exprBody: acc.ExpressionBody,
                                    method: getMethod,
                                    typeBinder: typeBinder,
                                    recorder: recorder,
                                    diagnostics: diagnostics);
                            }
                            else if (backingField is not null)
                            {
                                BindAutoPropertyAccessorBody(
                                    propertySyntax: propertySyntax,
                                    ownerSyntax: acc,
                                    isUnsafeRegion: isUnsafe,
                                    method: getMethod,
                                    typeBinder: typeBinder,
                                    recorder: recorder,
                                    diagnostics: diagnostics,
                                    backingField: backingField,
                                    isGetter: true);
                            }
                        }
                        break;

                    case SyntaxKind.SetAccessorDeclaration:
                    case SyntaxKind.InitAccessorDeclaration:
                        if (property.SetMethod is MethodSymbol setMethod)
                        {
                            if (acc.Body != null || acc.ExpressionBody != null)
                            {
                                BindAccessorBody(
                                    ownerSyntax: acc,
                                    isUnsafeRegion: isUnsafe,
                                    body: acc.Body,
                                    exprBody: acc.ExpressionBody,
                                    method: setMethod,
                                    typeBinder: typeBinder,
                                    recorder: recorder,
                                    diagnostics: diagnostics);
                            }
                            else if (backingField is not null)
                            {
                                BindAutoPropertyAccessorBody(
                                    propertySyntax: propertySyntax,
                                    ownerSyntax: acc,
                                    isUnsafeRegion: isUnsafe,
                                    method: setMethod,
                                    typeBinder: typeBinder,
                                    recorder: recorder,
                                    diagnostics: diagnostics,
                                    backingField: backingField,
                                    isGetter: false);
                            }
                        }
                        break;
                }
            }
        }
        private void BindAutoPropertyAccessorBody(
            PropertyDeclarationSyntax propertySyntax,
            SyntaxNode ownerSyntax,
            bool isUnsafeRegion,
            MethodSymbol method,
            TypeBinder typeBinder,
            IBindingRecorder recorder,
            DiagnosticBag diagnostics,
            FieldSymbol backingField,
            bool isGetter)
        {
            var ctx = new BindingContext(Compilation, this, method, recorder);
            var flags = BinderFlags.InMethod;
            if (isUnsafeRegion)
                flags |= BinderFlags.UnsafeRegion;
            var binder = new LocalScopeBinder(parent: typeBinder, flags: flags, containing: method);
            LocalScopeBinder.ValidateAsyncSignature(method, ownerSyntax, ctx, diagnostics);
            BoundExpression? receiver = null;
            if (!backingField.IsStatic)
            {
                if (method.ContainingSymbol is not NamedTypeSymbol containingType)
                    return;
                receiver = new BoundThisExpression(new ThisExpressionSyntax(default), containingType);
            }
            BoundMemberAccessExpression FieldAccess(bool isLValue)
                => new BoundMemberAccessExpression(
                    syntax: new ThisExpressionSyntax(default),
                    receiverOpt: receiver,
                    member: backingField,
                    type: backingField.Type,
                    isLValue: isLValue,
                    constantValueOpt: Optional<object>.None);
            if (isGetter)
            {
                var stmts = ImmutableArray.CreateBuilder<BoundStatement>(initialCapacity: 4);
                var fieldRead2 = FieldAccess(isLValue: false);
                stmts.Add(new BoundReturnStatement(ownerSyntax, fieldRead2));

                var body = new BoundBlockStatement(ownerSyntax, stmts.ToImmutable());
                recorder.RecordBound(ownerSyntax, new BoundMethodBody(ownerSyntax, method, body));
                return;
            }
            // Store the setter value in the backing field
            if (method.Parameters.Length != 1)
                return;

            var valueExpr = new BoundParameterExpression(ownerSyntax, method.Parameters[0]);
            var assignExpr = new BoundAssignmentExpression(ownerSyntax, FieldAccess(isLValue: true), valueExpr);
            var setBody = new BoundBlockStatement(ownerSyntax,
                ImmutableArray.Create<BoundStatement>(new BoundExpressionStatement(ownerSyntax, assignExpr)));
            recorder.RecordBound(ownerSyntax, new BoundMethodBody(ownerSyntax, method, setBody));
        }
        private void BindAccessorBody(
            SyntaxNode ownerSyntax,
            bool isUnsafeRegion,
            BlockSyntax? body,
            ArrowExpressionClauseSyntax? exprBody,
            MethodSymbol method,
            TypeBinder typeBinder,
            IBindingRecorder recorder,
            DiagnosticBag diagnostics)
        {
            if (body == null && exprBody == null)
                return;

            var ctx = new BindingContext(Compilation, this, method, recorder);
            var flags = BinderFlags.InMethod;
            if (isUnsafeRegion)
                flags |= BinderFlags.UnsafeRegion;

            var binder = new LocalScopeBinder(parent: typeBinder, flags: flags, containing: method);
            LocalScopeBinder.ValidateAsyncSignature(method, ownerSyntax, ctx, diagnostics);

            BoundStatement boundBody;

            if (body != null)
            {
                boundBody = binder.BindStatement(body, ctx, diagnostics);
                binder.ReportControlFlowDiagnostics(ctx, diagnostics, boundBody, ownerSyntax);
            }
            else
            {
                ExpressionSyntax bodyExpression = exprBody!.Expression;
                TypeSymbol bodyReturnType = LocalScopeBinder.GetBodyReturnType(method, ctx.Compilation);
                if (bodyReturnType.SpecialType == SpecialType.System_Void)
                {
                    boundBody = binder.BindVoidExpressionBody(exprBody, bodyExpression, ctx, diagnostics);
                    recorder.RecordBound(exprBody, boundBody);
                }
                else
                {
                    BoundExpression expr = binder.BindExpression(bodyExpression, ctx, diagnostics);
                    expr = binder.ApplyConversion(
                        exprSyntax: exprBody.Expression,
                        expr: expr,
                        targetType: bodyReturnType,
                        diagnosticNode: exprBody,
                        context: ctx,
                        diagnostics: diagnostics,
                        requireImplicit: true);

                    var ret = new BoundReturnStatement(exprBody, expr);
                    recorder.RecordBound(exprBody, ret);
                    boundBody = ret;
                }
            }
            var methodBody = new BoundMethodBody(ownerSyntax, method, boundBody);
            recorder.RecordBound(ownerSyntax, methodBody);
        }
        private void BindIndexerBodies(
            IndexerDeclarationSyntax indexerSyntax,
            PropertySymbol indexer,
            TypeBinder typeBinder,
            IBindingRecorder recorder,
            DiagnosticBag diagnostics)
        {
            if (indexerSyntax.ExpressionBody is not null)
            {
                if (indexer.GetMethod is MethodSymbol getMethod)
                {
                    BindAccessorBody(
                        ownerSyntax: indexerSyntax,
                        isUnsafeRegion: HasModifier(indexerSyntax.Modifiers, SyntaxKind.UnsafeKeyword),
                        body: null,
                        exprBody: indexerSyntax.ExpressionBody,
                        method: getMethod,
                        typeBinder: typeBinder,
                        recorder: recorder,
                        diagnostics: diagnostics);
                }
                return;
            }
            var accessorList = indexerSyntax.AccessorList;
            if (accessorList is null)
                return;

            var isUnsafe = HasModifier(indexerSyntax.Modifiers, SyntaxKind.UnsafeKeyword);
            for (int i = 0; i < accessorList.Accessors.Count; i++)
            {
                var acc = accessorList.Accessors[i];
                switch (acc.Kind)
                {
                    case SyntaxKind.GetAccessorDeclaration:
                        if (indexer.GetMethod is MethodSymbol getMethod && (acc.Body != null || acc.ExpressionBody != null))
                        {
                            BindAccessorBody(
                                ownerSyntax: acc,
                                isUnsafeRegion: isUnsafe,
                                body: acc.Body,
                                exprBody: acc.ExpressionBody,
                                method: getMethod,
                                typeBinder: typeBinder,
                                recorder: recorder,
                                diagnostics: diagnostics);
                        }
                        break;

                    case SyntaxKind.SetAccessorDeclaration:
                        if (indexer.SetMethod is MethodSymbol setMethod && (acc.Body != null || acc.ExpressionBody != null))
                        {
                            BindAccessorBody(
                                ownerSyntax: acc,
                                isUnsafeRegion: isUnsafe,
                                body: acc.Body,
                                exprBody: acc.ExpressionBody,
                                method: setMethod,
                                typeBinder: typeBinder,
                                recorder: recorder,
                                diagnostics: diagnostics);
                        }
                        break;
                }
            }
        }
        private void BindMethodLikeBody(
            SyntaxNode ownerSyntax,
            BlockSyntax? body,
            ArrowExpressionClauseSyntax? exprBody,
            MethodSymbol method,
            TypeBinder typeBinder,
            IBindingRecorder recorder,
            DiagnosticBag diagnostics)
        {
            if (body == null && exprBody == null)
                return;

            var ctx = new BindingContext(Compilation, this, method, recorder);
            var flags = BinderFlags.InMethod;
            if (ownerSyntax is ConstructorDeclarationSyntax)
                flags |= BinderFlags.InConstructor;
            if (HasUnsafeModifier(ownerSyntax))
                flags |= BinderFlags.UnsafeRegion;
            var binder = new LocalScopeBinder(parent: typeBinder, flags: flags, containing: method);
            LocalScopeBinder.ValidateAsyncSignature(method, ownerSyntax, ctx, diagnostics);
            BoundStatement? ctorInitializerStmt = null;
            if (ownerSyntax is ConstructorDeclarationSyntax ctorSyntax)
            {
                ctorInitializerStmt = binder.BindConstructorInitializer(ctorSyntax, ctx, diagnostics);
                RecordBinder.ValidateConstructor(ctorSyntax, method, ctorInitializerStmt, SyntaxTree, diagnostics);
                if (!method.IsStatic && method.ContainingSymbol is SourceNamedTypeSymbol type && type.PrimaryConstructorInfo is not null &&
                    ctorSyntax.Initializer?.ThisOrBaseKeyword.Kind != SyntaxKind.ThisKeyword)
                {
                    diagnostics.Add(new Diagnostic("CS8862", DiagnosticSeverity.Error,
                        "A constructor in a type with a primary constructor must delegate using 'this'.", new Location(SyntaxTree, ctorSyntax.Span)));
                }
            }
            BoundStatement boundBody;

            if (body != null)
            {
                boundBody = binder.BindStatement(body, ctx, diagnostics);
                binder.ReportControlFlowDiagnostics(ctx, diagnostics, boundBody, ownerSyntax);
            }
            else
            {
                ExpressionSyntax bodyExpression = exprBody!.Expression;
                TypeSymbol bodyReturnType = LocalScopeBinder.GetBodyReturnType(method, ctx.Compilation);
                if (bodyReturnType.SpecialType == SpecialType.System_Void)
                {
                    boundBody = binder.BindVoidExpressionBody(exprBody, bodyExpression, ctx, diagnostics);
                    recorder.RecordBound(exprBody, boundBody);
                }
                else
                {
                    BoundExpression expr = binder.BindExpression(bodyExpression, ctx, diagnostics);
                    expr = binder.ApplyConversion(
                        exprSyntax: exprBody.Expression,
                        expr: expr,
                        targetType: bodyReturnType,
                        diagnosticNode: exprBody,
                        context: ctx,
                        diagnostics: diagnostics,
                        requireImplicit: true);

                    var ret = new BoundReturnStatement(exprBody, expr);
                    recorder.RecordBound(exprBody, ret);
                    boundBody = ret;
                }
            }
            if (ctorInitializerStmt != null)
                boundBody = PrependStatement(boundBody, ctorInitializerStmt);
            if (ownerSyntax is DestructorDeclarationSyntax)
                boundBody = ChainBaseFinalizer(boundBody, method);
            var methodBody = new BoundMethodBody(ownerSyntax, method, boundBody);
            recorder.RecordBound(ownerSyntax, methodBody);
            static BoundStatement ChainBaseFinalizer(BoundStatement body, MethodSymbol finalizer)
            {
                if (finalizer.OverriddenMethod is not MethodSymbol baseFinalizer ||
                    finalizer.ContainingSymbol is not NamedTypeSymbol containingType ||
                    containingType.BaseType is not NamedTypeSymbol baseType ||
                    baseFinalizer.ContainingSymbol is not NamedTypeSymbol baseOwner ||
                    baseOwner.SpecialType == SpecialType.System_Object)
                {
                    return body;
                }

                var emptyBlock = new BlockSyntax(default, SyntaxList<StatementSyntax>.Empty, default);
                var trySyntax = new TryStatementSyntax(default, emptyBlock, SyntaxList<CatchClauseSyntax>.Empty, new FinallyClauseSyntax(default, emptyBlock));
                var receiver = new BoundBaseExpression(new BaseExpressionSyntax(default), containingType, baseType);
                var call = new BoundCallExpression(body.Syntax, receiver, baseFinalizer, ImmutableArray<BoundExpression>.Empty);
                var finallyBlock = new BoundBlockStatement(body.Syntax, ImmutableArray.Create<BoundStatement>(new BoundExpressionStatement(body.Syntax, call)));
                BoundBlockStatement tryBlock = body as BoundBlockStatement ?? new BoundBlockStatement(body.Syntax, ImmutableArray.Create(body));
                var tryStatement = new BoundTryStatement(trySyntax, tryBlock, ImmutableArray<BoundCatchBlock>.Empty, finallyBlock);

                return new BoundBlockStatement(body.Syntax, ImmutableArray.Create<BoundStatement>(tryStatement));
            }
            static BoundStatement PrependStatement(BoundStatement body, BoundStatement statement)
            {
                if (body is BoundBlockStatement block)
                {
                    var b = ImmutableArray.CreateBuilder<BoundStatement>(block.Statements.Length + 1);
                    b.Add(statement);
                    b.AddRange(block.Statements);
                    return new BoundBlockStatement(block.Syntax, b.ToImmutable());
                }
                return new BoundBlockStatement(body.Syntax, ImmutableArray.Create(statement, body));
            }
            static bool HasUnsafeModifier(SyntaxNode node)
            {
                SyntaxTokenList mods;
                switch (node)
                {
                    case MethodDeclarationSyntax m:
                        mods = m.Modifiers;
                        break;
                    case ConstructorDeclarationSyntax c:
                        mods = c.Modifiers;
                        break;
                    case DestructorDeclarationSyntax d:
                        mods = d.Modifiers;
                        break;
                    case OperatorDeclarationSyntax o:
                        mods = o.Modifiers;
                        break;
                    case ConversionOperatorDeclarationSyntax co:
                        mods = co.Modifiers;
                        break;
                    default:
                        return false;
                }

                foreach (var t in mods)
                    if (t.Kind == SyntaxKind.UnsafeKeyword)
                        return true;

                return false;
            }
        }
    }
    /// <summary>Builds lexical import scopes from using directives</summary>
    internal static class ImportsBuilder
    {
        public static ImportScopeMap BuildImportScopeMap(
            Compilation compilation,
            SyntaxTree tree,
            IBindingRecorder recorder,
            DiagnosticBag diagnostics)
        {
            var compilationLevel = BuildCompilationLevelImports(compilation, tree, recorder, diagnostics);

            var rootImports = ApplyUsingDirectives(
                compilation: compilation,
                tree: tree,
                usings: tree.Root.Usings,
                baseImports: compilationLevel,
                recorder: recorder,
                diagnostics: diagnostics,
                allowGlobalUsing: true,
                includeGlobalDirectives: false);

            var scopes = new List<(TextSpan Span, Imports Imports)>();

            var members = tree.Root.Members;
            for (int i = 0; i < members.Count; i++)
            {
                if (members[i] is BaseNamespaceDeclarationSyntax ns)
                    BuildNamespaceScopes(compilation, tree, ns, rootImports, recorder, diagnostics, scopes);
            }

            var b = ImmutableArray.CreateBuilder<(TextSpan Span, Imports Imports)>(scopes.Count);
            for (int i = 0; i < scopes.Count; i++)
                b.Add(scopes[i]);

            return new ImportScopeMap(rootImports, b.ToImmutable());
        }
        private static void BuildNamespaceScopes(
            Compilation compilation,
            SyntaxTree tree,
            BaseNamespaceDeclarationSyntax ns,
            Imports parentImports,
            IBindingRecorder recorder,
            DiagnosticBag diagnostics,
            List<(TextSpan Span, Imports Imports)> scopes)
        {
            var nsImports = ApplyUsingDirectives(
                compilation: compilation,
                tree: tree,
                usings: ns.Usings,
                baseImports: parentImports,
                recorder: recorder,
                diagnostics: diagnostics,
                allowGlobalUsing: false,
                includeGlobalDirectives: false);

            scopes.Add((ns.Span, nsImports));

            var members = ns.Members;
            for (int i = 0; i < members.Count; i++)
            {
                if (members[i] is BaseNamespaceDeclarationSyntax inner)
                    BuildNamespaceScopes(compilation, tree, inner, nsImports, recorder, diagnostics, scopes);
            }
        }
        private static Imports BuildCompilationLevelImports(
            Compilation compilation,
            SyntaxTree requestingTree,
            IBindingRecorder recorder,
            DiagnosticBag diagnostics)
        {
            var baseImports = CreateImplicitImports(compilation);

            var containers = baseImports.Containers.ToBuilder();
            var aliases = baseImports.Aliases.ToBuilder();
            var staticTypes = baseImports.StaticTypes.ToBuilder();

            var seenGlobalAliases = new HashSet<string>(StringComparer.Ordinal);

            var trees = compilation.SyntaxTrees;
            for (int ti = 0; ti < trees.Length; ti++)
            {
                var tree = trees[ti];
                var usings = tree.Root.Usings;

                for (int ui = 0; ui < usings.Count; ui++)
                {
                    var u = usings[ui];
                    bool isGlobal = u.GlobalKeyword.Span.Length != 0;
                    if (!isGlobal)
                        continue;

                    ApplyOneUsingDirective(
                        compilation: compilation,
                        tree: tree,
                        usingDirective: u,
                        containers: containers,
                        aliases: aliases,
                        staticTypes: staticTypes,
                        recorder: ReferenceEquals(tree, requestingTree) ? recorder : null,
                        diagnostics: diagnostics,
                        allowGlobalUsing: true,
                        includeGlobalDirectives: true,
                        seenAliasesInCurrentScope: seenGlobalAliases);
                }
            }

            return new Imports(containers.ToImmutable(), aliases.ToImmutable(), staticTypes.ToImmutable());
        }
        private static Imports CreateImplicitImports(Compilation compilation)
        {
            var containers = ImmutableArray.CreateBuilder<Symbol>();
            var aliases = ImmutableDictionary.CreateBuilder<string, AliasSymbol>(StringComparer.Ordinal);
            var staticTypes = ImmutableArray.CreateBuilder<NamedTypeSymbol>();

            AddImplicitUsing(compilation, containers, "System");
            AddImplicitUsing(compilation, containers, "System.Numerics");
            AddImplicitUsing(compilation, containers, "System.Collections");
            AddImplicitUsing(compilation, containers, "System.Collections.Generic");
            AddImplicitUsing(compilation, containers, "System.Runtime.CompilerServices");

            return new Imports(containers.ToImmutable(), aliases.ToImmutable(), staticTypes.ToImmutable());
        }
        private static Imports ApplyUsingDirectives(
            Compilation compilation,
            SyntaxTree tree,
            SyntaxList<UsingDirectiveSyntax> usings,
            Imports baseImports,
            IBindingRecorder recorder,
            DiagnosticBag diagnostics,
            bool allowGlobalUsing,
            bool includeGlobalDirectives)
        {
            var containers = baseImports.Containers.ToBuilder();
            var aliases = baseImports.Aliases.ToBuilder();
            var staticTypes = baseImports.StaticTypes.ToBuilder();

            var seenAliasesInThisScope = new HashSet<string>(StringComparer.Ordinal);

            for (int i = 0; i < usings.Count; i++)
            {
                ApplyOneUsingDirective(
                    compilation: compilation,
                    tree: tree,
                    usingDirective: usings[i],
                    containers: containers,
                    aliases: aliases,
                    staticTypes: staticTypes,
                    recorder: recorder,
                    diagnostics: diagnostics,
                    allowGlobalUsing: allowGlobalUsing,
                    includeGlobalDirectives: includeGlobalDirectives,
                    seenAliasesInCurrentScope: seenAliasesInThisScope);
            }

            return new Imports(containers.ToImmutable(), aliases.ToImmutable(), staticTypes.ToImmutable());
        }
        private static void ApplyOneUsingDirective(
            Compilation compilation,
            SyntaxTree tree,
            UsingDirectiveSyntax usingDirective,
            ImmutableArray<Symbol>.Builder containers,
            ImmutableDictionary<string, AliasSymbol>.Builder aliases,
            ImmutableArray<NamedTypeSymbol>.Builder staticTypes,
            IBindingRecorder? recorder,
            DiagnosticBag diagnostics,
            bool allowGlobalUsing,
            bool includeGlobalDirectives,
            HashSet<string> seenAliasesInCurrentScope)
        {
            bool isGlobal = usingDirective.GlobalKeyword.Span.Length != 0;

            if (isGlobal && !allowGlobalUsing)
            {
                diagnostics.Add(new Diagnostic(
                    "CN_USING_GLOBAL001",
                    DiagnosticSeverity.Error,
                    "The 'global using' directive is only permitted at the compilation unit level.",
                    new Location(tree, usingDirective.Span)));
                return;
            }

            if (isGlobal && !includeGlobalDirectives)
            {
                // Global directives were processed at compilation scope
                return;
            }

            bool isStatic = usingDirective.StaticKeyword.Span.Length != 0;

            if (isStatic && usingDirective.Alias != null)
            {
                diagnostics.Add(new Diagnostic(
                    "CN_USING_STATIC_ALIAS001",
                    DiagnosticSeverity.Error,
                    "A 'using static' directive cannot declare an alias.",
                    new Location(tree, usingDirective.Span)));
                return;
            }

            var importedContainersSnapshot = containers.ToImmutable();
            var aliasesSnapshot = aliases.ToImmutable();

            if (usingDirective.Name is null)
                return;

            var target = ResolveNamespaceOrType(
                compilation,
                usingDirective.Name,
                importedContainersSnapshot,
                aliasesSnapshot,
                diagnostics,
                tree);

            if (target is null)
                return;

            if (isStatic)
            {
                if (target is not NamedTypeSymbol nt)
                {
                    diagnostics.Add(new Diagnostic(
                        "CN_USING_STATIC001",
                        DiagnosticSeverity.Error,
                        "A 'using static' directive must reference a type.",
                        new Location(tree, usingDirective.Span)));
                    return;
                }

                AddStaticTypeUnique(staticTypes, nt);
                return;
            }

            if (usingDirective.Alias != null)
            {
                var aliasName = usingDirective.Alias.Name.Identifier.ValueText ?? "";
                if (aliasName.Length == 0)
                    return;

                if (!seenAliasesInCurrentScope.Add(aliasName))
                {
                    diagnostics.Add(new Diagnostic(
                        "CN_USING_ALIAS_DUP001",
                        DiagnosticSeverity.Error,
                        $"The using alias '{aliasName}' is declared more than once in this scope.",
                        new Location(tree, usingDirective.Alias.Span)));
                    return;
                }

                var aliasSym = new AliasSymbol(
                    name: aliasName,
                    containing: null,
                    target: target,
                    locations: ImmutableArray.Create(new Location(tree, usingDirective.Alias.Span)));

                // A nested alias shadows the same name from an outer scope
                aliases[aliasName] = aliasSym;

                recorder?.RecordDeclared(usingDirective, aliasSym);
                return;
            }

            AddContainerUnique(containers, target);
        }
        private static void AddStaticTypeUnique(ImmutableArray<NamedTypeSymbol>.Builder staticTypes, NamedTypeSymbol nt)
        {
            for (int i = 0; i < staticTypes.Count; i++)
            {
                if (ReferenceEquals(staticTypes[i], nt))
                    return;
            }
            staticTypes.Add(nt);
        }
        private static Symbol? ResolveNamespaceOrType(
            Compilation compilation,
            NameSyntax name,
            ImmutableArray<Symbol> importedContainers,
            ImmutableDictionary<string, AliasSymbol> aliases,
            DiagnosticBag diagnostics,
            SyntaxTree tree)
        {
            var parts = CollectParts(name);
            if (parts.Count == 0)
                return null;

            var current = new List<Symbol>(capacity: 8);
            int startIndex = 0;
            if (parts[0].Syntax is AliasQualifiedNameSyntax qualified && qualified.Alias.Identifier.Kind == SyntaxKind.GlobalKeyword)
            {
                current.Add(compilation.GlobalNamespace);
                startIndex = 1;
            }
            else if (aliases.TryGetValue(parts[0].Name, out var alias))
            {
                current.Add(alias.Target);
                startIndex = 1;
            }
            else
            {
                current.Add(compilation.GlobalNamespace);
                for (int i = 0; i < importedContainers.Length; i++)
                    current.Add(importedContainers[i]);
            }

            for (int i = startIndex; i < parts.Count; i++)
            {
                var part = parts[i];
                var next = new List<Symbol>();

                foreach (var c in current)
                {
                    if (c is NamespaceSymbol ns)
                    {
                        foreach (var childNs in ns.GetNamespaceMembers())
                            if (childNs.Name == part.Name)
                                next.Add(childNs);

                        foreach (var t in ns.GetTypeMembers(part.Name, part.Arity))
                            next.Add(t);
                    }
                    else if (c is NamedTypeSymbol nt)
                    {
                        foreach (var t in nt.GetTypeMembers(part.Name, part.Arity))
                            next.Add(t);
                    }
                }

                if (next.Count == 0)
                {
                    diagnostics.Add(new Diagnostic("CN_USING002", DiagnosticSeverity.Error,
                        $"Using target '{part.Name}' not found.",
                        new Location(tree, part.Syntax.Span)));
                    return null;
                }

                current = next;
            }

            if (current.Count == 1)
                return current[0];

            diagnostics.Add(new Diagnostic("CN_USING003", DiagnosticSeverity.Error,
                $"Using target '{string.Join(".", parts.Select(static p => p.Name))}' is ambiguous.",
                new Location(tree, name.Span)));

            return null;
        }
        private static void AddImplicitUsing(Compilation compilation, ImmutableArray<Symbol>.Builder containers, string nsName)
        {
            var ns = TryGetNamespace(compilation.GlobalNamespace, nsName);
            if (ns != null)
                AddContainerUnique(containers, ns);
        }
        private static NamespaceSymbol? TryGetNamespace(NamespaceSymbol global, string dottedName)
        {
            if (string.IsNullOrEmpty(dottedName))
                return null;

            NamespaceSymbol? cur = global;
            int pos = 0;

            while (pos < dottedName.Length)
            {
                int nextDot = dottedName.IndexOf('.', pos);
                string part = nextDot < 0
                    ? dottedName.Substring(pos)
                    : dottedName.Substring(pos, nextDot - pos);

                NamespaceSymbol? next = null;
                foreach (var ns in cur!.GetNamespaceMembers())
                {
                    if (ns.Name == part)
                    {
                        next = ns;
                        break;
                    }
                }

                if (next is null)
                    return null;

                cur = next;
                if (nextDot < 0)
                    break;

                pos = nextDot + 1;
            }

            return cur;
        }
        private static void AddContainerUnique(ImmutableArray<Symbol>.Builder containers, Symbol sym)
        {
            for (int i = 0; i < containers.Count; i++)
            {
                if (ReferenceEquals(containers[i], sym))
                    return;
            }
            containers.Add(sym);
        }
        /// <summary>Stores one qualified-name segment and its generic arity</summary>
        private readonly struct NamePart
        {
            public readonly string Name;
            public readonly int Arity;
            public readonly SyntaxNode Syntax;

            public NamePart(string name, int arity, SyntaxNode syntax)
            {
                Name = name;
                Arity = arity;
                Syntax = syntax;
            }
        }

        private static List<NamePart> CollectParts(NameSyntax name)
        {
            var parts = new List<NamePart>(capacity: 4);
            Collect(name, parts);
            return parts;

            static void Collect(NameSyntax n, List<NamePart> dst)
            {
                switch (n)
                {
                    case IdentifierNameSyntax id:
                        dst.Add(new NamePart(id.Identifier.ValueText ?? "", 0, id));
                        return;

                    case GenericNameSyntax g:
                        dst.Add(new NamePart(g.Identifier.ValueText ?? "", g.TypeArgumentList.Arguments.Count, g));
                        return;

                    case QualifiedNameSyntax q:
                        Collect(q.Left, dst);
                        Collect(q.Right, dst);
                        return;

                    case AliasQualifiedNameSyntax a:
                        dst.Add(new NamePart(a.Alias.Identifier.ValueText ?? "", 0, a));
                        Collect(a.Name, dst);
                        return;

                    default:
                        dst.Add(new NamePart("", 0, n));
                        return;
                }
            }
        }
    }






    /// <summary>Describes the contextual state inherited by binders</summary>
    [Flags]
    public enum BinderFlags
    {
        None = 0,
        InType = 1 << 0,
        InMethod = 1 << 1,
        InConstructor = 1 << 2,
        InLambda = 1 << 3,
        InQuery = 1 << 4,
        UnsafeRegion = 1 << 5,
        CheckedContext = 1 << 6,
        UncheckedContext = 1 << 7,
        EnumMemberInitializer = 1 << 8,
    }
    /// <summary>Identifies the runtime shape of a bound node</summary>
    public enum BoundNodeKind
    {
        CompilationUnit,
        MethodBody,
        // Expressions
        BadExpression,
        Literal,
        Local,
        Parameter,
        This,
        Base,
        Call,
        MemberAccess,
        IndexerAccess,
        Conversion,
        AsExpression,
        Unary,
        Binary,
        Assignment,
        CompoundAssignment,
        NullCoalescingAssignment,
        IncrementDecrement,
        Conditional,
        UnboundImplicitObjectCreation,
        UnboundCollectionExpression,
        UnboundConditional,
        UnboundSwitch,
        ObjectCreation,
        LabelExpression,
        ArrayInitializer,
        ArrayCreation,
        ArrayElementAccess,
        InlineArrayElementAccess,
        StackAllocArrayCreation,
        StaticData,
        SpanCollection,
        AddressOf,
        FunctionPointerLoad,
        FunctionPointerMethodGroup,
        FunctionPointerInvocation,
        RefExpression,
        PointerIndirection,
        PointerElementAccess,
        TupleExpression,
        Sequence,
        TypeOfExpression,
        SizeOfExpression,
        CheckedExpression,
        UncheckedExpression,
        ThrowExpression,
        UnboundLambda,
        MethodGroup,
        Lambda,
        DelegateCreation,
        ClosureCellCreation,
        ClosureCreation,
        ClosureSlot,
        ClosureAccess,
        IsPatternExpression,
        // Statements
        BadStatement,
        Block,
        StatementList,
        ExpressionStatement,
        LocalDeclaration,
        UsingStatement,
        LockStatement,
        LocalFunctionStatement,
        EmptyStatement,
        Throw,
        Return,
        Yield,
        Break,
        Continue,
        If,
        While,
        DoWhile,
        For,
        ForEach,
        Goto,
        ConditionalGoto,
        LabelStatement,
        TryStatement,
        CatchBlock,
        CheckedStatement,
        UncheckedStatement,
        FixedStatement,
        FixedInitializer,
    }
    /// <summary>Carries compilation and recording state through binding operations</summary>
    public sealed class BindingContext
    {
        public Compilation Compilation { get; }
        public SemanticModel SemanticModel { get; }
        public Symbol ContainingSymbol { get; }
        public IBindingRecorder Recorder { get; }
        internal bool SuppressGenericConstraintChecks { get; set; }
        // Constraints are only complete once every declaration has been bound
        internal bool DefersGenericConstraintChecks => SuppressGenericConstraintChecks || !Compilation.DeclarationsBound;
        public BindingContext(
            Compilation compilation,
            SemanticModel semanticModel,
            Symbol containingSymbol,
            IBindingRecorder recorder)
        {
            Compilation = compilation;
            SemanticModel = semanticModel;
            ContainingSymbol = containingSymbol;
            Recorder = recorder;
        }
    }

}
