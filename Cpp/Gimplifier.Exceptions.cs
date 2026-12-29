using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;

namespace Cnidaria.Cpp;

internal sealed partial class Gimplifier
{
    private enum CleanupKind : byte
    {
        /// <summary>Runs on every way out</summary>
        Scope,

        /// <summary>Runs only when an exception passes</summary>
        Exception,
        Try,

        /// <summary>Lets no exception pass</summary>
        Terminate,
    }

    // What is open in a function, up to the place that is lowered. With a flag it only runs when the flag is set
    private sealed class Cleanup(CleanupKind kind, Action? run = null, C.GimplePlace? flag = null)
    {
        public CleanupKind Kind { get; } = kind;
        public Action? Run { get; } = run;
        public C.GimplePlace? Flag { get; } = flag;

        /// <summary>Gets the object the cleanup destroys</summary>
        public C.GimplePlace? Object { get; init; }
        public ImmutableArray<BoundCatchClause> Handlers { get; init; } = [];

        /// <summary>Tells that the object outlives the full expression that creates it</summary>
        public bool IsExtended { get; set; }
        public UnwindPath? Path { get; set; }
    }

    // The way of an exception through what is open, which every call that starts from the same place shares
    private sealed class UnwindPath(Cleanup cleanup, UnwindPath? outer)
    {
        public Cleanup Cleanup { get; } = cleanup;
        public UnwindPath? Outer { get; } = outer;

        /// <summary>Tells that no handler of the function can see the exception before it ends the program</summary>
        public bool Terminates { get; } = cleanup.Kind == CleanupKind.Terminate || (cleanup.Kind != CleanupKind.Try && outer?.Terminates == true);
        public bool CatchesAll => Cleanup.Handlers.Any(static handler => handler.Variable is null);

        /// <summary>Gets the block a call unwinds to, null when no call does</summary>
        public C.GimpleLabel? LandingPad { get; set; }

        /// <summary>Gets the block an exception goes through, null when none does</summary>
        public C.GimpleLabel? Body { get; set; }
    }

    private const int CatchAllSelector = 1;
    private const string TypeInfoPrefix = "_ZTI";

    private readonly Dictionary<TypeSymbol, C.VariableSymbol> _typeInfos = [];
    private readonly Dictionary<string, C.VariableSymbol> _typeInfoTables = [];

    // Numbered alike in the whole unit, so that a handler keeps its number wherever its function is inlined
    private readonly Dictionary<TypeSymbol, int> _selectors = [];

    // Unwinding

    private UnwindPath? GetUnwindPath()
    {
        UnwindPath? path = null;
        int depth = _state.UnwindDepth ?? _state.Cleanups.Count;
        for (int i = 0; i < depth; i++)
        {
            Cleanup cleanup = _state.Cleanups[i];
            if (cleanup.Path is null || !ReferenceEquals(cleanup.Path.Outer, path))
                cleanup.Path = new UnwindPath(cleanup, path);
            path = cleanup.Path;
        }

        return path;
    }

    private C.GimpleUnwind GetUnwind(bool isNoReturn)
    {
        // An exception that leaves a destructor while another one is under way ends the program
        if (_state.IsUnwinding)
            return C.GimpleUnwind.Terminate;
        if (GetUnwindPath() is not UnwindPath path)
            return C.GimpleUnwind.Caller;
        if (path.Terminates)
            return C.GimpleUnwind.Terminate;

        _state.Exception ??= CreateTemporary(VoidPointerType);
        _state.Selector ??= CreateTemporary(IntType);
        GetUnwindBody(path);
        path.LandingPad ??= CreateLabel("landing_pad");
        return C.GimpleUnwind.To(path.LandingPad, isNoReturn ? null : CreateLabel("call_end"));
    }

    private C.GimpleLabel GetUnwindBody(UnwindPath? path)
    {
        if (path is null)
            return _state.Resume ??= CreateLabel("resume");
        if (path.Body is not null)
            return path.Body;

        path.Body = CreateLabel(path.Cleanup.Kind == CleanupKind.Try ? "handlers" : "cleanup");
        _state.UnwindPaths.Add(path);
        if (path.Cleanup.Kind != CleanupKind.Terminate && !path.CatchesAll)
            GetUnwindBody(path.Outer);
        return path.Body;
    }

    /// <summary>Writes what exceptions run on their way, which stays out of the way of the rest behind the end of the function</summary>
    private void EmitUnwindPaths()
    {
        _state.IsUnwinding = true;
        foreach (UnwindPath path in _state.UnwindPaths)
        {
            if (path.LandingPad is not null)
            {
                StartBlock(path.LandingPad);
                Emit(CreateLandingPad(path));
                Jump(path.Body!);
            }

            if (path.Cleanup.Kind == CleanupKind.Try)
                continue;

            StartBlock(path.Body!);
            if (path.Cleanup.Kind == CleanupKind.Terminate)
            {
                EmitResume(terminates: true);
                continue;
            }

            RunCleanup(path.Cleanup);
            Jump(GetUnwindBody(path.Outer));
        }

        if (_state.Resume is not null)
        {
            StartBlock(_state.Resume);
            EmitResume(terminates: false);
        }
    }

    // The unwinder has to know every handler of the function, since it looks for one before anything runs
    private C.GimpleLandingPadStatement CreateLandingPad(UnwindPath start)
    {
        var clauses = ImmutableArray.CreateBuilder<C.GimpleCatchClause>();
        bool hasCleanup = false;
        for (UnwindPath? path = start; path is not null; path = path.Outer)
        {
            hasCleanup |= path.Cleanup.Kind != CleanupKind.Try;
            foreach (BoundCatchClause handler in path.Cleanup.Handlers)
            {
                C.GimpleCatchClause clause = handler.Variable is null
                    ? new C.GimpleCatchClause(null, CatchAllSelector)
                    : new C.GimpleCatchClause(GetTypeInfo(GetCaughtType(handler.Variable).Type), GetSelector(handler.Variable));
                if (!clauses.Contains(clause))
                    clauses.Add(clause);
            }

            if (path.Cleanup.Kind == CleanupKind.Terminate || path.CatchesAll)
                break;
        }

        return new C.GimpleLandingPadStatement(_state.Exception!, _state.Selector!, clauses.ToImmutable(), hasCleanup);
    }

    private int GetSelector(VariableSymbol handler)
    {
        TypeSymbol type = GetCaughtType(handler).Type;
        if (!_selectors.TryGetValue(type, out int selector))
            _selectors.Add(type, selector = CatchAllSelector + 1 + _selectors.Count);
        return selector;
    }

    private void EmitResume(bool terminates)
        => Emit(new C.GimpleResumeStatement(
            CreateSymbolValue(GetRuntimeFunction(terminates ? "__cxa_call_terminate" : "_Unwind_Resume", VoidType, VoidPointerType)), _state.Exception!, _state.Selector!, terminates));

    // Try blocks

    /// <summary>Lowers a try block, given what lies in it</summary>
    /// <param name="isSubobject">Tells that the handlers belong to a constructor or destructor, which throw the exception again at their end</param>
    private void LowerTry(ImmutableArray<BoundCatchClause> handlers, Action lowerBlock, bool isSubobject)
    {
        int depth = _state.Cleanups.Count;
        _state.Cleanups.Add(new Cleanup(CleanupKind.Try) { Handlers = handlers });
        UnwindPath path = GetUnwindPath()!;
        lowerBlock();
        _state.Cleanups.RemoveRange(depth, _state.Cleanups.Count - depth);
        if (path.Body is null)
            return;

        C.GimpleLabel end = CreateLabel("try_end");
        Jump(end);
        StartBlock(path.Body);
        foreach (BoundCatchClause handler in handlers)
        {
            if (handler.Variable is null)
            {
                LowerHandler(handler, isSubobject);
                break;
            }

            C.GimpleLabel matched = CreateLabel("catch"), next = CreateLabel("catch_next");
            Emit(new C.GimpleCondStatement(C.GimpleTreeCode.EqExpr, _state.Selector!, CreateInteger(GetSelector(handler.Variable), IntType), matched, next));
            StartBlock(matched);
            LowerHandler(handler, isSubobject);
            Jump(end);
            StartBlock(next);
        }

        Jump(path.CatchesAll ? end : GetUnwindBody(path.Outer));
        StartBlock(end);
    }

    private void LowerHandler(BoundCatchClause handler, bool isSubobject)
    {
        int depth = _state.Cleanups.Count;
        _state.Scopes.Add(new OpenScope(handler.Block, depth));
        C.GimpleValue exception = _state.Exception!;
        C.GimplePlace? place = null;
        if (handler.Variable is VariableSymbol variable)
        {
            place = CreateLocal(variable.Name.Length == 0 ? "exception" : variable.Name, new C.QualifiedType(Translate(variable.Type.Type)));
            _state.Locals[variable] = place;
        }

        // The exception counts as caught once its copy exists, and a copy that throws ends the program
        bool isCopied = handler.Variable?.Type.Type is ClassSymbol;
        if (isCopied)
        {
            _state.CaughtObject = EmitRuntimeCall(GetRuntimeFunction("__cxa_get_exception_ptr", VoidPointerType, VoidPointerType), exception);
            _state.Cleanups.Add(new Cleanup(CleanupKind.Terminate));
            InitializeVariable();
            _state.Cleanups.RemoveAt(depth);
        }

        C.GimpleValue? caught = EmitRuntimeCall(GetRuntimeFunction("__cxa_begin_catch", VoidPointerType, VoidPointerType), exception);
        _state.Cleanups.Add(new Cleanup(CleanupKind.Scope, () => EmitRuntimeCall(GetRuntimeFunction("__cxa_end_catch", VoidType))));
        if (place is not null && !isCopied)
        {
            _state.CaughtObject = caught;
            InitializeVariable();
        }

        if (place is not null)
            AddDestruction(place, handler.Variable!.Type.Type);
        LowerStatement(handler.Block);
        if (isSubobject && !IsTerminated)
            Rethrow();
        _state.Scopes.RemoveAt(_state.Scopes.Count - 1);
        CloseCleanups(depth);

        void InitializeVariable() => LowerFullExpression(() => InitializeObject(place!, handler.Variable!.Type, handler.Initializer!));
    }

    private static QualifiedType GetCaughtType(VariableSymbol variable)
        => variable.Type.Type is ReferenceTypeSymbol reference ? reference.ReferredType : variable.Type;

    /// <summary>Gets what a handler catches. The conversion to its type can change a pointer, which the runtime therefore hands out by value</summary>
    private C.GimplePlace LowerExceptionObject(BoundExceptionObject expression)
    {
        C.QualifiedType type = Translate(expression.Type);
        C.GimpleValue caught = _state.CaughtObject!;
        if (expression.Type.Type is not PointerTypeSymbol)
            return Dereference(caught, type);

        C.GimplePlace pointer = CreateLocal("caught_pointer", VoidPointerType);
        Store(pointer, caught);
        return Reinterpret(pointer, type);
    }

    // Throwing

    private void Rethrow() => EmitThrow(GetRuntimeFunction("__cxa_rethrow", VoidType));

    private void EmitThrow(C.FunctionSymbol function, params ImmutableArray<C.GimpleValue> arguments)
        => EmitCall(CreateSymbolValue(function), function.FunctionType!, arguments, isNoReturn: true);

    private void LowerThrow(BoundThrowExpression expression)
    {
        if (expression.Value is not BoundExpression value)
        {
            Rethrow();
            return;
        }

        TypeSymbol type = value.Type.Type;
        C.GimpleValue thrown = EmitRuntimeCall(GetRuntimeFunction("__cxa_allocate_exception", VoidPointerType, SizeType), CreateInteger(_facts.SizeOf(type), SizeType))!;
        var release = new Cleanup(CleanupKind.Exception, () => EmitRuntimeCall(GetRuntimeFunction("__cxa_free_exception", VoidType, VoidPointerType), thrown));
        _state.Cleanups.Add(release);
        Initialize(Dereference(thrown, Translate(value.Type.Unqualified)), value);
        _state.Cleanups.Remove(release);

        C.FunctionType destructorType = _types.FunctionReturning(VoidType, [new C.ParameterSymbol("object", VoidPointerType, null)], hasPrototype: true, isVariadic: false);
        C.QualifiedType destructorPointer = PointerTo(new C.QualifiedType(destructorType));
        C.GimpleValue destructor = NeedsDestruction(type) ? AddressOf(CreateSymbolValue(GetDestructorHelper(type, destructorType)), destructorPointer) : CreateZero(destructorPointer);
        EmitThrow(
            GetRuntimeFunction("__cxa_throw", VoidType, VoidPointerType, VoidPointerType, destructorPointer),
            thrown,
            AddressOf(CreateSymbolValue(GetTypeInfo(type)), VoidPointerType),
            destructor);
    }

    // Type information

    /// <summary>Gets the std::type_info of a type without qualifiers</summary>
    private C.VariableSymbol GetTypeInfo(TypeSymbol type)
    {
        const int IncompleteTarget = 8, IncompleteOwner = 16, NoexceptTarget = 64;

        if (_typeInfos.TryGetValue(type, out C.VariableSymbol? symbol))
            return symbol;

        FunctionSymbol? key = type is ClassSymbol keyed ? FindKeyFunction(keyed) : null;
        if (key is not null && !_definitions.ContainsKey(key))
        {
            symbol = new C.VariableSymbol(_mangler.GetTypeInfoName(type), VoidPointerType, C.StorageClass.Extern, null);
            symbol.MarkAddressTaken();
            _typeInfos.Add(type, symbol);
            return symbol;
        }

        // What is known about an incomplete class cannot stand for what other units know
        bool isInternal = IsInternalType(type);
        bool isIncomplete = IsIncompleteClass(type) || type is PointerTypeSymbol incomplete && IsIncompleteClass(incomplete.PointeeType.Type)
            || type is MemberPointerTypeSymbol partial && (IsIncompleteClass(partial.MemberType.Type) || IsIncompleteClass(partial.ClassType));
        string name = _mangler.GetTypeInfoName(type);
        string kind;
        List<C.GimpleValue> words = [];
        switch (type)
        {
            case PointerTypeSymbol or MemberPointerTypeSymbol:
                var member = type as MemberPointerTypeSymbol;
                QualifiedType pointee = member?.MemberType ?? ((PointerTypeSymbol)type).PointeeType;
                TypeSymbol target = pointee.Type;
                var flags = (int)(pointee.Qualifiers & (TypeQualifiers.Const | TypeQualifiers.Volatile));
                if (IsIncompleteClass(target))
                    flags |= IncompleteTarget;
                if (member is not null && IsIncompleteClass(member.ClassType))
                    flags |= IncompleteOwner;
                if (target is FunctionTypeSymbol function && function.IsNoexcept)
                {
                    flags |= NoexceptTarget;
                    target = _tree.Types.WithNoexcept(function, isNoexcept: false);
                }

                kind = member is null ? "__pointer_type_info" : "__pointer_to_member_type_info";
                AddIntegers(flags, 0);
                words.Add(GetAddress(GetTypeInfo(target)));
                if (member is not null)
                    words.Add(GetAddress(GetTypeInfo(member.ClassType)));
                break;
            case FunctionTypeSymbol:
                kind = "__function_type_info";
                break;
            case ArrayTypeSymbol:
                kind = "__array_type_info";
                break;
            case EnumSymbol:
                kind = "__enum_type_info";
                break;
            case ClassSymbol @class when @class.Bases.IsEmpty:
                kind = "__class_type_info";
                break;
            case ClassSymbol @class when @class.Bases.Length == 1 && !@class.Bases[0].IsVirtual && @class.Bases[0].Accessibility == Accessibility.Public && @class.Layout!.GetBaseOffset(@class.Bases[0].Type) == 0
                && @class.IsPolymorphic == @class.Bases[0].Type.IsPolymorphic:
                kind = "__si_class_type_info";
                words.Add(GetAddress(GetTypeInfo(@class.Bases[0].Type)));
                break;
            case ClassSymbol @class:
                kind = "__vmi_class_type_info";
                AddIntegers(GetHierarchyFlags(@class), @class.Bases.Length);
                foreach (BaseClass @base in @class.Bases)
                {
                    words.Add(GetAddress(GetTypeInfo(@base.Type)));
                    long offset = @base.IsVirtual ? GetVirtualBaseEntry(@class, @base.Type) : @class.Layout!.GetBaseOffset(@base.Type);
                    words.Add(CreateInteger(offset << 8 | (@base.Accessibility == Accessibility.Public ? 2L : 0) | (@base.IsVirtual ? 1L : 0), VoidPointerType));
                }

                break;
            default:
                kind = "__fundamental_type_info";
                break;
        }

        // The star keeps types of the same name in different units apart
        string text = isInternal ? "*" + name[TypeInfoPrefix.Length..] : name[TypeInfoPrefix.Length..];
        QualifiedType character = TypeCatalog.Builtin(BuiltinTypeKind.Char);
        C.QualifiedType nameStorage = new(Translate(_tree.Types.ArrayOf(character, text.Length + 1).Type), C.TypeQualifiers.Const);
        C.VariableSymbol nameSymbol = AddDescription("_ZTS" + name[TypeInfoPrefix.Length..], nameStorage, isInternal, CreateString(text, character, nameStorage));
        words.Insert(0, GetTypeInfoTable(kind));
        words.Insert(1, GetAddress(nameSymbol));

        C.QualifiedType storage = new(_types.ArrayOf(new C.QualifiedType(VoidPointerType.Type, C.TypeQualifiers.Const), words.Count), C.TypeQualifiers.Const);
        symbol = AddDescription(name, storage, isInternal || isIncomplete, new C.GimpleInitializerList(null, storage, [.. words.Select((word, index) =>
            new C.GimpleInitializerListItem(null, default, new C.GimpleExpressionInitializer(null, VoidPointerType, word), index))]));
        _typeInfos.Add(type, symbol);
        return symbol;

        C.VariableSymbol AddDescription(string name, C.QualifiedType type, bool isLocal, C.GimpleInitializer initializer)
        {
            var variable = new C.VariableSymbol(name, type, isLocal ? C.StorageClass.Static : C.StorageClass.None, null) { IsMergeable = !isLocal && key is null };
            variable.MarkAddressTaken();
            AddGlobal(variable, initializer);
            return variable;
        }

        // Two neighbouring int members, which share a word where pointers are twice as long
        void AddIntegers(int first, int second)
        {
            if (_target.PointerSize == 4)
            {
                words.Add(CreateInteger(first, VoidPointerType));
                if (type is ClassSymbol)
                    words.Add(CreateInteger(second, VoidPointerType));
                return;
            }

            bool isLittle = _target.Endianness == TargetEndianness.Little;
            words.Add(CreateInteger((long)(isLittle ? second : first) << 32 | (uint)(isLittle ? first : second), VoidPointerType));
        }
    }

    private C.GimpleValue GetAddress(C.VariableSymbol variable) => new C.GimpleAddressOfExpression(CreateSymbolValue(variable), VoidPointerType);

    private static bool IsIncompleteClass(TypeSymbol type) => type is ClassSymbol && !type.IsComplete;

    // Tells whether a base class has several subobjects and whether several ways lead to a virtual one
    private static int GetHierarchyFlags(ClassSymbol @class)
    {
        const int Repeated = 1, Diamond = 2;

        int flags = 0;
        var seen = new HashSet<ClassSymbol>();
        var seenVirtual = new HashSet<ClassSymbol>();
        Visit(@class);
        return flags;

        void Visit(ClassSymbol current)
        {
            foreach (BaseClass @base in current.Bases)
            {
                if (@base.IsVirtual)
                {
                    if (!seenVirtual.Add(@base.Type))
                        flags |= Diamond;
                    if (seen.Contains(@base.Type))
                        flags |= Repeated;
                }
                else if (!seen.Add(@base.Type) || seenVirtual.Contains(@base.Type))
                {
                    flags |= Repeated;
                }

                Visit(@base.Type);
            }
        }
    }

    /// <summary>Gets the table pointer of a class of the C++ library that derives from std::type_info</summary>
    private C.GimpleValue GetTypeInfoTable(string kind)
    {
        const int EntryPoint = 2;

        if (!_typeInfoTables.TryGetValue(kind, out C.VariableSymbol? table))
        {
            C.QualifiedType type = new(_types.ArrayOf(new C.QualifiedType(VoidPointerType.Type, C.TypeQualifiers.Const), EntryPoint + 1), C.TypeQualifiers.Const);
            table = new C.VariableSymbol(string.Create(CultureInfo.InvariantCulture, $"_ZTVN10__cxxabiv1{kind.Length}{kind}E"), type, C.StorageClass.Extern, null);
            table.MarkAddressTaken();
            _typeInfoTables.Add(kind, table);
        }

        return new C.GimpleAddressOfExpression(
            new C.GimpleElementAccessExpression(CreateSymbolValue(table), CreateInteger(EntryPoint, IntType), VoidPointerType), VoidPointerType);
    }
}
