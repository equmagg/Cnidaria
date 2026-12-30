using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Cnidaria.Cs;

namespace Cnidaria.Java;

internal sealed partial class MethodLowerer
{
    ///<summary>Every constructor of an enum takes the name and the ordinal number of the constant first</summary>
    public const int ConstantParameterCount = 2;

    ///<summary>Writes the body of a method that the declaration of a record or an enum implies</summary>
    ///<param name="values">The field with all constants of an enum</param>
    public static Cs.BoundMethodBody LowerImplicitMethod(ModuleEmitter module, SourceMethodSymbol method, FieldSymbol? values)
    {
        var lowerer = new MethodLowerer(module, method.DeclaringType, module.Factory.Erasure.GetEmittedMethod(method));
        return lowerer.CreateBody([module.Factory.Return(values is null ? lowerer.CreateRecordResult(method) : lowerer.CreateEnumResult(values))]);
    }

    // Enums

    ///<summary>Writes the constructor of an enum constant with a body, which passes all its parameters on</summary>
    public static Cs.BoundMethodBody LowerConstantConstructor(ModuleEmitter module, BoundTypeBody typeBody, EmittedMethodSymbol constructor, MethodSymbol baseConstructor)
    {
        BoundNodeFactory factory = module.Factory;
        EmittedTypeSymbol type = constructor.DeclaringType;
        var lowerer = new MethodLowerer(module, typeBody.Type, constructor);
        List<Cs.BoundStatement> statements =
        [
            factory.Evaluate(factory.Call(factory.Base(type, (NamedTypeSymbol)type.BaseType!), baseConstructor, [.. constructor.Parameters.Select(factory.Parameter)])),
        ];
        lowerer.LowerInitializers(typeBody.InstanceInitializers, statements);
        return lowerer.CreateBody(statements);
    }

    ///<summary>Creates the constants before anything else of the enum runs, also the array with all of them</summary>
    private void LowerConstants(ImmutableArray<BoundInitializer> constants, FieldSymbol values, List<Cs.BoundStatement> statements)
    {
        for (int i = 0; i < constants.Length; i++)
        {
            var creation = (BoundObjectCreationExpression)constants[i].ValueOpt!;
            var type = (EmittedTypeSymbol)Erase(creation.Type);
            MethodSymbol constructor = type == _method.DeclaringType ? Erasure.GetMethod(creation.Constructor) : type.GetMembers().OfType<MethodSymbol>().First(static m => m.IsConstructor && !m.IsStatic);
            ImmutableArray<Cs.BoundExpression> arguments = [_factory.Literal(KnownTypes.String, constants[i].FieldOpt!.Name), _factory.Int(i), .. LowerExpressions(creation.Arguments)];
            Cs.BoundExpression constant = _factory.New(type, constructor, _factory.CoerceArguments(constructor, arguments));
            statements.Add(_factory.Evaluate(_factory.Assign(ReadConstant(constants[i]), _factory.Coerce(constant, _method.DeclaringType))));
        }

        statements.Add(_factory.Evaluate(_factory.Assign(_factory.Field(null, values), _factory.NewArray(_method.DeclaringType, [.. constants.Select(ReadConstant)]))));
    }

    private Cs.BoundExpression ReadConstant(BoundInitializer constant) => _factory.Field(null, Erasure.GetField(constant.FieldOpt!));

    private Cs.BoundExpression CreateEnumResult(FieldSymbol values)
    {
        Cs.BoundExpression array = _factory.Field(null, values);
        if (_method.Parameters.IsEmpty)
            return _factory.Convert(_factory.Call(array, BoundNodeFactory.FindMethod(array.Type.BaseType!, "Clone")), array.Type, Cs.ConversionKind.ExplicitReference);

        Cs.BoundExpression constant = _factory.CallRuntime(
            "FindConstant",
            _factory.Coerce(array, _compilation.TypeManager.GetArrayType(Erasure.Enum, 1)),
            _factory.Parameter(_method.Parameters[0]),
            _factory.Literal(KnownTypes.String, GetCanonicalName(_type)));
        return _factory.Coerce(constant, _method.DeclaringType);
    }

    private static string GetCanonicalName(SourceTypeSymbol type)
    {
        string name = type.Name;
        for (Symbol? container = type.ContainingSymbol; container is not null && container.Name.Length != 0; container = container.ContainingSymbol)
            name = $"{container.Name}.{name}";

        return name;
    }

    // Records

    private void AssignComponents(List<Cs.BoundStatement> statements)
    {
        for (int i = 0; i < _type.RecordComponents.Length; i++)
            statements.Add(_factory.Evaluate(_factory.Assign(ReadField(This(), i), _factory.Parameter(_method.Parameters[i]))));
    }

    private Cs.BoundExpression CreateRecordResult(SourceMethodSymbol method) => method.Name switch
    {
        "equals" when method.Parameters.Length == 1 => CreateRecordEquality(_factory.Parameter(_method.Parameters[0])),
        "hashCode" => CreateRecordHash(),
        "toString" => CreateRecordText(),
        _ => ReadField(This(), _type.RecordComponents.IndexOf(_type.RecordComponents.First(c => c.Accessor == method))),
    };

    private Cs.BoundExpression ReadField(Cs.BoundExpression instance, int index) => _factory.Field(instance, Erasure.GetField(_type.RecordComponents[index].Field));

    private Cs.BoundExpression CreateRecordEquality(Cs.BoundExpression other)
    {
        LocalSymbol record = NewLocal("record", This().Type);
        Cs.BoundExpression result = _factory.IsType(other, record.Type, record);
        for (int i = 0; i < _type.RecordComponents.Length; i++)
        {
            Cs.BoundExpression left = ReadField(This(), i);
            Cs.BoundExpression right = ReadField(_factory.Local(record), i);
            bool isSimple = TypeFacts.IsPrimitive(left.Type) && left.Type != KnownTypes.Float && left.Type != KnownTypes.Double;
            Cs.BoundExpression isEqual = isSimple
                ? _factory.Compare(BoundBinaryOperatorKind.Equals, left, right)
                : _factory.CallRuntime("AreEqual", BoxReference(left), BoxReference(right));
            result = _factory.Binary(BoundBinaryOperatorKind.LogicalAnd, KnownTypes.Boolean, result, isEqual);
        }

        return result;
    }

    private Cs.BoundExpression CreateRecordHash()
    {
        Cs.BoundExpression? result = null;
        for (int i = 0; i < _type.RecordComponents.Length; i++)
        {
            Cs.BoundExpression hash = _factory.CallRuntime("Hash", WidenToInt(BoxReference(ReadField(This(), i))));
            result = result is null ? hash : CombineHashes(result, hash);
        }

        return result ?? _factory.Int(0);
    }

    private Cs.BoundExpression CombineHashes(Cs.BoundExpression first, Cs.BoundExpression second)
        => _factory.Binary(BoundBinaryOperatorKind.Add, KnownTypes.Int, _factory.Binary(BoundBinaryOperatorKind.Multiply, KnownTypes.Int, first, _factory.Int(31)), second);

    private Cs.BoundExpression CreateRecordText()
    {
        var parts = new List<Cs.BoundExpression>();
        string separator = $"{_type.Name}[";
        for (int i = 0; i < _type.RecordComponents.Length; i++)
        {
            SourceFieldSymbol field = _type.RecordComponents[i].Field;
            parts.Add(_factory.Literal(KnownTypes.String, $"{separator}{field.Name}="));
            parts.Add(ToText(ReadField(This(), i)));
            separator = ", ";
        }

        parts.Add(_factory.Literal(KnownTypes.String, parts.Count == 0 ? $"{separator}]" : "]"));
        return Concatenate(parts);
    }

    private Cs.BoundExpression BoxReference(Cs.BoundExpression value) => TypeFacts.IsPrimitive(value.Type) ? value : Box(value);

    // The runtime support has no methods for the small integral types
    private Cs.BoundExpression WidenToInt(Cs.BoundExpression value)
        => TypeFacts.IntegerBits(value.Type) is 8 or 16 ? _factory.Convert(value, KnownTypes.Int, Cs.ConversionKind.ImplicitNumeric) : value;

    // Value classes

    ///<summary>Writes the method that compares the fields of two value objects</summary>
    ///<param name="baseMethod">Compares the fields of the superclass, absent for Object</param>
    public static Cs.BoundMethodBody LowerValueComparison(ModuleEmitter module, SourceTypeSymbol type, EmittedMethodSymbol method, MethodSymbol? baseMethod)
    {
        BoundNodeFactory factory = module.Factory;
        var lowerer = new MethodLowerer(module, type, method);
        Cs.BoundExpression other = factory.Parameter(method.Parameters[0]);
        Cs.BoundExpression? result = null;
        if (other.Type != lowerer.This().Type)
        {
            LocalSymbol value = lowerer.NewLocal("value", lowerer.This().Type);
            result = factory.IsType(other, value.Type, value);
            other = factory.Local(value);
        }

        if (baseMethod is not null)
            Add(factory.CallWithConversions(lowerer.CreateBase(), baseMethod, [other]));
        foreach (EmittedFieldSymbol field in GetInstanceFields(method.DeclaringType))
            Add(lowerer.CompareIdentity(lowerer.ReadField(lowerer.This(), field), lowerer.ReadField(other, field)));

        return lowerer.CreateBody([factory.Return(result ?? factory.Literal(module.Compilation.KnownTypes.Boolean, true))]);

        void Add(Cs.BoundExpression condition)
            => result = result is null ? condition : factory.Binary(BoundBinaryOperatorKind.LogicalAnd, condition.Type, result, condition);
    }

    ///<summary>Writes the method that hashes the fields of a value object</summary>
    ///<param name="baseMethod">Hashes the fields of the superclass, absent for Object</param>
    public static Cs.BoundMethodBody LowerValueHash(ModuleEmitter module, SourceTypeSymbol type, EmittedMethodSymbol method, MethodSymbol? baseMethod)
    {
        BoundNodeFactory factory = module.Factory;
        var lowerer = new MethodLowerer(module, type, method);
        Cs.BoundExpression result = baseMethod is null ? factory.Int(0) : factory.Call(lowerer.CreateBase(), baseMethod);
        foreach (EmittedFieldSymbol field in GetInstanceFields(method.DeclaringType))
        {
            Cs.BoundExpression value = lowerer.ReadField(lowerer.This(), field);
            result = lowerer.CombineHashes(result, TypeFacts.IsPrimitive(value.Type)
                ? factory.CallRuntime("Hash", lowerer.WidenToInt(value))
                : factory.CallRuntime("GetIdentityHash", lowerer.Box(value)));
        }

        return lowerer.CreateBody([factory.Return(result)]);
    }

    private static IEnumerable<EmittedFieldSymbol> GetInstanceFields(EmittedTypeSymbol type) => type.GetMembers().OfType<EmittedFieldSymbol>().Where(static f => !f.IsStatic);

    private Cs.BoundExpression CreateBase() => _factory.Base((NamedTypeSymbol)This().Type, (NamedTypeSymbol)This().Type.BaseType!);

    private Cs.BoundExpression CompareIdentity(Cs.BoundExpression left, Cs.BoundExpression right)
    {
        if (!TypeFacts.IsPrimitive(left.Type))
            return CompareReferences(left, right, Erasure.CanHoldValue(left.Type));

        return left.Type == KnownTypes.Float || left.Type == KnownTypes.Double
            ? _factory.CallRuntime("AreSame", left, right)
            : _factory.Compare(BoundBinaryOperatorKind.Equals, left, right);
    }

    ///<summary>Writes a method that reads a component for a pattern and wraps every exception of the accessor</summary>
    public static Cs.BoundMethodBody LowerMatchMethod(ModuleEmitter module, SourceMethodSymbol accessor, EmittedMethodSymbol method)
    {
        BoundNodeFactory factory = module.Factory;
        var lowerer = new MethodLowerer(module, accessor.DeclaringType, method);
        var caught = new LocalSymbol("caught", method, module.Compilation.KnownTypes.Throwable, []);
        return factory.MethodBody(method,
        [
            factory.Try(
                factory.Block([factory.Return(factory.Call(lowerer.This(), factory.Erasure.GetMethod(accessor)))]),
                [factory.Catch(caught.Type, caught, filter: null, factory.Block([factory.Throw(factory.CallRuntime("CreateMatchException", factory.Local(caught)))]))],
                finallyBody: null),
        ]);
    }
}
