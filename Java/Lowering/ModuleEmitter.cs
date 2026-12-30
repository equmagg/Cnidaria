using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Cnidaria.Cs;

namespace Cnidaria.Java;

///<summary>Lowers all bodies of a compilation and writes them together with the metadata of its symbols</summary>
internal sealed partial class ModuleEmitter
{
    private readonly Compilation _compilation;
    private readonly Erasure _erasure;
    private readonly BoundNodeFactory _factory;
    private readonly List<Cs.BoundMethodBody> _bodies = [];
    private readonly Dictionary<TypeSymbol, BoundTypeBody> _typeBodies = new(ReferenceEqualityComparer.Instance);
    private const string InitializationTriggerName = "<Initialize>";
    private readonly Dictionary<SourceTypeSymbol, EmittedMethodSymbol> _initializationTriggers = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<TypeSymbol, FieldSymbol> _enumValues = new(ReferenceEqualityComparer.Instance);

    private ModuleEmitter(Compilation compilation)
    {
        _compilation = compilation;
        _erasure = new Erasure(compilation);
        _factory = new BoundNodeFactory(compilation, _erasure);
    }

    public Compilation Compilation => _compilation;
    public BoundNodeFactory Factory => _factory;
    private KnownTypes KnownTypes => _compilation.KnownTypes;

    ///<param name="isLibrary">Other modules can refer to this one</param>
    public static byte[] Emit(Compilation compilation, string moduleName, bool isLibrary) => new ModuleEmitter(compilation).Emit(moduleName, isLibrary);

    private byte[] Emit(string moduleName, bool isLibrary)
    {
        _erasure.NameLocalTypes(_compilation.GetBodies().Select(static b => b.Type));
        foreach (BoundTypeBody body in _compilation.GetBodies())
        {
            _typeBodies.Add(body.Type, body);
            _erasure.Declare(body.Type);
        }

        foreach (BoundTypeBody body in _compilation.GetBodies())
            _erasure.DeclareSupertypes(body.Type);
        foreach (BoundTypeBody body in _compilation.GetBodies())
        {
            _erasure.DeclareMembers(body.Type);
            if (body.Type.IsEnum)
                AddValuesField(body.Type);
            if (body.Type.IsValueClass)
                AddIdentityMethods(body.Type);
        }

        // Bridges call the methods of other types, so all of them exist by now
        foreach (BoundTypeBody body in _compilation.GetBodies())
        {
            ConnectOverrides(body.Type);
            if (body.Type.IsRecord)
                AddMatchMethods(body.Type);
        }

        foreach (BoundTypeBody body in _compilation.GetBodies())
        {
            if (body.Type.IsEnum)
                AddConstantConstructors(body);
        }

        foreach (BoundTypeBody body in _compilation.GetBodies())
        {
            _compilation.Options.CancellationToken.ThrowIfCancellationRequested();
            foreach (BoundMethodBody method in body.Methods)
                _bodies.Add(MethodLowerer.Lower(this, body, method));

            FieldSymbol? enumValues = _enumValues.GetValueOrDefault(body.Type);
            foreach (SourceMethodSymbol method in body.Type.GetMembers().OfType<SourceMethodSymbol>())
            {
                if (method.Syntax is null && !method.IsConstructor)
                    _bodies.Add(MethodLowerer.LowerImplicitMethod(this, method, enumValues));
            }

            AddTypeInitializer(body);
            AddDefaultText(body.Type);
            if (body.Type.IsValueClass)
                AddIdentityBodies(body.Type);
            AddRepeatedObjectMethods(body.Type);
            AddInterfaceBridges(body.Type);
        }

        if (isLibrary)
            Export();
        else
            AddEntryPoint();

        var tokens = new MetadataTokenProvider(
            moduleName,
            _erasure.GlobalNamespace,
            KnownTypes.Object,
            externalAssemblyResolver: _compilation.References.ResolveAssemblyName,
            metadataLookupGlobalNamespace: _compilation.GlobalNamespace);
        foreach (Cs.BoundMethodBody body in _bodies)
        {
            _compilation.Options.CancellationToken.ThrowIfCancellationRequested();
            tokens.BeginMethodBody(body.Method);
            int row = MetadataToken.Rid(tokens.GetMethodDefinitionToken(body.Method));
            tokens.Image.MethodBodies.Add(row, ILEmitter.Emit(body, tokens, _compilation.Options.Target, initLocals: true));
        }

        tokens.Finish();
        return EcmaImageWriter.Write(tokens.Image);
    }

    ///<summary>Adds what the Java code of other modules needs to use the types of this one</summary>
    private void Export()
    {
        NamedTypeSymbol attribute = _compilation.FindNamespace("Cnidaria.Java.Runtime")!.GetTypeMembers("DeclarationAttribute", 0)[0];
        MethodSymbol constructor = attribute.GetMembers().OfType<MethodSymbol>().First(static m => m.IsConstructor);
        foreach (SourceTypeSymbol type in _compilation.SourceTypes)
        {
            if (NeedsInitialization(type))
                GetInitializationTrigger(type);
            // No other file can name the class that a file declares implicitly
            if (type.ContainingSymbol is not NamespaceSymbol || type.IsImplicitlyDeclared)
                continue;

            var text = new TypedConstant(KnownTypes.String, DeclarationWriter.Write(type, KnownTypes));
            _erasure.Declare(type).SetAttribute(new AttributeData(attribute, constructor, [text], [], AttributeApplicationTarget.Class));
        }
    }

    // Enums and records

    ///<summary>Adds the field for the result of values()</summary>
    private void AddValuesField(SourceTypeSymbol type)
    {
        EmittedTypeSymbol emitted = _erasure.Declare(type);
        var values = new EmittedFieldSymbol("<Values>", emitted, _compilation.TypeManager.GetArrayType(emitted, 1), Accessibility.Private) { HasNoInstance = true, IsFinal = true };
        emitted.AddMember(values);
        _enumValues.Add(type, values);
    }

    private void AddConstantConstructors(BoundTypeBody body)
    {
        foreach (BoundObjectCreationExpression creation in body.StaticInitializers.Take(body.Type.EnumConstants.Length).Select(static i => i.ValueOpt).OfType<BoundObjectCreationExpression>())
        {
            var type = (SourceTypeSymbol)creation.Type;
            if (!type.IsEnumConstantBody)
                continue;

            MethodSymbol baseConstructor = _erasure.GetMethod(creation.Constructor);
            EmittedMethodSymbol constructor = AddMethod(_erasure.Declare(type), ".ctor", MethodKinds.None, Accessibility.Internal, KnownTypes.Void, baseConstructor.Parameters);
            _bodies.Add(MethodLowerer.LowerConstantConstructor(this, _typeBodies[type], constructor, baseConstructor));
        }
    }

    private void AddMatchMethods(SourceTypeSymbol type)
    {
        foreach (SourceMethodSymbol accessor in type.RecordComponents.Select(static c => c.Accessor).Where(static a => a.Syntax is not null))
        {
            EmittedMethodSymbol method = AddMethod(
                _erasure.Declare(type), MethodLowerer.GetMatchMethodName(accessor), MethodKinds.None, Accessibility.Internal, _erasure.GetEmittedMethod(accessor).ReturnType, []);
            _bodies.Add(MethodLowerer.LowerMatchMethod(this, accessor, method));
        }
    }

    // Value classes

    private const string ComparisonName = "<IsSame>";
    private const string HashName = "<GetIdentityHash>";

    // Subclasses of an abstract value class can have an identity, so only the other ones are value objects at run time
    private void AddIdentityMethods(SourceTypeSymbol type)
    {
        EmittedTypeSymbol emitted = _erasure.Declare(type);
        MethodKinds kinds = type.IsAbstract ? MethodKinds.None : MethodKinds.Virtual | MethodKinds.Final;
        var other = new ParameterSymbol("other", emitted, type.IsAbstract ? GetThisType(type) : KnownTypes.Object, []);
        EmittedMethodSymbol comparison = AddMethod(emitted, ComparisonName, kinds, Accessibility.Public, KnownTypes.Boolean, [other]);
        EmittedMethodSymbol hash = AddMethod(emitted, HashName, kinds, Accessibility.Public, KnownTypes.Int, []);
        if (type.IsAbstract)
            return;

        NamedTypeSymbol @interface = _compilation.FindNamespace("Cnidaria.Java.Runtime")!.GetTypeMembers("IValueObject", 0)[0];
        emitted.EmittedInterfaces = emitted.Interfaces.Add(@interface);
        comparison.ImplementedMethod = BoundNodeFactory.FindMethod(@interface, "IsSame", KnownTypes.Object);
        hash.ImplementedMethod = BoundNodeFactory.FindMethod(@interface, "GetIdentityHash");
    }

    private void AddIdentityBodies(SourceTypeSymbol type)
    {
        EmittedTypeSymbol emitted = _erasure.Declare(type);
        _bodies.Add(MethodLowerer.LowerValueComparison(this, type, FindEmitted(ComparisonName), FindInBase(ComparisonName)));
        _bodies.Add(MethodLowerer.LowerValueHash(this, type, FindEmitted(HashName), FindInBase(HashName)));
        if (type.IsAbstract)
            return;

        AddOverride(nameof(Equals), "AreSame");
        AddOverride(nameof(GetHashCode), "GetIdentityHash");

        EmittedMethodSymbol FindEmitted(string name) => emitted.GetMembers().OfType<EmittedMethodSymbol>().First(m => m.Name == name);

        MethodSymbol? FindInBase(string name)
            => emitted.BaseType is NamedTypeSymbol baseType && _erasure.IsValueClass(baseType) ? baseType.GetMembers().OfType<MethodSymbol>().First(m => m.Name == name) : null;

        // The methods of Object stay in place only where the class and its superclasses have no own ones
        void AddOverride(string name, string runtimeMethod)
        {
            for (NamedTypeSymbol? current = emitted; current is not null && current != KnownTypes.Object; current = (NamedTypeSymbol?)current.BaseType)
            {
                if (current.GetMembers().Any(m => m is MethodSymbol method && method.IsOverride && method.MetadataName == name))
                    return;
            }

            MethodSymbol overridden = KnownTypes.Object.GetMembers().OfType<MethodSymbol>().First(m => m.Name == name && !m.IsStatic);
            EmittedMethodSymbol method = AddMethod(emitted, name, MethodKinds.Virtual, Accessibility.Public, overridden.ReturnType, overridden.Parameters);
            method.Overridden = overridden;
            _bodies.Add(_factory.MethodBody(method, [_factory.Return(_factory.CallRuntime(
                runtimeMethod, [_factory.Coerce(_factory.This(GetThisType(type)), KnownTypes.Object), .. method.Parameters.Select(_factory.Parameter)]))]));
        }
    }

    private static EmittedMethodSymbol AddMethod(
        EmittedTypeSymbol type, string name, MethodKinds kinds, Accessibility accessibility, TypeSymbol returnType, ImmutableArray<ParameterSymbol> parameters)
    {
        var method = new EmittedMethodSymbol(name, type, accessibility) { MethodKinds = kinds };
        method.SetSignature(returnType, parameters.Select(static p => (p.Name, p.Type)));
        type.AddMember(method);
        return method;
    }

    // Type initialization

    // The values of constants are part of the metadata
    private static ImmutableArray<BoundInitializer> GetStaticInitializers(BoundTypeBody body)
        => [.. body.StaticInitializers.Where(static i => i.FieldOpt is null || !i.FieldOpt.IsConst)];

    private bool NeedsInitialization(SourceTypeSymbol type)
        => type.MetadataType is NamedTypeSymbol metadataType ? Erasure.FindInitializationTrigger(metadataType, InitializationTriggerName) is not null
            : _typeBodies.TryGetValue(type, out BoundTypeBody? body) && (!GetStaticInitializers(body).IsEmpty || GetInitializedSupertypes(type).Any());

    ///<summary>Returns the supertypes that are initialized before a class</summary>
    private IEnumerable<SourceTypeSymbol> GetInitializedSupertypes(SourceTypeSymbol type)
    {
        if (TypeFacts.IsInterface(type) || type.IsEnumConstantBody)
            return [];

        NamedTypeSymbol baseType = TypeRelations.GetDefinition(type.BaseType!)!;
        IEnumerable<NamedTypeSymbol> interfaces = GetContainers(type)
            .Except(GetContainers(baseType))
            .Where(static c => TypeFacts.IsInterface(c) && c.GetMembers().Any(static m => m is MethodSymbol method && !method.IsStatic && !method.IsAbstract));
        return interfaces.Prepend(baseType).OfType<SourceTypeSymbol>().Where(NeedsInitialization);

        IEnumerable<NamedTypeSymbol> GetContainers(NamedTypeSymbol container) => _compilation.MemberLookup.GetContainers(container).Select(static c => c.OriginalDefinition);
    }

    // Unlike Java, the runtime initializes only the type itself
    private void AddTypeInitializer(BoundTypeBody body)
    {
        ImmutableArray<BoundInitializer> initializers = GetStaticInitializers(body);
        ImmutableArray<Cs.BoundStatement> supertypes = [.. GetInitializedSupertypes(body.Type).Select(Trigger)];
        if (initializers.IsEmpty && supertypes.IsEmpty && !body.Type.IsEnum)
            return;

        EmittedTypeSymbol host = _erasure.GetStaticHost(body.Type);
        EmittedMethodSymbol initializer = AddMethod(host, ".cctor", MethodKinds.Static, Accessibility.Private, KnownTypes.Void, []);
        _bodies.Add(MethodLowerer.LowerStaticInitializers(this, body, supertypes, initializers, _enumValues.GetValueOrDefault(body.Type), initializer));

        // The first use of any instantiation initializes the static members of all of them
        EmittedTypeSymbol emitted = _erasure.Declare(body.Type);
        if (emitted != host)
            _bodies.Add(_factory.MethodBody(AddMethod(emitted, ".cctor", MethodKinds.Static, Accessibility.Private, KnownTypes.Void, []), [Trigger(body.Type), _factory.Return(null)]));
    }

    private Cs.BoundStatement Trigger(SourceTypeSymbol type) => _factory.Evaluate(_factory.Call(null, GetInitializationTrigger(type)));

    ///<summary>Returns an empty method of the type, a call initializes the type first</summary>
    private MethodSymbol GetInitializationTrigger(SourceTypeSymbol type)
    {
        if (type.MetadataType is NamedTypeSymbol metadataType)
            return Erasure.FindInitializationTrigger(metadataType, InitializationTriggerName)!;
        if (_initializationTriggers.TryGetValue(type, out EmittedMethodSymbol? trigger))
            return trigger;

        trigger = AddMethod(_erasure.GetStaticHost(type), InitializationTriggerName, MethodKinds.Static, Accessibility.Internal, KnownTypes.Void, []);
        _bodies.Add(_factory.MethodBody(trigger, [_factory.Return(null)]));
        _initializationTriggers.Add(type, trigger);
        return trigger;
    }

    // The type that runs the program declares this method, whose name no Java program can write
    private void AddEntryPoint()
    {
        if (_compilation.EntryPoint is not SourceMethodSymbol main || _compilation.EntryType is not SourceTypeSymbol type)
            return;

        EmittedTypeSymbol host = _erasure.GetStaticHost(type);
        var arguments = new ParameterSymbol("arguments", host, _compilation.TypeManager.GetArrayType(KnownTypes.String, 1), []);
        EmittedMethodSymbol entryPoint = AddMethod(host, "<Main>", MethodKinds.Static, Accessibility.Public, KnownTypes.Int, [arguments]);

        MethodSymbol calledMain = _erasure.GetDefinition(main);
        Cs.BoundExpression? receiver = null;
        if (!main.IsStatic)
        {
            var instance = (NamedTypeSymbol)_erasure.GetType(type);
            SourceMethodSymbol constructor = type.GetMembers().OfType<SourceMethodSymbol>().First(static m => m.IsConstructor && m.Parameters.IsEmpty);
            receiver = _factory.New(instance, Erasure.FindMember<MethodSymbol>(instance, _erasure.GetDefinition(constructor)), []);
            calledMain = Erasure.FindMember((NamedTypeSymbol)_erasure.GetType(KnownTypes.Relations.AsSuper(type, main.DeclaringType)!), calledMain);
        }

        ImmutableArray<Cs.BoundExpression> mainArguments = main.Parameters.IsEmpty ? [] : [_factory.CallRuntime("GetArguments", _factory.Parameter(entryPoint.Parameters[0]))];
        var caught = new LocalSymbol("caught", entryPoint, KnownTypes.Throwable, []);
        _bodies.Add(_factory.MethodBody(entryPoint,
        [
            _factory.Try(
                _factory.Block([_factory.Evaluate(_factory.Call(receiver, calledMain, mainArguments)), _factory.Return(_factory.Int(0))]),
                [_factory.Catch(KnownTypes.Throwable, caught, filter: null, _factory.Block([_factory.Return(_factory.CallRuntime("ReportUncaught", _factory.Local(caught)))]))],
                finallyBody: null),
        ]));
    }

    // The system describes an object by the name that its type has in metadata
    private void AddDefaultText(SourceTypeSymbol type)
    {
        if (TypeFacts.IsInterface(type) || type.BaseType != KnownTypes.Object || type.GetMembers().Any(static m => m is MethodSymbol method && method.Name == "toString" && method.Parameters.IsEmpty))
            return;

        EmittedMethodSymbol method = AddMethod(_erasure.Declare(type), nameof(ToString), MethodKinds.Virtual, Accessibility.Public, KnownTypes.String, []);
        method.Overridden = KnownTypes.ObjectToString;
        _bodies.Add(_factory.MethodBody(method, [_factory.Return(_factory.CallRuntime("GetDefaultText", _factory.Coerce(_factory.This(GetThisType(type)), KnownTypes.Object)))]));
    }

    private void AddRepeatedObjectMethods(SourceTypeSymbol type)
    {
        foreach (SourceMethodSymbol method in type.GetMembers().OfType<SourceMethodSymbol>())
        {
            if (method.RepeatedObjectMethod is not MethodSymbol companionMethod)
                continue;

            EmittedMethodSymbol emitted = _erasure.GetEmittedMethod(method);
            ImmutableArray<Cs.BoundExpression> arguments = [_factory.This(GetThisType(type)), .. emitted.Parameters.Select(_factory.Parameter)];
            _bodies.Add(_factory.MethodBody(emitted, [_factory.Return(_factory.CallWithConversions(null, companionMethod, arguments))]));
        }
    }

    private NamedTypeSymbol GetThisType(SourceTypeSymbol type) => (NamedTypeSymbol)_erasure.GetType(KnownTypes.Relations.GetThisType(type));
}
