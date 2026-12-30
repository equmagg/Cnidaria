using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;

namespace Cnidaria.Cpp;

///<summary>Reports a construct that binds but cannot be lowered</summary>
internal sealed class LoweringException(string message, SyntaxNode? syntax) : Exception(message)
{
    public SyntaxNode? Syntax { get; } = syntax;
}

///<summary>Lowers the bound tree of one translation unit to the GIMPLE of the C backend</summary>
internal sealed partial class Gimplifier
{
    private sealed class Block(C.GimpleLabel label)
    {
        public C.GimpleLabel Label { get; } = label;
        public List<C.GimpleStatement> Statements { get; } = [];
        public bool HasTerminator => Statements.Count != 0 && Statements[^1].IsTerminator;
    }

    private readonly record struct JumpTarget(C.GimpleLabel Label, int Depth);

    // What is open while the statements inside a scope are lowered, so that a goto knows what it leaves
    private readonly record struct OpenScope(BoundStatement Owner, int Depth);

    private sealed class FunctionState(C.FunctionSymbol symbol)
    {
        public C.FunctionSymbol Symbol { get; } = symbol;
        public FunctionSymbol? Function { get; init; }
        public List<C.GimpleStatement> Prologue { get; } = [];
        public List<C.GimpleTemporaryValue> Temporaries { get; } = [];
        public List<Block> Blocks { get; } = [];
        public Dictionary<Symbol, C.GimplePlace> Locals { get; } = [];
        public List<Cleanup> Cleanups { get; } = [];
        public List<OpenScope> Scopes { get; } = [];
        public Dictionary<LabelSymbol, C.GimpleLabel> Labels { get; } = [];
        public Dictionary<LabelSymbol, int> LabelDepths { get; } = [];
        public Dictionary<LabelSymbol, ImmutableHashSet<BoundStatement>> LabelScopes { get; } = [];
        public Dictionary<BoundStatement, C.GimpleLabel> CaseLabels { get; } = [];
        public Stack<JumpTarget> Breaks { get; } = [];
        public Stack<JumpTarget> Continues { get; } = [];
        public C.GimpleValue? This { get; set; }

        /// <summary>Gets the table pointers a constructor or destructor is given for an object that is a part of another one with its virtual bases</summary>
        public C.GimpleValue? Tables { get; set; }

        /// <summary>Gets whether a constructor has not stored the table pointers yet</summary>
        public bool HasNoTable { get; set; }
        public C.GimpleValue? ResultAddress { get; set; }

        /// <summary>Gets the variable that lives in the object the caller provides for the result</summary>
        public VariableSymbol? ResultVariable { get; set; }

        /// <summary>Gets where returning leads when something is left to do at the end of the function</summary>
        public C.GimpleLabel? Epilogue { get; set; }

        /// <summary>Gets how many cleanups are left to the end of the function</summary>
        public int EpilogueDepth { get; set; }

        /// <summary>Gets how many cleanups an exception still goes through while others are under way</summary>
        public int? UnwindDepth { get; set; }
        public bool IsUnwinding { get; set; }
        public List<UnwindPath> UnwindPaths { get; } = [];

        /// <summary>Gets the exception the landing pads receive</summary>
        public C.GimpleTemporaryValue? Exception { get; set; }

        /// <summary>Gets the number of the handler the landing pads receive with it, which is zero for a cleanup</summary>
        public C.GimpleTemporaryValue? Selector { get; set; }

        /// <summary>Gets what the runtime gives for the object the current handler catches</summary>
        public C.GimpleValue? CaughtObject { get; set; }
        public C.GimpleLabel? Resume { get; set; }

        public Block? FullExpressionBlock { get; set; }
        public int FullExpressionIndex { get; set; }
        public int ConditionalDepth { get; set; }
        public int LabelCount { get; set; }
    }

    private readonly BoundTree _tree;
    private readonly C.TargetInfo _target;
    private readonly TypeFacts _facts;
    private readonly string _unitName;
    private readonly C.SemanticModel _context;
    private readonly C.TypeCatalog _types = C.TypeCatalog.Instance;
    private readonly C.AtomicEmitter _atomics;
    private readonly Mangler _mangler = new();
    private readonly List<C.GimpleNode> _members = [];
    private readonly Dictionary<TypeSymbol, C.CType> _typeMap = [];
    private readonly Dictionary<FunctionSymbol, BoundFunctionDefinition> _definitions;
    private readonly Dictionary<(FunctionSymbol Function, FunctionVariant Variant), C.FunctionSymbol> _functions = [];
    private readonly Dictionary<string, C.FunctionSymbol> _runtimeFunctions = new(StringComparer.Ordinal);
    private readonly Queue<(FunctionSymbol Function, FunctionVariant Variant)> _pending = [];
    private FunctionState _state = null!;
    private FunctionState? _main;

    private C.QualifiedType BoolType => _types.Builtin(C.BuiltinTypeKind.Bool);
    private C.QualifiedType IntType => _types.Builtin(C.BuiltinTypeKind.Int);
    private C.QualifiedType VoidType => _types.Builtin(C.BuiltinTypeKind.Void);
    private C.QualifiedType ByteType => _types.Builtin(C.BuiltinTypeKind.UnsignedChar);
    private C.QualifiedType BytePointerType { get; }
    private C.QualifiedType VoidPointerType { get; }
    private C.QualifiedType SizeType { get; }
    private C.QualifiedType DifferenceType { get; }

    private Gimplifier(BoundTree tree, C.CompilationOptions options, string unitName)
    {
        _tree = tree;
        _target = options.Target;
        _facts = new TypeFacts(options.Target);
        _atomics = new C.AtomicEmitter(_target, CreateTemporary, Emit);
        _unitName = unitName;
        _definitions = tree.Functions.ToDictionary(static definition => definition.Function);
        _variables = tree.Variables.ToDictionary(static declaration => declaration.Variable);
        C.Compilation compilation = C.Compilation.Create(string.Empty, unitName, options);
        _context = compilation.GetSemanticModel(compilation.SyntaxTrees[0]);
        BytePointerType = PointerTo(ByteType);
        VoidPointerType = PointerTo(VoidType);
        SizeType = Translate(_facts.SizeType);
        DifferenceType = Translate(_facts.DifferenceType);
    }

    /// <summary>Gets the function that initializes the variables of the unit, or null when none needs one</summary>
    public string? InitializerName { get; private set; }

    public bool HasMain => _main is not null;

    /// <summary>Lowers a unit up to the function 'main', which has to know every other unit</summary>
    public static Gimplifier Lower(BoundTree tree, C.CompilationOptions options, string unitName)
    {
        var gimplifier = new Gimplifier(tree, options, unitName);
        gimplifier.LowerUnit();
        return gimplifier;
    }

    /// <summary>Completes the unit, given the initializers 'main' has to run and the functions that <paramref name="libraryInitializer"/> has to call</summary>
    public C.GimpleTree Finish(IEnumerable<string> initializers, (string Name, IEnumerable<string> Initializers)? libraryInitializer = null)
    {
        if (_main is not null)
            FinishMain(initializers);
        if (libraryInitializer is var (name, functions))
            LowerLibraryInitializer(name, functions);
        return new C.GimpleTree(_context, [.. _members], []);
    }

    private void LowerUnit()
    {
        BoundFunctionDefinition? main = null;
        foreach (BoundFunctionDefinition definition in _tree.Functions)
        {
            FunctionSymbol function = definition.Function;
            if (Mangler.IsMain(function))
            {
                main = definition;
            }
            else if (!IsInternal(function) && !IsMergeable(function))
            {
                Request(function);
                if (function.IsDestructor && function.IsVirtual)
                    GetFunction(function, FunctionVariant.Deleting);
                if ((function.IsConstructor || function.IsDestructor) && !function.ContainingClass!.VirtualBases.IsEmpty)
                    GetFunction(function, FunctionVariant.Base);
                if (function.IsVirtual && ReferenceEquals(FindKeyFunction(function.ContainingClass!), function))
                {
                    GetTable(function.ContainingClass!);
                    if (!function.ContainingClass!.VirtualBases.IsEmpty)
                        GetTableListSymbol(function.ContainingClass);
                }
            }
        }

        LowerVariables();
        if (main is not null)
        {
            _main = new FunctionState(GetFunction(main.Function)) { Function = main.Function };
            _state = _main;
            LowerBody(main);
        }

        while (_pending.TryDequeue(out (FunctionSymbol Function, FunctionVariant Variant) next))
            LowerFunction(next.Function, next.Variant);
        LowerInitializerFunction();
        while (_pending.TryDequeue(out (FunctionSymbol Function, FunctionVariant Variant) next))
            LowerFunction(next.Function, next.Variant);
    }

    // Linkage

    private static bool IsInternal(Symbol symbol)
    {
        for (Symbol? current = symbol; current is not null; current = current.ContainingSymbol)
        {
            switch (current)
            {
                case NamespaceSymbol @namespace when @namespace.IsUnnamed:
                    return true;

                case FunctionSymbol function when !ReferenceEquals(function, symbol):
                    return IsInternal(function) || !IsMergeable(function);

                case FunctionSymbol function when function.HasInternalLinkage || HasInternalArgument(function.TemplateArguments):
                case VariableSymbol variable when variable.HasInternalLinkage || HasInternalArgument(variable.TemplateArguments):
                case ClassSymbol @class when HasInternalArgument(@class.TemplateArguments) || (@class.IsClosure && @class.ContainingSymbol is not FunctionSymbol):
                    return true;
            }
        }

        return false;
    }

    // Other units cannot make the same function from a type only this one knows
    private static bool HasInternalArgument(ImmutableArray<TemplateArgument> arguments) => arguments.Any(static argument => argument.Kind switch
    {
        TemplateArgumentKind.Type => IsInternalType(argument.Type.Type),
        TemplateArgumentKind.Address or TemplateArgumentKind.Template => argument.Symbol is Symbol symbol && IsInternal(symbol),
        TemplateArgumentKind.Pack => HasInternalArgument(argument.Elements),
        _ => false,
    });

    private static bool IsInternalType(TypeSymbol type) => type switch
    {
        ClassSymbol or EnumSymbol => IsInternal(type),
        PointerTypeSymbol pointer => IsInternalType(pointer.PointeeType.Type),
        MemberPointerTypeSymbol member => IsInternalType(member.ClassType) || IsInternalType(member.MemberType.Type),
        ReferenceTypeSymbol reference => IsInternalType(reference.ReferredType.Type),
        ArrayTypeSymbol array => IsInternalType(array.ElementType.Type),
        FunctionTypeSymbol function => IsInternalType(function.ReturnType.Type) || function.ParameterTypes.Any(static parameter => IsInternalType(parameter.Type)),
        _ => false,
    };

    private static bool IsMergeable(FunctionSymbol function)
        => (function.IsInline || function.IsConstexpr || function.IsImplicit || function.IsDefaulted) && !IsInternal(function);

    // Types

    private C.QualifiedType PointerTo(C.QualifiedType type) => new(_types.PointerTo(type));

    private C.QualifiedType Translate(QualifiedType type)
        => new(Translate(type.Type), (C.TypeQualifiers)type.Qualifiers);

    private C.CType Translate(TypeSymbol type)
    {
        if (_typeMap.TryGetValue(type, out C.CType? known))
            return known;

        C.CType result = type switch
        {
            _ when type.IsNullPointer => VoidPointerType.Type,
            BuiltinTypeSymbol builtin => _types.Builtin(_facts.GetBackendKind(builtin.BuiltinKind)).Type,
            EnumSymbol enumeration => Translate(enumeration.UnderlyingType),
            PointerTypeSymbol pointer => _types.PointerTo(Translate(pointer.PointeeType)),
            MemberPointerTypeSymbol member => TranslateMemberPointer(member),
            VectorTypeSymbol vector => vector.BackendType,
            ReferenceTypeSymbol reference => _types.PointerTo(Translate(reference.ReferredType)),
            ArrayTypeSymbol array => _types.ArrayOf(Translate(array.ElementType), array.Length),
            FunctionTypeSymbol function => GetSignature(function, null, []),
            ClassSymbol @class => GetClass(@class).Type.Type,
            _ => throw new ArgumentException($"The type '{type}' has no representation.", nameof(type)),
        };
        _typeMap[type] = result;
        return result;
    }

    private static C.QualifiedType WithoutQualifiers(C.QualifiedType type) => new(type.Type);

    private static bool IsAggregate(TypeSymbol type) => type is ClassSymbol or ArrayTypeSymbol;

    /// <summary>
    /// Tests for a class whose objects cannot be copied into registers, so that calls pass their address.
    /// The standard calling convention of RISC-V treats vectors the same way
    /// </summary>
    private static bool PassesByAddress(TypeSymbol type)
    {
        if (type is VectorTypeSymbol)
            return true;
        if (type is not ClassSymbol @class || !@class.IsComplete)
            return false;
        if (!@class.HasTrivialDestructor)
            return true;

        bool hasTrivialCopy = false;
        foreach (FunctionSymbol constructor in @class.Constructors)
        {
            if (constructor.SpecialMember is not (SpecialMember.CopyConstructor or SpecialMember.MoveConstructor) || constructor.IsDeleted)
                continue;
            if (!constructor.IsTrivial)
                return true;
            hasTrivialCopy = true;
        }

        return !hasTrivialCopy;
    }

    private C.FunctionType GetSignature(FunctionTypeSymbol type, ClassSymbol? receiver, ImmutableArray<ParameterSymbol> names, bool takesTables = false, bool isIntrinsic = false)
    {
        var parameters = ImmutableArray.CreateBuilder<C.ParameterSymbol>();
        C.QualifiedType result = WithoutQualifiers(Translate(type.ReturnType));
        if (!isIntrinsic && PassesByAddress(type.ReturnType.Type))
        {
            parameters.Add(new C.ParameterSymbol("<result>", PointerTo(result), null));
            result = VoidType;
        }

        if (receiver is not null)
            parameters.Add(new C.ParameterSymbol("this", PointerTo(GetClass(receiver).Type), null));
        if (takesTables)
            parameters.Add(new C.ParameterSymbol("<tables>", TablePointerType, null));
        for (int i = 0; i < type.ParameterTypes.Length; i++)
        {
            C.QualifiedType parameter = Translate(type.ParameterTypes[i]);

            // The backend tells parameters apart by name, but the elements of a pack share theirs and written functions use unnamed ones
            string name = i < names.Length ? names[i].Name : string.Empty;
            if (i < names.Length && (name.Length == 0 || (i > 0 && names[i - 1].Name == name)))
                name = string.Create(CultureInfo.InvariantCulture, $"{name}.{i}");
            parameters.Add(new C.ParameterSymbol(
                name,
                !isIntrinsic && PassesByAddress(type.ParameterTypes[i].Type) ? PointerTo(WithoutQualifiers(parameter)) : parameter,
                null));
        }

        return _types.FunctionReturning(result, parameters.ToImmutable(), hasPrototype: true, type.IsVariadic);
    }

    // Functions

    private void Request(FunctionSymbol function) => _ = GetFunction(function);

    /// <summary>Gets the symbol of a function and, when the unit defines it, has it lowered</summary>
    private C.FunctionSymbol GetFunction(FunctionSymbol function, FunctionVariant variant = FunctionVariant.Complete)
    {
        if (_functions.TryGetValue((function, variant), out C.FunctionSymbol? symbol))
            return symbol;

        bool isDefined = _definitions.ContainsKey(function);
        bool isInternal = IsInternal(function);
        C.FunctionSpecifiers specifiers = C.FunctionSpecifiers.None;
        if (function.IsInline || function.IsConstexpr)
            specifiers |= C.FunctionSpecifiers.Inline;
        if (function.IsNoReturn)
            specifiers |= C.FunctionSpecifiers.NoReturn;

        string name = _mangler.GetName(function, variant switch
        {
            FunctionVariant.Deleting => "D0",
            FunctionVariant.Base => function.IsConstructor ? "C2" : "D2",
            _ => null,
        });
        symbol = new C.FunctionSymbol(
            name,
            new C.QualifiedType(GetSignature(function.FunctionType, function.HasThis ? function.ContainingClass : null, function.Parameters, takesTables: variant == FunctionVariant.Base, function.IsVectorIntrinsic)),
            isInternal ? C.StorageClass.Static : isDefined ? C.StorageClass.None : C.StorageClass.Extern,
            specifiers,
            isDefined,
            null,
            function.Linkage == LanguageLinkage.C ? C.DeclarationCollector.GetRuntimeIntrinsicKind(name) : C.RuntimeIntrinsicKind.None)
        {
            IsMergeable = isDefined && IsMergeable(function),
            Alignment = function.HasThis ? 2 : 1,
        };
        _functions.Add((function, variant), symbol);
        if (isDefined && !Mangler.IsMain(function))
            _pending.Enqueue((function, variant));
        return symbol;
    }

    private C.FunctionSymbol GetRuntimeFunction(string name, C.QualifiedType result, params ImmutableArray<C.QualifiedType> parameters)
    {
        if (_runtimeFunctions.TryGetValue(name, out C.FunctionSymbol? symbol))
            return symbol;

        C.FunctionType type = _types.FunctionReturning(result, [.. parameters.Select(static parameter => new C.ParameterSymbol(string.Empty, parameter, null))], hasPrototype: true, isVariadic: false);
        symbol = new C.FunctionSymbol(name, new C.QualifiedType(type), C.StorageClass.Extern, C.FunctionSpecifiers.None, isDefinition: false, null);
        _runtimeFunctions.Add(name, symbol);
        return symbol;
    }

    private void LowerFunction(FunctionSymbol function, FunctionVariant variant)
    {
        _context.Compilation.Options.CancellationToken.ThrowIfCancellationRequested();
        BoundFunctionDefinition definition = _definitions[function];
        _state = new FunctionState(GetFunction(function, variant)) { Function = function };
        if (variant == FunctionVariant.Deleting)
            LowerDeletingDestructor(function);
        else
            LowerBody(definition, takesTables: variant == FunctionVariant.Base);
        FinishFunction();
    }

    private void LowerBody(BoundFunctionDefinition definition, bool takesTables = false)
    {
        FunctionSymbol function = definition.Function;
        BindParameters(function, takesTables);
        StartBlock(CreateLabel("entry"));
        CollectLabelScopes(definition.Body, []);
        foreach (BoundCatchClause handler in definition.Handlers)
            CollectLabelScopes(handler.Block, []);
        if (_state.ResultAddress is not null && function.FunctionType.ReturnType.Type is ClassSymbol)
            _state.ResultVariable = FindResultVariable(definition);

        if (function.FunctionType.IsNoexcept)
            _state.Cleanups.Add(new Cleanup(CleanupKind.Terminate));
        if (definition.Handlers.IsEmpty)
            LowerParts();
        else
            LowerTry(definition.Handlers, LowerParts, isSubobject: function.IsConstructor || function.IsDestructor);
        if (!IsTerminated)
            Emit(new C.GimpleReturnStatement(_state.Symbol, GetUndefinedResult()));

        void LowerParts()
        {
            if (function.IsDestructor)
            {
                LowerDestructor(definition);
                return;
            }

            if (function.IsConstructor)
                LowerInitializers(definition);
            LowerStatement(definition.Body);
        }
    }

    // A variable that every return names is built where the caller wants the result, instead of being moved there
    private static VariableSymbol? FindResultVariable(BoundFunctionDefinition definition)
    {
        VariableSymbol? result = null;
        return Visit(definition.Body) && definition.Handlers.All(handler => Visit(handler.Block)) ? result : null;

        bool Visit(BoundStatement statement)
        {
            if (statement is not BoundReturnStatement @return)
                return GetChildren(statement).All(Visit);
            if (GetReturnedVariable(@return) is not VariableSymbol variable
                || !variable.IsAutomatic
                || variable.Type.IsVolatile
                || variable.Alignment > 0
                || !ReferenceEquals(variable.Type.Type, definition.Function.FunctionType.ReturnType.Type))
            {
                return false;
            }

            result ??= variable;
            return ReferenceEquals(result, variable);
        }
    }

    private static VariableSymbol? GetReturnedVariable(BoundReturnStatement statement)
    {
        if (statement.Expression is not BoundConstruction construction || construction.Arguments is not [BoundExpression source])
            return null;
        while (source is BoundConversion conversion && conversion.Conversion == ConversionKind.Reinterpret)
            source = conversion.Operand;
        return source is BoundSymbolExpression symbol && symbol.Symbol is VariableSymbol variable ? variable : null;
    }

    // Running off the end of a function that returns a value is undefined, except that 'main' then returns zero
    private C.GimpleValue? GetUndefinedResult()
    {
        C.QualifiedType type = _state.Symbol.FunctionType!.ReturnType;
        if (C.GimpleTypes.IsVoid(type))
            return null;
        return C.GimpleTypes.IsAggregate(type) ? CreateLocal("result", type) : CreateZero(type);
    }

    private void BindParameters(FunctionSymbol function, bool takesTables = false)
    {
        ImmutableArray<C.ParameterSymbol> parameters = _state.Symbol.FunctionType!.Parameters;
        int next = 0;
        if (PassesByAddress(function.FunctionType.ReturnType.Type))
            _state.ResultAddress = CreateSymbolValue(parameters[next++]);
        if (function.HasThis)
            _state.This = CreateSymbolValue(parameters[next++]);
        if (takesTables)
            _state.Tables = CreateSymbolValue(parameters[next++]);
        foreach (ParameterSymbol parameter in function.Parameters)
        {
            C.GimplePlace place = CreateSymbolValue(parameters[next++]);
            _state.Locals.Add(parameter, PassesByAddress(parameter.Type.Type) ? new C.GimpleIndirectExpression(place, Translate(parameter.Type)) : place);
        }
    }

    private void FinishFunction()
    {
        if (!IsTerminated)
            Emit(new C.GimpleReturnStatement(_state.Symbol, GetUndefinedResult()));
        EmitUnwindPaths();

        _state.Symbol.Personality = C.UnwindTables.IsStructured(_target) ? "__gxx_personality_seh0" : "__gxx_personality_v0";
        _state.Blocks[0].Statements.InsertRange(0, _state.Prologue);
        _members.Add(new C.GimpleFunctionDefinition(
            null,
            _state.Symbol,
            [.. _state.Temporaries],
            [.. _state.Blocks.Select(static block => new C.GimpleBasicBlock(block.Label, [.. block.Statements]))],
            _state.Blocks[0].Label));
    }

    /// <summary>Writes a function that has no counterpart in the source while another one may be under way</summary>
    private void LowerSyntheticFunction(C.FunctionSymbol symbol, Action lower)
    {
        FunctionState previous = _state;
        _state = new FunctionState(symbol);
        StartBlock(CreateLabel("entry"));
        lower();
        FinishFunction();
        _state = previous;
    }

    private void FinishMain(IEnumerable<string> initializers)
    {
        _state = _main!;
        _state.Prologue.AddRange(initializers.Select(CallInitializer));
        FinishFunction();
    }

    private void LowerLibraryInitializer(string name, IEnumerable<string> initializers)
    {
        C.FunctionType type = _types.FunctionReturning(VoidType, [], hasPrototype: true, isVariadic: false);
        var symbol = new C.FunctionSymbol(name, new C.QualifiedType(type), C.StorageClass.None, C.FunctionSpecifiers.NoInline, isDefinition: true, null);
        LowerSyntheticFunction(symbol, () =>
        {
            foreach (string initializer in initializers)
                Emit(CallInitializer(initializer));
        });
    }

    private C.GimpleCallStatement CallInitializer(string name)
    {
        C.FunctionSymbol initializer = GetRuntimeFunction(name, VoidType);
        return new C.GimpleCallStatement(null, CreateSymbolValue(initializer), [], initializer.FunctionType, VoidType);
    }

    // Blocks

    private bool IsTerminated => _state.Blocks[^1].HasTerminator;

    private C.GimpleLabel CreateLabel(string prefix)
        => new(string.Create(CultureInfo.InvariantCulture, $"{prefix}_{_state.LabelCount++}"));

    private void StartBlock(C.GimpleLabel label)
    {
        if (_state.Blocks.Count != 0 && !IsTerminated)
            _state.Blocks[^1].Statements.Add(new C.GimpleGotoStatement(label));
        _state.Blocks.Add(new Block(label));
    }

    // What follows a terminator cannot be reached unless a label starts it
    private void Emit(C.GimpleStatement statement)
    {
        if (IsTerminated)
            StartBlock(CreateLabel("unreachable"));
        _state.Blocks[^1].Statements.Add(statement);
    }

    private void Jump(C.GimpleLabel label)
    {
        if (!IsTerminated)
            Emit(new C.GimpleGotoStatement(label));
    }

    // Values

    private C.GimpleTemporaryValue CreateTemporary(C.QualifiedType type)
    {
        var temporary = new C.GimpleTemporaryValue(_state.Temporaries.Count, WithoutQualifiers(type));
        _state.Temporaries.Add(temporary);
        return temporary;
    }

    /// <summary>Creates an object on the stack of the current function</summary>
    private C.GimplePlace CreateLocal(string name, C.QualifiedType type, int alignment = 0)
    {
        C.QualifiedType storage = GetAlignedStorage(name, type, alignment, out C.FieldSymbol? field);
        var variable = new C.VariableSymbol(name, storage, C.StorageClass.None, null);
        _state.Prologue.Add(new C.GimpleDeclarationStatement(new C.GimpleVariableDeclaration(variable, storage, C.StorageClass.None, null, null)));
        return UnwrapStorage(CreateSymbolValue(variable), field);
    }

    private C.GimplePlace CreateObject(QualifiedType type, string name = "object")
        => CreateLocal(name, WithoutQualifiers(Translate(type)));

    // The backend aligns objects as their types ask for, so a stricter request goes through a type of its own
    private C.QualifiedType GetAlignedStorage(string name, C.QualifiedType type, int alignment, out C.FieldSymbol? field)
    {
        field = null;
        if (alignment <= _target.AlignOf(type))
            return type;

        var tag = new C.TagSymbol("<aligned " + name + ">", C.TagKind.Struct, null);
        field = new C.FieldSymbol("value", type, tag, 0, null);
        int size = (_target.SizeOf(type) + alignment - 1) / alignment * alignment;
        tag.TryDefineFields([field], new C.TagLayout(size, alignment, new Dictionary<C.FieldSymbol, C.FieldPlacement> { [field] = C.FieldPlacement.ForMember(0) }));
        return new C.QualifiedType(new C.TagType(tag), type.Qualifiers);
    }

    private static C.GimplePlace UnwrapStorage(C.GimplePlace place, C.FieldSymbol? field)
        => field is null ? place : CreateMember(place, field, field.Type);

    private static C.GimpleSymbolValue CreateSymbolValue(C.TypedSymbol symbol) => new(symbol, symbol.Type);

    private static C.GimpleMemberAccessExpression CreateMember(C.GimplePlace place, C.FieldSymbol field, C.QualifiedType type)
        => new(place, false, default, field, type);

    private C.GimpleConstantValue CreateInteger(Int128 value, C.QualifiedType type)
    {
        if (_target.SizeOf(type) == 16)
            return new C.GimpleConstantValue(C.GimpleTypes.IsSigned(type, _target) ? value : unchecked((UInt128)value), WithoutQualifiers(type));

        long bits = unchecked((long)value);
        return new C.GimpleConstantValue(bits == (int)bits ? (int)bits : bits, WithoutQualifiers(type));
    }

    private C.GimpleConstantValue CreateZero(C.QualifiedType type)
        => C.GimpleTypes.IsFloating(type) ? new C.GimpleConstantValue(0.0, WithoutQualifiers(type)) : CreateInteger(0, type);

    private C.GimpleConstantValue CreateConstant(ConstantValue value, C.QualifiedType type)
        => C.GimpleTypes.IsFloating(type)
            ? new C.GimpleConstantValue(value.IsFloating ? value.Floating : (double)value.Integer, WithoutQualifiers(type))
            : CreateInteger(value.Integer, type);

    private C.GimpleValue EmitUnary(C.GimpleTreeCode code, C.GimpleValue operand, C.QualifiedType type)
    {
        C.GimpleTemporaryValue target = CreateTemporary(type);
        Emit(C.GimpleAssignStatement.Unary(target, code, operand));
        return target;
    }

    private C.GimpleValue EmitBinary(C.GimpleTreeCode code, C.GimpleValue left, C.GimpleValue right, C.QualifiedType type)
    {
        C.GimpleTemporaryValue target = CreateTemporary(type);
        Emit(C.GimpleAssignStatement.Binary(target, code, left, right));
        return target;
    }

    private C.GimpleValue Convert(C.GimpleValue value, C.QualifiedType type)
    {
        if (ReferenceEquals(value.Type.Type, type.Type))
            return value;
        if (value.Type.Type is C.PointerType pointer && type.Type is C.PointerType target && pointer.PointeeType.Type is C.TagType && IsSameStorage(pointer.PointeeType.Type, target.PointeeType.Type))
            return value;
        if (value is C.GimpleConstantValue constant && C.GimpleTypes.IsPointerLike(type) && C.GimpleTypes.IsPointerLike(value.Type))
            return new C.GimpleConstantValue(constant.Value, WithoutQualifiers(type));
        if (value.Type.Type is C.BuiltinType from && type.Type is C.BuiltinType to && from.BuiltinKind == to.BuiltinKind)
            return value;
        return ReferenceEquals(type.Type, BoolType.Type)
            ? EmitBinary(C.GimpleTreeCode.NeExpr, value, CreateZero(value.Type), type)
            : EmitUnary(C.GimpleOperators.ConversionCode(value.Type, type), value, type);
    }

    // Places

    private C.GimpleValue Load(C.GimplePlace place)
    {
        if (TryGetBitField(place, out C.GimpleMemberAccessExpression? member, out C.FieldPlacement placement))
            return ExtractBitField(member, placement);

        C.GimpleTemporaryValue target = CreateTemporary(place.Type);
        Emit(C.GimpleAssignStatement.Single(target, place));
        return target;
    }

    private void Store(C.GimplePlace place, C.GimpleValue value)
    {
        if (TryGetBitField(place, out C.GimpleMemberAccessExpression? member, out C.FieldPlacement placement))
            InsertBitField(member, placement, value);
        else
            Emit(C.GimpleAssignStatement.Single(place, value));
    }

    private bool TryGetBitField(C.GimplePlace place, out C.GimpleMemberAccessExpression member, out C.FieldPlacement placement)
    {
        member = null!;
        placement = default;
        if (place is not C.GimpleMemberAccessExpression access || access.Field is not C.FieldSymbol field || !field.IsBitField)
            return false;

        member = access;
        placement = _target.GetFieldPlacement(field);
        return placement.BitWidth < _target.SizeOf(field.Type) * 8;
    }

    private C.GimpleValue ReadBitFieldStorage(C.GimpleMemberAccessExpression member)
    {
        C.GimpleTemporaryValue target = CreateTemporary(member.Field!.Type);
        Emit(C.GimpleAssignStatement.Single(target, member));
        return target;
    }

    private C.GimpleValue ExtractBitField(C.GimpleMemberAccessExpression member, C.FieldPlacement placement)
    {
        C.QualifiedType type = WithoutQualifiers(member.Field!.Type);
        C.GimpleValue unit = ReadBitFieldStorage(member);
        if (!C.GimpleTypes.IsSigned(type, _target))
        {
            C.GimpleValue shifted = placement.BitOffset == 0 ? unit : EmitBinary(C.GimpleTreeCode.RshiftExpr, unit, CreateInteger(placement.BitOffset, type), type);
            return EmitBinary(C.GimpleTreeCode.BitAndExpr, shifted, CreateInteger(GetMask(placement.BitWidth), type), type);
        }

        // Shifting the field to the top and back spreads its sign
        int width = _target.SizeOf(type) * 8;
        int upper = width - placement.BitOffset - placement.BitWidth;
        C.GimpleValue raised = upper == 0 ? unit : EmitBinary(C.GimpleTreeCode.LshiftExpr, unit, CreateInteger(upper, type), type);
        return EmitBinary(C.GimpleTreeCode.RshiftExpr, raised, CreateInteger(width - placement.BitWidth, type), type);
    }

    private void InsertBitField(C.GimpleMemberAccessExpression member, C.FieldPlacement placement, C.GimpleValue value)
    {
        C.QualifiedType type = WithoutQualifiers(member.Field!.Type);
        Int128 mask = GetMask(placement.BitWidth);
        Int128 kept = ~(mask << placement.BitOffset) & GetMask(_target.SizeOf(type) * 8);
        C.GimpleValue cleared = EmitBinary(C.GimpleTreeCode.BitAndExpr, ReadBitFieldStorage(member), CreateInteger(kept, type), type);
        C.GimpleValue placed = EmitBinary(C.GimpleTreeCode.BitAndExpr, Convert(value, type), CreateInteger(mask, type), type);
        if (placement.BitOffset != 0)
            placed = EmitBinary(C.GimpleTreeCode.LshiftExpr, placed, CreateInteger(placement.BitOffset, type), type);
        Emit(C.GimpleAssignStatement.Single(member, EmitBinary(C.GimpleTreeCode.BitIorExpr, cleared, placed, type)));
    }

    private static Int128 GetMask(int width) => width >= 128 ? Int128.NegativeOne : (Int128.One << width) - 1;

    /// <summary>Takes the address of a place as a pointer of the given type</summary>
    private C.GimpleValue AddressOf(C.GimplePlace place, C.QualifiedType type)
    {
        if (place is C.GimpleIndirectExpression indirect)
            return Convert(indirect.Address, type);

        MarkAddressTaken(place);
        C.GimpleTemporaryValue target = CreateTemporary(type);
        Emit(C.GimpleAssignStatement.Single(target, new C.GimpleAddressOfExpression(place, target.Type)));
        return target;
    }

    private static void MarkAddressTaken(C.GimpleValue place)
    {
        while (true)
        {
            switch (place)
            {
                case C.GimpleMemberAccessExpression member:
                    place = member.Expression;
                    break;

                case C.GimpleElementAccessExpression element when element.Expression is C.GimplePlace array && array.Type.Type is C.ArrayType:
                    place = element.Expression;
                    break;

                default:
                    if ((place as C.GimpleSymbolValue)?.Symbol is C.TypedSymbol symbol)
                        symbol.MarkAddressTaken();
                    return;
            }
        }
    }

    private C.GimplePlace Dereference(C.GimpleValue pointer, C.QualifiedType type) => new C.GimpleIndirectExpression(Convert(pointer, PointerTo(type)), type);

    /// <summary>Sees the storage of a place as an object of another type</summary>
    private C.GimplePlace Reinterpret(C.GimplePlace place, C.QualifiedType type)
        => IsSameStorage(place.Type.Type, type.Type) ? place : Dereference(AddressOf(place, PointerTo(type)), type);

    private static bool IsSameStorage(C.CType left, C.CType right)
        => ReferenceEquals(left, right)
            || (left is C.TagType first && right is C.TagType second && ReferenceEquals(first.Symbol, second.Symbol))
            || (left is C.BuiltinType from && right is C.BuiltinType to && from.BuiltinKind == to.BuiltinKind);

    private C.GimplePlace Offset(C.GimplePlace place, C.GimpleValue offset, C.QualifiedType type)
        => Dereference(EmitBinary(C.GimpleTreeCode.PointerPlusExpr, AddressOf(place, BytePointerType), offset, BytePointerType), type);

    /// <summary>Gets an element of an array, or of what a pointer points to</summary>
    private C.GimplePlace Element(C.GimpleValue container, C.GimpleValue index, C.QualifiedType type)
    {
        int size = _target.SizeOf(type);
        if (index is C.GimpleConstantValue || size <= 1 || C.TargetRegisterInfo.ScalesIndex(_target, size) || (container is C.GimplePlace nested && C.Gimplifier.ReachesThroughUnion(nested)))
            return new C.GimpleElementAccessExpression(container, index, type);

        C.GimpleValue start = container is C.GimplePlace array && array.Type.Type is C.ArrayType ? AddressOf(array, BytePointerType) : Convert(container, BytePointerType);
        C.GimpleValue offset = EmitBinary(C.GimpleTreeCode.MultExpr, Convert(index, DifferenceType), CreateInteger(size, DifferenceType), DifferenceType);
        return Dereference(EmitBinary(C.GimpleTreeCode.PointerPlusExpr, start, offset, BytePointerType), type);
    }

    private void Zero(C.GimplePlace place)
    {
        if (C.GimpleTypes.IsAggregate(place.Type))
            Emit(C.GimpleAssignStatement.Constructor(place));
        else
            Store(place, CreateZero(place.Type));
    }

    /// <summary>Runs code for every element of an array in order, or in reverse</summary>
    private void ForEachElement(C.GimpleValue start, C.GimpleValue first, C.GimpleValue count, C.QualifiedType elementType, bool isReversed, Action<C.GimplePlace, C.GimpleValue> body)
    {
        C.GimpleLabel head = CreateLabel("elements"), next = CreateLabel("element"), end = CreateLabel("elements_end");
        C.GimpleTemporaryValue index = CreateTemporary(SizeType);
        Store(index, isReversed ? count : first);
        StartBlock(head);
        Emit(new C.GimpleCondStatement(C.GimpleTreeCode.NeExpr, index, isReversed ? first : count, next, end));
        StartBlock(next);
        if (isReversed)
            Emit(C.GimpleAssignStatement.Binary(index, C.GimpleTreeCode.MinusExpr, index, CreateInteger(1, SizeType)));
        body(Element(start, index, elementType), index);
        if (!isReversed)
            Emit(C.GimpleAssignStatement.Binary(index, C.GimpleTreeCode.PlusExpr, index, CreateInteger(1, SizeType)));
        Jump(head);
        StartBlock(end);
    }

    /// <summary>Gets the elements of an array of arrays as one sequence</summary>
    private static (QualifiedType Element, long Count) Flatten(ArrayTypeSymbol array)
    {
        long count = array.Length ?? 0;
        QualifiedType element = array.ElementType;
        while (element.Type is ArrayTypeSymbol nested)
        {
            count = checked(count * (nested.Length ?? 0));
            element = nested.ElementType;
        }

        return (element, count);
    }

    // Calls

    private C.GimplePlace? EmitCall(
        C.GimpleValue callee,
        C.FunctionType signature,
        ImmutableArray<C.GimpleValue> arguments,
        bool isNoReturn = false,
        bool isNothrow = false,
        C.GimpleVirtualTarget? virtualTarget = null)
    {
        C.GimplePlace? result = C.GimpleTypes.IsVoid(signature.ReturnType)
            ? null
            : C.GimpleTypes.IsAggregate(signature.ReturnType) ? CreateLocal("result", signature.ReturnType) : CreateTemporary(signature.ReturnType);

        C.GimpleUnwind unwind = isNothrow ? C.GimpleUnwind.Never : GetUnwind(isNoReturn);
        Emit(new C.GimpleCallStatement(isNoReturn ? null : result, callee, arguments, signature, signature.ReturnType, isNoReturn: isNoReturn, virtualTarget: virtualTarget, unwind: unwind));
        if (unwind.Normal is not null)
            StartBlock(unwind.Normal);
        return result;
    }

    private C.GimplePlace? EmitCall(FunctionSymbol function, params ImmutableArray<C.GimpleValue> arguments)
        => EmitCall(function, FunctionVariant.Complete, arguments);

    private C.GimplePlace? EmitCall(FunctionSymbol function, FunctionVariant variant, params ImmutableArray<C.GimpleValue> arguments)
    {
        C.FunctionSymbol symbol = GetFunction(function, variant);
        return EmitCall(CreateSymbolValue(symbol), symbol.FunctionType!, arguments, function.IsNoReturn, function.FunctionType.IsNoexcept);
    }

    /// <summary>Calls a function of the C++ library that does not throw</summary>
    private C.GimplePlace? EmitRuntimeCall(C.FunctionSymbol function, params ImmutableArray<C.GimpleValue> arguments)
        => EmitCall(CreateSymbolValue(function), function.FunctionType!, arguments, isNothrow: true);

    // Cleanups

    /// <summary>Runs the cleanups a jump leaves, which stay open for the code behind it</summary>
    private void EmitCleanups(int depth, C.GimplePlace? kept = null)
    {
        int? previous = _state.UnwindDepth;
        for (int i = _state.Cleanups.Count - 1; i >= depth && !IsTerminated; i--)
        {
            Cleanup cleanup = _state.Cleanups[i];
            _state.UnwindDepth = i;
            if (cleanup.Kind == CleanupKind.Scope && (kept is null || !ReferenceEquals(cleanup.Object, kept)))
                RunCleanup(cleanup);
        }

        _state.UnwindDepth = previous;
    }

    private void RunCleanup(Cleanup cleanup)
    {
        if (cleanup.Flag is null)
        {
            cleanup.Run!();
            return;
        }

        C.GimpleLabel destroy = CreateLabel("destroy"), end = CreateLabel("destroyed");
        C.GimpleValue flag = Load(cleanup.Flag);
        Emit(new C.GimpleCondStatement(C.GimpleTreeCode.NeExpr, flag, CreateZero(flag.Type), destroy, end));
        StartBlock(destroy);
        cleanup.Run!();
        StartBlock(end);
    }

    private void CloseCleanups(int depth)
    {
        for (int i = _state.Cleanups.Count - 1; i >= depth; i--)
        {
            Cleanup cleanup = _state.Cleanups[i];
            if (cleanup.IsExtended)
                continue;

            _state.Cleanups.RemoveAt(i);
            if (cleanup.Kind == CleanupKind.Scope && !IsTerminated)
                RunCleanup(cleanup);
        }
    }

    /// <summary>Lowers an expression that no other one contains and destroys its temporary objects afterwards</summary>
    private void LowerFullExpression(Action lower)
    {
        (Block? Block, int Index, int Depth) previous = (_state.FullExpressionBlock, _state.FullExpressionIndex, _state.ConditionalDepth);
        int depth = _state.Cleanups.Count;
        OpenFullExpression();
        lower();
        CloseCleanups(depth);
        (_state.FullExpressionBlock, _state.FullExpressionIndex, _state.ConditionalDepth) = previous;
    }

    private void OpenFullExpression()
    {
        if (IsTerminated)
            StartBlock(CreateLabel("unreachable"));
        _state.FullExpressionBlock = _state.Blocks[^1];
        _state.FullExpressionIndex = _state.FullExpressionBlock.Statements.Count;
        _state.ConditionalDepth = 0;
    }

    /// <summary>Has a temporary object destroyed at the end of the full expression, or with the variable that extends its life</summary>
    private void AddCleanup(C.GimplePlace place, TypeSymbol type, bool isExtended)
    {
        if (!NeedsDestruction(type))
            return;

        C.GimplePlace? flag = null;
        if (_state.ConditionalDepth > 0)
        {
            flag = CreateLocal("created", BoolType);
            _state.FullExpressionBlock!.Statements.Insert(_state.FullExpressionIndex++, C.GimpleAssignStatement.Single(flag, CreateInteger(0, BoolType)));
            Store(flag, CreateInteger(1, BoolType));
        }

        AddDestruction(place, type, flag: flag, isExtended: isExtended);
    }

    private void AddDestruction(C.GimplePlace place, TypeSymbol type, CleanupKind kind = CleanupKind.Scope, C.GimplePlace? flag = null, bool isExtended = false)
    {
        if (NeedsDestruction(type))
            _state.Cleanups.Add(new Cleanup(kind, () => Destroy(place, type), flag) { Object = place, IsExtended = isExtended });
    }

    private static bool NeedsDestruction(TypeSymbol type)
    {
        while (type is ArrayTypeSymbol array)
            type = array.ElementType.Type;
        return type is ClassSymbol @class && !@class.HasTrivialDestructor && !(@class.IsUnion && @class.IsAnonymous);
    }
}
