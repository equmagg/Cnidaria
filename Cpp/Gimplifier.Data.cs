using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;

namespace Cnidaria.Cpp;

internal sealed partial class Gimplifier
{
    // An address known at compile time, which is a plain number without a symbol
    private readonly record struct StaticAddress(C.TypedSymbol? Symbol, long Offset);

    private sealed record Global(C.VariableSymbol Symbol, C.GimplePlace Place, bool IsConstant);

    private readonly Dictionary<VariableSymbol, BoundVariableDeclaration> _variables;
    private readonly Dictionary<VariableSymbol, Global> _globals = [];
    private readonly HashSet<VariableSymbol> _unfinishedGlobals = [];
    private readonly Dictionary<(string Text, TypeSymbol Type), C.VariableSymbol> _strings = [];
    private readonly Dictionary<BoundTemporary, C.GimplePlace> _staticTemporaries = [];

    // A function lowered in several variants has its static variables only once
    private readonly Dictionary<VariableSymbol, C.VariableSymbol> _guards = [];
    private readonly Dictionary<TypeSymbol, C.FunctionSymbol> _destructorHelpers = [];
    private readonly List<BoundVariableDeclaration> _dynamicVariables = [];

    // Variables

    private void LowerVariables()
    {
        foreach (BoundVariableDeclaration declaration in _tree.Variables)
        {
            VariableSymbol variable = declaration.Variable;
            bool isUnused = IsInternal(variable) || variable.IsInline;
            if (NeedsDestruction(variable.Type.Type) || GetStaticInitializer(declaration) is null)
                _dynamicVariables.Add(declaration);
            else if (!isUnused)
                GetGlobal(variable);
        }
    }

    private C.GimplePlace GetGlobal(VariableSymbol variable) => GetGlobalInfo(variable).Place;

    private Global GetGlobalInfo(VariableSymbol variable)
    {
        if (_globals.TryGetValue(variable, out Global? global))
            return global;

        bool isDefined = _variables.TryGetValue(variable, out BoundVariableDeclaration? declaration);
        C.GimpleInitializer? initializer = null;
        if (isDefined && _unfinishedGlobals.Add(variable))
        {
            // The initializer can refer to the variable, which creates it before its contents are known
            initializer = GetStaticInitializer(declaration!);
            _unfinishedGlobals.Remove(variable);
            if (_globals.TryGetValue(variable, out global))
            {
                AddGlobal(global.Symbol, initializer);
                return global;
            }
        }

        bool isInternal = IsInternal(variable);
        bool isMergeable = isDefined && !isInternal && (variable.IsInline || variable.ContainingFunction is not null);

        // Units have to agree on the type of a variable they share, but only the one that defines it knows if it can be written to
        bool isConstant = variable.Type.IsConst && initializer is not null && !NeedsDestruction(variable.Type.Type) && !HasMutableMember(variable.Type.Type)
            && (isInternal || variable.Linkage == LanguageLinkage.C);
        C.QualifiedType type = Translate(variable.Type.Type.IsReference ? variable.Type : variable.Type with { Type = StripConst(variable.Type.Type) });
        C.TypeQualifiers qualifiers = (variable.Type.IsVolatile ? C.TypeQualifiers.Volatile : C.TypeQualifiers.None)
            | (isConstant || (!isDefined && variable.Linkage == LanguageLinkage.C && variable.Type.IsConst) ? C.TypeQualifiers.Const : C.TypeQualifiers.None);
        type = new C.QualifiedType(type.Type, qualifiers);

        string name = _mangler.GetName(variable);
        C.QualifiedType storage = GetAlignedStorage(name, type, variable.Alignment, out C.FieldSymbol? field);
        C.StorageClass storageClass = !isDefined ? C.StorageClass.Extern : variable.IsThreadLocal ? C.StorageClass.ThreadLocal : isInternal ? C.StorageClass.Static : C.StorageClass.None;
        var symbol = new C.VariableSymbol(name, storage, storageClass, null) { IsMergeable = isMergeable };
        symbol.MarkAddressTaken();
        global = new Global(symbol, UnwrapStorage(CreateSymbolValue(symbol), field), initializer is not null);
        _globals.Add(variable, global);
        if (!_unfinishedGlobals.Contains(variable))
            AddGlobal(symbol, initializer);
        return global;
    }

    // The qualifiers of an array sit on its elements
    private TypeSymbol StripConst(TypeSymbol type)
        => type is ArrayTypeSymbol array
            ? _tree.Types.ArrayOf(new QualifiedType(StripConst(array.ElementType.Type), array.ElementType.Qualifiers & ~TypeQualifiers.Const), array.Length).Type
            : type;

    private static bool HasMutableMember(TypeSymbol type)
    {
        while (type is ArrayTypeSymbol array)
            type = array.ElementType.Type;
        return type is ClassSymbol @class && (@class.Fields.Any(static field => field.IsMutable || HasMutableMember(field.Type.Type)) || @class.Bases.Any(static @base => HasMutableMember(@base.Type)));
    }

    private void AddGlobal(C.VariableSymbol symbol, C.GimpleInitializer? initializer)
    {
        if (initializer is not null && !ReferenceEquals(initializer.TargetType.Type, symbol.Type.Type) && symbol.Type.Type is C.TagType tagType && tagType.Symbol.Fields is [C.FieldSymbol field] && field.Name == "value")
            initializer = new C.GimpleInitializerList(null, symbol.Type, [new C.GimpleInitializerListItem(null, default, initializer, -1)]);
        _members.Add(new C.GimpleGlobalDeclaration(null, symbol.StorageClass, [new C.GimpleVariableDeclaration(symbol, symbol.Type, symbol.StorageClass, initializer, null)]));
    }

    private C.VariableSymbol GetStringLiteral(BoundStringLiteral literal)
    {
        var array = (ArrayTypeSymbol)literal.Type.Type;
        QualifiedType element = array.ElementType.Unqualified;
        TypeSymbol type = _tree.Types.ArrayOf(element, array.Length).Type;
        if (_strings.TryGetValue((literal.Value, type), out C.VariableSymbol? symbol))
            return symbol;

        C.QualifiedType storage = new(Translate(type), C.TypeQualifiers.Const);
        symbol = new C.VariableSymbol(string.Create(CultureInfo.InvariantCulture, $".string.{_strings.Count}"), storage, C.StorageClass.Static, null);
        symbol.MarkAddressTaken();
        _strings.Add((literal.Value, type), symbol);
        AddGlobal(symbol, CreateString(literal.Value, element, storage));
        return symbol;
    }

    private C.GimpleInitializer CreateString(string text, QualifiedType element, C.QualifiedType type)
    {
        ImmutableArray<int> units = GetStringUnits(text, _facts.SizeOf(element.Type));
        C.QualifiedType elementType = Translate(element);
        return new C.GimpleInitializerList(null, type, [.. units.Select((unit, index) =>
            new C.GimpleInitializerListItem(null, default, new C.GimpleExpressionInitializer(null, elementType, CreateInteger(unit, elementType)), index))]);
    }

    internal static ImmutableArray<int> GetStringUnits(string text, long size)
    {
        switch (size)
        {
            case 1:
                return [.. C.NarrowStringEncoding.GetBytes(text).Select(static unit => (int)unit)];

            case 2:
                return [.. text.Select(static unit => (int)unit)];

            default:
                var units = ImmutableArray.CreateBuilder<int>(text.Length);
                for (int i = 0; i < text.Length; i++)
                {
                    bool isPair = char.IsHighSurrogate(text[i]) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]);
                    units.Add(isPair ? char.ConvertToUtf32(text[i], text[++i]) : text[i]);
                }

                return units.ToImmutable();
        }
    }

    // Constant initializers

    /// <summary>Gets the contents of a variable that needs no code to initialize, or null</summary>
    private C.GimpleInitializer? GetStaticInitializer(BoundVariableDeclaration declaration)
        => declaration.Initializer is BoundExpression value
            ? GetStaticInitializer(declaration.Variable.Type, value)
            : CreateZeroInitializer(declaration.Variable.Type.Type, Translate(declaration.Variable.Type));

    private C.GimpleInitializer CreateZeroInitializer(C.QualifiedType type)
        => C.GimpleTypes.IsAggregate(type) ? new C.GimpleInitializerList(null, type, []) : new C.GimpleExpressionInitializer(null, type, CreateZero(type));

    private C.GimpleInitializer? GetStaticInitializer(QualifiedType type, BoundExpression value)
    {
        C.QualifiedType target = Translate(type);
        if (type.Type.IsReference)
            return EvaluatePlace(value) is StaticAddress place ? CreateAddress(place, target) : null;

        switch (value)
        {
            case BoundDefaultMemberInitializer initializer:
                return GetStaticInitializer(type, initializer.Value!);

            case BoundZeroInitialization:
                return CreateZeroInitializer(type.Type, target);

            case BoundStringLiteral text:
                return CreateString(text.Value, ((ArrayTypeSymbol)type.Type).ElementType.Unqualified, target);

            case BoundAggregate aggregate:
                return GetStaticAggregate(target, aggregate);
        }

        if (IsAggregate(type.Type))
            return null;
        if (type.Type is MemberPointerTypeSymbol pointer)
            return GetStaticMemberPointer(pointer, value);
        if (value.ConstantValue is ConstantValue constant)
            return new C.GimpleExpressionInitializer(null, target, CreateConstant(constant, target));
        return type.Type is PointerTypeSymbol && EvaluatePointer(value) is StaticAddress address ? CreateAddress(address, target) : null;
    }

    private C.GimpleExpressionInitializer CreateAddress(StaticAddress address, C.QualifiedType type)
    {
        if (address.Symbol is null)
            return new C.GimpleExpressionInitializer(null, type, CreateInteger(address.Offset, type));

        address.Symbol.MarkAddressTaken();
        C.GimplePlace place = CreateSymbolValue(address.Symbol);
        if (address.Offset != 0)
            place = new C.GimpleElementAccessExpression(place, CreateInteger(address.Offset, DifferenceType), ByteType);
        return new C.GimpleExpressionInitializer(null, type, new C.GimpleAddressOfExpression(place, WithoutQualifiers(type)));
    }

    private C.GimpleInitializer? GetStaticAggregate(C.QualifiedType type, BoundAggregate aggregate)
    {
        var items = ImmutableArray.CreateBuilder<C.GimpleInitializerListItem>();
        if (aggregate.Type.Type is ArrayTypeSymbol array)
        {
            C.GimpleInitializer? filler = null;
            if (aggregate.Filler is not null && !IsZero(aggregate.Filler) && (filler = GetStaticInitializer(array.ElementType, aggregate.Filler)) is null)
                return null;

            long next = 0;
            foreach (BoundAggregateElement element in aggregate.Elements)
            {
                for (; filler is not null && next < element.Index; next++)
                    items.Add(new C.GimpleInitializerListItem(null, default, filler, next));
                if (GetStaticInitializer(array.ElementType, element.Value) is not C.GimpleInitializer value)
                    return null;
                items.Add(new C.GimpleInitializerListItem(null, default, value, element.Index));
                next = element.Index + 1;
            }

            for (; filler is not null && next < array.Length; next++)
                items.Add(new C.GimpleInitializerListItem(null, default, filler, next));
            return new C.GimpleInitializerList(null, type, items.ToImmutable());
        }

        var @class = (ClassSymbol)aggregate.Type.Type;
        C.TagSymbol tag = ((C.TagType)type.Type).Symbol;
        if (@class.Fields.Any(static field => field.IsBitField))
            return GetByteImage(type, aggregate);

        Dictionary<Symbol, BoundAggregateElement> values = aggregate.Elements.ToDictionary(static element => element.Member!);
        foreach (C.FieldSymbol field in tag.Fields)
        {
            if (_origins[field] is not Symbol member)
                continue;

            if (!values.TryGetValue(member, out BoundAggregateElement element))
            {
                if (!@class.IsUnion)
                    items.Add(new C.GimpleInitializerListItem(null, default, CreateZeroInitializer(member is FieldSymbol missing ? missing.Type.Type : (TypeSymbol)member, field.Type), -1));
                continue;
            }

            QualifiedType memberType = member is FieldSymbol typed ? typed.Type : element.Value.Type;
            C.GimpleInitializer? value = element.Value is BoundAggregate nested && member is ClassSymbol ? GetStaticAggregate(field.Type, nested) : GetStaticInitializer(memberType, element.Value);
            if (value is null)
                return null;
            items.Add(new C.GimpleInitializerListItem(null, default, value, @class.IsUnion ? field.Ordinal : -1));
        }

        // What an empty part takes to initialize is lost here, so it has to be nothing
        if (aggregate.Elements.Any(static element => IsWithoutStorage(element.Member) && element.Value is not (BoundZeroInitialization or BoundAggregate)))
            return null;
        return new C.GimpleInitializerList(null, type, items.ToImmutable());
    }

    private C.GimpleInitializerList? GetByteImage(C.QualifiedType type, BoundAggregate aggregate)
    {
        byte[] image = new byte[_target.SizeOf(type)];
        return TryWrite(image, 0, type, aggregate) ? CreateByteImage(type, image) : null;
    }

    private C.GimpleInitializerList CreateByteImage(C.QualifiedType type, byte[] image)
        => new(null, type, [.. image.Select(unit => new C.GimpleInitializerListItem(null, default, new C.GimpleExpressionInitializer(null, ByteType, CreateInteger(unit, ByteType)), -1))], isByteImage: true);

    private bool TryWrite(byte[] image, long offset, C.QualifiedType type, BoundExpression value)
    {
        switch (value)
        {
            case BoundZeroInitialization:
                WriteNullMembers(image, offset, value.Type.Type, isComplete: true);
                return true;

            case BoundMemberPointer pointer:
                if (pointer.Member is not FieldSymbol data)
                    return false;
                Write(image, offset, GetMemberOffset(pointer, data), 0, _target.PointerSize * 8, _target.PointerSize);
                return true;

            case BoundDefaultMemberInitializer initializer:
                return !initializer.IsGLValue && TryWrite(image, offset, type, initializer.Value!);

            case BoundStringLiteral text:
                long unitSize = _facts.SizeOf(((ArrayTypeSymbol)text.Type.Type).ElementType.Type);
                foreach (int unit in GetStringUnits(text.Value, unitSize))
                {
                    Write(image, offset, unit, 0, checked((int)unitSize * 8), checked((int)unitSize));
                    offset += unitSize;
                }

                return true;

            case BoundAggregate aggregate when aggregate.Type.Type is ArrayTypeSymbol array:
                C.QualifiedType element = Translate(array.ElementType);
                int size = _target.SizeOf(element);
                Dictionary<long, BoundExpression> elements = aggregate.Elements.ToDictionary(static item => item.Index, static item => item.Value);
                for (long i = 0; i < array.Length; i++)
                {
                    if (elements.TryGetValue(i, out BoundExpression? part) || (part = aggregate.Filler) is not null)
                    {
                        if (array.ElementType.Type.IsReference || !TryWrite(image, offset + i * size, element, part))
                            return false;
                    }
                }

                return true;

            case BoundAggregate aggregate:
                C.TagSymbol tag = ((C.TagType)type.Type).Symbol;
                foreach (BoundAggregateElement item in aggregate.Elements)
                {
                    if (IsWithoutStorage(item.Member))
                    {
                        if (item.Value is BoundZeroInitialization or BoundAggregate)
                            continue;
                        return false;
                    }

                    C.FieldSymbol field = _fields[new MemberKey(tag, item.Member)];
                    C.FieldPlacement placement = _target.GetFieldPlacement(field);
                    if (item.Value.IsGLValue)
                        return false;
                    if (!placement.IsBitField)
                    {
                        if (!TryWrite(image, offset + placement.ByteOffset, field.Type, item.Value))
                            return false;
                        continue;
                    }

                    BoundExpression stored = item.Value is BoundDefaultMemberInitializer @default ? @default.Value! : item.Value;
                    if (stored is not BoundZeroInitialization && stored.ConstantValue is null)
                        return false;
                    Write(image, offset + placement.ByteOffset, stored.ConstantValue?.Integer ?? 0, placement.BitOffset, placement.BitWidth, _target.SizeOf(field.Type));
                }

                return true;
        }

        if (value.ConstantValue is not ConstantValue constant || IsAggregate(value.Type.Type))
            return false;

        if (value.Type.Type is MemberPointerTypeSymbol)
        {
            WriteNullMembers(image, offset, value.Type.Type, isComplete: true);
            return true;
        }

        int width = _target.SizeOf(type);
        Int128 bits = !C.GimpleTypes.IsFloating(type)
            ? constant.Integer
            : width == 4 ? BitConverter.SingleToUInt32Bits((float)GetFloating(constant)) : BitConverter.DoubleToUInt64Bits(GetFloating(constant));
        Write(image, offset, bits, 0, Math.Min(width, 16) * 8, width);
        return true;

        static double GetFloating(ConstantValue constant) => constant.IsFloating ? constant.Floating : (double)constant.Integer;
    }

    private void Write(byte[] image, long offset, Int128 value, int bitOffset, int bitWidth, int size)
    {
        UInt128 bits = unchecked((UInt128)(value & GetMask(bitWidth))) << bitOffset;
        for (int i = 0; i < Math.Min(size, 16); i++)
        {
            int shift = (_target.Endianness == TargetEndianness.Little ? i : size - 1 - i) * 8;
            image[offset + i] |= (byte)(bits >> shift);
        }
    }

    // Constant addresses

    /// <summary>Finds the object or function a glvalue refers to if that is known at compile time</summary>
    private StaticAddress? EvaluatePlace(BoundExpression expression)
    {
        switch (expression)
        {
            case BoundSymbolExpression name when name.Symbol is FunctionSymbol function:
                return new StaticAddress(GetFunction(function), 0);

            case BoundSymbolExpression name when name.Symbol is VariableSymbol variable && !variable.IsAutomatic && !variable.IsThreadLocal && !variable.Type.Type.IsReference:
                return new StaticAddress(GetGlobalInfo(variable).Symbol, 0);

            case BoundStringLiteral text:
                return new StaticAddress(GetStringLiteral(text), 0);

            case BoundTypeInfo info when info.Operand is null:
                return new StaticAddress(GetTypeInfo(info.OperandType), 0);

            case BoundFieldAccess access when !access.Field.Type.Type.IsReference && !access.Field.IsBitField:
                return Move(EvaluatePlace(access.Receiver), ((ClassSymbol)access.Receiver.Type.Type).Layout!.GetPlacement(access.Field).ByteOffset);

            case BoundUnaryExpression unary when unary.Operator == UnaryOperatorKind.Dereference:
                return EvaluatePointer(unary.Operand);

            case BoundConversion conversion when conversion.Conversion == ConversionKind.Reinterpret:
                return EvaluatePlace(conversion.Operand);

            case BoundConversion conversion when conversion.Conversion is ConversionKind.DerivedToBase or ConversionKind.BaseToDerived:
                return Move(EvaluatePlace(conversion.Operand), GetConversionOffset(conversion.Conversion, conversion.Operand.Type.Type, conversion.Type.Type));

            case BoundTemporary temporary when temporary.ExtendingVariable is VariableSymbol variable && !variable.IsAutomatic && !NeedsDestruction(temporary.Type.Type):
                return GetStaticInitializer(temporary.Type, temporary.Value) is C.GimpleInitializer initializer
                    && GetStaticTemporary(temporary, variable, initializer) is C.GimpleSymbolValue symbolValue && symbolValue.Symbol is C.VariableSymbol symbol
                    ? new StaticAddress(symbol, 0)
                    : null;

            default:
                return null;
        }
    }

    private StaticAddress? EvaluatePointer(BoundExpression expression)
    {
        if (expression.ConstantValue is ConstantValue constant)
            return new StaticAddress(null, unchecked((long)constant.Integer));

        switch (expression)
        {
            case BoundUnaryExpression unary when unary.Operator == UnaryOperatorKind.AddressOf:
                return EvaluatePlace(unary.Operand);

            case BoundConversion conversion when conversion.Conversion is ConversionKind.ArrayToPointer or ConversionKind.FunctionToPointer && conversion.Operand.IsGLValue:
                return EvaluatePlace(conversion.Operand);

            case BoundConversion conversion when conversion.Conversion == ConversionKind.Reinterpret && conversion.Operand.Type.Type is PointerTypeSymbol:
                return EvaluatePointer(conversion.Operand);

            case BoundConversion conversion when conversion.Conversion == ConversionKind.NullToPointer:
                return new StaticAddress(null, 0);

            case BoundConversion conversion when conversion.Conversion == ConversionKind.IntegerToPointer && conversion.Operand.ConstantValue is ConstantValue number:
                return new StaticAddress(null, unchecked((long)number.Integer));

            case BoundConversion conversion when conversion.Conversion is ConversionKind.DerivedToBase or ConversionKind.BaseToDerived:
                StaticAddress? pointer = EvaluatePointer(conversion.Operand);
                return pointer is StaticAddress address && address.Symbol is null && address.Offset == 0
                    ? pointer
                    : Move(pointer, GetConversionOffset(conversion.Conversion, ((PointerTypeSymbol)conversion.Operand.Type.Type).PointeeType.Type, ((PointerTypeSymbol)conversion.Type.Type).PointeeType.Type));

            case BoundBinaryExpression binary when binary.Operator is BinaryOperatorKind.PointerAdd or BinaryOperatorKind.PointerSubtract && binary.Right.ConstantValue is ConstantValue index:
                long distance = checked((long)index.Integer * _facts.SizeOf(((PointerTypeSymbol)binary.Type.Type).PointeeType.Type));
                return Move(EvaluatePointer(binary.Left), binary.Operator == BinaryOperatorKind.PointerAdd ? distance : -distance);

            default:
                return null;
        }
    }

    private static StaticAddress? Move(StaticAddress? address, long? distance) => address is StaticAddress known && distance is long offset ? known with { Offset = checked(known.Offset + offset) } : null;

    private static long? GetConversionOffset(ConversionKind kind, TypeSymbol from, TypeSymbol to)
    {
        var derived = (ClassSymbol)(kind == ConversionKind.DerivedToBase ? from : to);
        (ClassSymbol? virtualBase, long offset) = FindBase(derived, (ClassSymbol)(kind == ConversionKind.DerivedToBase ? to : from));
        if (virtualBase is not null)
            return null;
        return kind == ConversionKind.DerivedToBase ? offset : -offset;
    }

    // Initialization at run time

    private void LowerInitializerFunction()
    {
        if (_dynamicVariables.Count == 0)
            return;

        InitializerName = "_GLOBAL__sub_I_" + _unitName;
        C.FunctionType type = _types.FunctionReturning(VoidType, [], hasPrototype: true, isVariadic: false);
        var symbol = new C.FunctionSymbol(InitializerName, new C.QualifiedType(type), C.StorageClass.None, C.FunctionSpecifiers.NoInline, isDefinition: true, null);
        LowerSyntheticFunction(symbol, () =>
        {
            foreach (BoundVariableDeclaration declaration in _dynamicVariables)
            {
                VariableSymbol variable = declaration.Variable;
                if (variable.IsThreadLocal)
                    throw new LoweringException($"The initialization of the thread-local variable '{variable}' at run time is not supported yet.", declaration.Syntax);

                // Every unit that sees an inline variable tries to initialize it
                if (variable.IsInline && !IsInternal(variable))
                    LowerGuarded(GetGuard(variable), isThreadSafe: false, () => InitializeGlobal(declaration));
                else
                    InitializeGlobal(declaration);
            }
        });
    }

    private void InitializeGlobal(BoundVariableDeclaration declaration)
    {
        VariableSymbol variable = declaration.Variable;
        Global global = GetGlobalInfo(variable);
        if (!global.IsConstant)
            LowerFullExpression(() => InitializeObject(global.Place, variable.Type, declaration.Initializer!));
        RegisterDestructor(global.Place, variable.Type.Type);
    }

    private C.VariableSymbol GetGuard(VariableSymbol variable)
    {
        if (_guards.TryGetValue(variable, out C.VariableSymbol? guard))
            return guard;

        bool isInternal = IsInternal(variable);
        guard = new C.VariableSymbol(_mangler.GetName("GV", variable), _types.Builtin(C.BuiltinTypeKind.LongLong), isInternal ? C.StorageClass.Static : C.StorageClass.None, null) { IsMergeable = !isInternal };
        guard.MarkAddressTaken();
        _guards.Add(variable, guard);
        AddGlobal(guard, CreateZeroInitializer(guard.Type));
        return guard;
    }

    /// <summary>Runs an initialization once, which the first byte of the guard records</summary>
    private void LowerGuarded(C.VariableSymbol guard, bool isThreadSafe, Action initialize)
    {
        C.GimpleLabel start = CreateLabel("initialize"), end = CreateLabel("initialized");
        C.GimpleValue address = AddressOf(CreateSymbolValue(guard), PointerTo(guard.Type));
        C.GimpleValue state;
        if (isThreadSafe)
        {
            state = _atomics.Load(Convert(address, C.AtomicEmitter.GetAddressType(ByteType)), ByteType, C.MemoryOrder.Acquire);
        }
        else
        {
            C.GimpleTemporaryValue flag = CreateTemporary(ByteType);
            Emit(C.GimpleAssignStatement.Single(flag, Dereference(address, ByteType)));
            state = flag;
        }
        Emit(new C.GimpleCondStatement(C.GimpleTreeCode.EqExpr, state, CreateZero(ByteType), start, end));
        StartBlock(start);
        if (!isThreadSafe)
        {
            Store(Dereference(address, ByteType), CreateInteger(1, ByteType));
            initialize();
            StartBlock(end);
            return;
        }

        C.GimpleLabel acquired = CreateLabel("guard_acquired");
        C.GimpleValue isFirst = EmitRuntimeCall(GetRuntimeFunction("__cxa_guard_acquire", IntType, PointerTo(guard.Type)), address)!;
        Emit(new C.GimpleCondStatement(C.GimpleTreeCode.NeExpr, isFirst, CreateZero(IntType), acquired, end));
        StartBlock(acquired);
        var abort = new Cleanup(CleanupKind.Exception, () => EmitRuntimeCall(GetRuntimeFunction("__cxa_guard_abort", VoidType, PointerTo(guard.Type)), address));
        _state.Cleanups.Add(abort);
        initialize();
        _state.Cleanups.Remove(abort);
        EmitRuntimeCall(GetRuntimeFunction("__cxa_guard_release", VoidType, PointerTo(guard.Type)), address);
        StartBlock(end);
    }

    private void LowerStaticLocal(BoundVariableDeclaration declaration)
    {
        VariableSymbol variable = declaration.Variable;
        _variables[variable] = declaration;
        bool isStatic = GetStaticInitializer(declaration) is not null;
        if (isStatic && !NeedsDestruction(variable.Type.Type))
        {
            GetGlobal(variable);
            return;
        }

        if (variable.IsThreadLocal)
            throw new LoweringException($"The initialization of the thread-local variable '{variable}' at run time is not supported yet.", declaration.Syntax);
        LowerGuarded(GetGuard(variable), isThreadSafe: true, () => InitializeGlobal(declaration));
    }

    private C.GimplePlace LowerStaticTemporary(BoundTemporary temporary, VariableSymbol variable)
    {
        C.GimplePlace place = GetStaticTemporary(temporary, variable, null);
        Initialize(place, temporary.Value);
        RegisterDestructor(place, temporary.Type.Type);
        return place;
    }

    private C.GimplePlace GetStaticTemporary(BoundTemporary temporary, VariableSymbol variable, C.GimpleInitializer? initializer)
    {
        if (_staticTemporaries.TryGetValue(temporary, out C.GimplePlace? place))
            return place;

        bool isInternal = IsInternal(variable);
        int ordinal = _staticTemporaries.Count;
        string name = _mangler.GetName("GR", variable) + (isInternal ? string.Create(CultureInfo.InvariantCulture, $"{ordinal}_") : "_");
        C.QualifiedType type = WithoutQualifiers(Translate(temporary.Type));
        var symbol = new C.VariableSymbol(name, type, isInternal ? C.StorageClass.Static : C.StorageClass.None, null) { IsMergeable = !isInternal };
        symbol.MarkAddressTaken();
        place = CreateSymbolValue(symbol);
        _staticTemporaries.Add(temporary, place);
        AddGlobal(symbol, initializer ?? CreateZeroInitializer(temporary.Type.Type, type));
        return place;
    }

    /// <summary>Has an object with static storage destroyed when the program ends</summary>
    private void RegisterDestructor(C.GimplePlace place, TypeSymbol type)
    {
        if (!NeedsDestruction(type))
            return;

        C.FunctionType handlerType = _types.FunctionReturning(VoidType, [new C.ParameterSymbol("object", VoidPointerType, null)], hasPrototype: true, isVariadic: false);
        C.QualifiedType handlerPointer = PointerTo(new C.QualifiedType(handlerType));
        C.FunctionSymbol register = GetRuntimeFunction("__cxa_atexit", IntType, handlerPointer, VoidPointerType, VoidPointerType);
        C.FunctionSymbol handler = GetDestructorHelper(type, handlerType);
        EmitRuntimeCall(register, AddressOf(CreateSymbolValue(handler), handlerPointer), AddressOf(place, VoidPointerType), CreateZero(VoidPointerType));
    }

    private C.FunctionSymbol GetDestructorHelper(TypeSymbol type, C.FunctionType handlerType)
    {
        if (_destructorHelpers.TryGetValue(type, out C.FunctionSymbol? helper))
            return helper;

        helper = new C.FunctionSymbol(
            string.Create(CultureInfo.InvariantCulture, $"__destroy.{_destructorHelpers.Count}"),
            new C.QualifiedType(handlerType), C.StorageClass.Static, C.FunctionSpecifiers.None, isDefinition: true, null);
        _destructorHelpers.Add(type, helper);
        LowerSyntheticFunction(helper, () => Destroy(Dereference(CreateSymbolValue(handlerType.Parameters[0]), Translate(new QualifiedType(type))), type));
        return helper;
    }
}
