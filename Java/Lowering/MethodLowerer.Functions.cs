using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Cnidaria.Cs;

namespace Cnidaria.Java;

internal sealed partial class MethodLowerer
{
    private LambdaSymbol? _lambda;
    private bool _usesThis;
    // The variables around the lambda expression, each has a parameter behind the declared ones
    private readonly List<Symbol> _lambdaCaptures = [];
    private readonly Dictionary<Symbol, ParameterSymbol> _lambdaCaptureParameters = new(ReferenceEqualityComparer.Instance);

    ///<summary>Returns the current instance or the one of an enclosing class</summary>
    private Cs.BoundExpression GetInstance(SourceTypeSymbol definition)
    {
        Cs.BoundExpression instance = This();
        for (SourceTypeSymbol type = _type; type != definition; type = (SourceTypeSymbol)type.ContainingSymbol!)
            instance = ReadField(instance, Erasure.GetOuterInstance(type)!);

        return instance;
    }

    private Cs.BoundExpression ReadField(Cs.BoundExpression instance, EmittedFieldSymbol field)
        => _factory.Field(instance, Erasure.FindMember<FieldSymbol>((NamedTypeSymbol)instance.Type, field));

    // Everything after it can use the fields, even the constructor of the superclass
    private void StoreOuterValues(List<Cs.BoundStatement> statements)
    {
        if (Erasure.GetOuterInstance(_type) is EmittedFieldSymbol outerInstance)
            statements.Add(_factory.Evaluate(_factory.Assign(ReadField(This(), outerInstance), _factory.Parameter(_method.Parameters[0]))));

        ImmutableArray<EmittedFieldSymbol> captures = Erasure.GetCaptures(_type);
        for (int i = 0; i < captures.Length; i++)
            statements.Add(_factory.Evaluate(_factory.Assign(ReadField(This(), captures[i]), _factory.Parameter(_method.Parameters[^(captures.Length - i)]))));
    }

    ///<summary>Returns the arguments together with what the constructor of an inner class needs besides them</summary>
    ///<param name="outerInstance">Absent for another constructor of the same class</param>
    private ImmutableArray<Cs.BoundExpression> AddOuterValues(MethodSymbol constructor, BoundExpression? outerInstance, ImmutableArray<BoundExpression> arguments)
    {
        ImmutableArray<Cs.BoundExpression> lowered = LowerExpressions(arguments);
        if (constructor.OriginalDefinition.ContainingSymbol is not SourceTypeSymbol type)
            return lowered;
        if (type.HasOuterInstance)
            lowered = lowered.Insert(0, outerInstance is null ? GetInstance((SourceTypeSymbol)type.ContainingSymbol!) : LowerOuterInstance(outerInstance));

        return lowered.AddRange(type.CapturedVariables.Select(c => ReadVariable(c.Variable)));
    }

    private Cs.BoundExpression LowerOuterInstance(BoundExpression instance)
    {
        Cs.BoundExpression lowered = LowerExpression(instance);
        while (instance is BoundConversionExpression conversion)
            instance = conversion.Operand;
        if (instance is BoundThisExpression)
            return lowered;

        var sideEffects = new List<Cs.BoundStatement>();
        lowered = Capture(lowered, sideEffects);
        sideEffects.Add(CheckNotNull(lowered));
        return _factory.Sequence([.. sideEffects], lowered);
    }

    private Cs.BoundStatement CheckNotNull(Cs.BoundExpression value) => _factory.Evaluate(_factory.CallRuntime("CheckNotNull", Box(value)));

    private Cs.BoundExpression LowerConstructorCall(BoundCallExpression call)
    {
        ImmutableArray<Cs.BoundExpression> arguments = AddOuterValues(call.Method, call.OuterInstanceOpt, call.Arguments);
        if (_type.IsEnum)
            arguments = arguments.InsertRange(0, _method.Parameters.Take(ConstantParameterCount).Select(_factory.Parameter));

        return _factory.CallWithConversions(LowerUnchecked(call.ReceiverOpt!), Erasure.GetMethod(call.Method), arguments);
    }

    ///<summary>Writes the body of a lambda expression as a method of the class around it</summary>
    ///<param name="method">Becomes static when the body does not use the current instance</param>
    ///<param name="captures">The variables whose values the method takes behind the declared parameters</param>
    public static Cs.BoundMethodBody LowerLambdaBody(ModuleEmitter module, SourceTypeSymbol type, BoundLambdaExpression lambda, EmittedMethodSymbol method, out ImmutableArray<Symbol> captures)
    {
        var lowerer = new MethodLowerer(module, type, method) { _lambda = lambda.Symbol };
        module.Factory.Erasure.DeclareLambda(lambda.Symbol, method);
        var statements = new List<Cs.BoundStatement>();
        lowerer.LowerStatement(lambda.Body, statements);
        if (!lowerer._usesThis)
            method.MethodKinds = MethodKinds.Static;

        captures = [.. lowerer._lambdaCaptures];
        return lowerer.CreateBody(statements);
    }

    private ParameterSymbol GetLambdaCapture(Symbol variable)
    {
        if (!_lambdaCaptureParameters.TryGetValue(variable, out ParameterSymbol? parameter))
        {
            _lambdaCaptureParameters.Add(variable, parameter = _method.AddParameter(variable.Name, Erase(Erasure.GetVariableType(variable))));
            _lambdaCaptures.Add(variable);
        }

        return parameter;
    }

    private Cs.BoundExpression LowerLambda(BoundLambdaExpression lambda)
    {
        var sideEffects = new List<Cs.BoundStatement>();
        if (lambda.ReceiverVariableOpt is LocalVariableSymbol receiver)
        {
            LocalSymbol local = GetLocal(receiver);
            sideEffects.Add(_factory.Store(local, LowerExpression(lambda.ReceiverOpt!)));
            sideEffects.Add(CheckNotNull(_factory.Local(local)));
        }

        LambdaFunction function = _module.GetFunction(lambda, _type, _method);
        IEnumerable<Cs.BoundExpression> values = function.Captures.Select(ReadVariable);
        if (!function.Method.IsStatic)
            values = values.Prepend(This());

        return _factory.Sequence([.. sideEffects], _module.CreateFunctionObject(function, _method, [.. values]));
    }
}
