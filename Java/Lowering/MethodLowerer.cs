using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Cnidaria.Cs;

namespace Cnidaria.Java;

///<summary>Rewrites the body of one method to the bound nodes that the shared IL emitter accepts</summary>
internal sealed partial class MethodLowerer
{
    private readonly ModuleEmitter _module;
    private readonly Compilation _compilation;
    private readonly BoundNodeFactory _factory;
    private readonly SourceTypeSymbol _type;
    private readonly EmittedMethodSymbol _method;
    private readonly Dictionary<LocalVariableSymbol, LocalSymbol> _locals = new(ReferenceEqualityComparer.Instance);
    // Set as soon as an expression contains a try statement, which needs an empty evaluation stack
    private bool _needsSpilling;

    private MethodLowerer(ModuleEmitter module, SourceTypeSymbol type, EmittedMethodSymbol method)
    {
        _module = module;
        _compilation = module.Compilation;
        _factory = module.Factory;
        _type = type;
        _method = method;
    }

    private KnownTypes KnownTypes => _compilation.KnownTypes;
    private Erasure Erasure => _factory.Erasure;

    private Cs.BoundExpression This()
    {
        _usesThis = true;
        return _factory.This((NamedTypeSymbol)Erase(KnownTypes.Relations.GetThisType(_type)));
    }

    private TypeSymbol Erase(TypeSymbol type) => Erasure.GetType(type);

    // Entry points

    public static Cs.BoundMethodBody Lower(ModuleEmitter module, BoundTypeBody typeBody, BoundMethodBody body)
    {
        var lowerer = new MethodLowerer(module, typeBody.Type, module.Factory.Erasure.GetEmittedMethod(body.Method));
        var statements = new List<Cs.BoundStatement>();
        if (body.Method.IsConstructor)
            lowerer.StoreOuterValues(statements);

        // A constructor that calls another one of the class leaves the fields to that one
        ImmutableArray<BoundInitializer> initializers = body.Method.IsConstructor && !body.CallsOwnConstructor ? typeBody.InstanceInitializers : [];
        if (typeBody.Type.IsInitializedEarly)
        {
            lowerer.LowerInitializers([.. initializers.Where(static i => i.BlockOpt is null)], statements);
            initializers = [.. initializers.Where(static i => i.BlockOpt is not null)];
        }

        foreach (BoundStatement statement in body.Body.Statements)
        {
            bool isSuperCall = body.Method.IsConstructor && IsSuperCall(statement);
            if (isSuperCall && body.Method.AssignsComponents)
                lowerer.AssignComponents(statements);

            lowerer.LowerStatement(statement, statements);
            if (isSuperCall)
                lowerer.LowerInitializers(initializers, statements);
        }

        return lowerer.CreateBody(statements);
    }

    public static Cs.BoundMethodBody LowerStaticInitializers(
        ModuleEmitter module, BoundTypeBody typeBody, ImmutableArray<Cs.BoundStatement> prologue,
        ImmutableArray<BoundInitializer> initializers, FieldSymbol? enumValues, EmittedMethodSymbol method)
    {
        var lowerer = new MethodLowerer(module, typeBody.Type, method);
        var statements = new List<Cs.BoundStatement>(prologue);
        if (enumValues is not null)
        {
            int constantCount = typeBody.Type.EnumConstants.Length;
            lowerer.LowerConstants(initializers[..constantCount], enumValues, statements);
            initializers = initializers[constantCount..];
        }

        lowerer.LowerInitializers(initializers, statements);
        return lowerer.CreateBody(statements);
    }

    private Cs.BoundMethodBody CreateBody(List<Cs.BoundStatement> statements)
    {
        ImmutableArray<Cs.BoundStatement> body = [.. statements];
        return _factory.MethodBody(_method, _needsSpilling ? ExpressionSpiller.Spill(_factory, _method, body) : body);
    }

    private static bool IsSuperCall(BoundStatement statement)
        => statement is BoundExpressionStatement expression && expression.Expression is BoundCallExpression call && call.Method.IsConstructor &&
            call.ReceiverOpt is BoundSuperExpression;

    private void LowerInitializers(ImmutableArray<BoundInitializer> initializers, List<Cs.BoundStatement> statements)
    {
        foreach (BoundInitializer initializer in initializers)
        {
            if (initializer.BlockOpt is not null)
                LowerStatement(initializer.BlockOpt, statements);
            else if (initializer.FieldOpt is SourceFieldSymbol field)
            {
                Cs.BoundExpression? receiver = field.IsStatic ? null : This();
                statements.Add(_factory.Evaluate(_factory.Assign(_factory.Field(receiver, Erasure.GetField(field)), LowerExpression(initializer.ValueOpt!))));
            }
        }
    }

    // Variables

    private LocalSymbol GetLocal(LocalVariableSymbol variable)
    {
        if (!_locals.TryGetValue(variable, out LocalSymbol? local))
            _locals.Add(variable, local = NewLocal(variable.Name, Erase(variable.Type)));

        return local;
    }

    ///<summary>Returns a variable of the current method, or the copy that a lambda expression or an inner class has</summary>
    private Cs.BoundExpression ReadVariable(Symbol variable)
    {
        for (SourceTypeSymbol? type = _type; type is not null; type = type.ContainingSymbol as SourceTypeSymbol)
        {
            for (int i = 0; i < type.CapturedVariables.Count; i++)
            {
                if (type.CapturedVariables[i].Variable == variable)
                    return ReadField(GetInstance(type), Erasure.GetCaptures(type)[i]);
            }
        }

        if (_lambda is not null && variable.ContainingSymbol != _lambda)
            return _factory.Parameter(GetLambdaCapture(variable));

        return variable is LocalVariableSymbol local ? _factory.Local(GetLocal(local)) : _factory.Parameter(Erasure.GetParameter((ParameterSymbol)variable));
    }

    private LocalSymbol NewLocal(string name, TypeSymbol type) => new(name, _method, type, []);

    private LabelSymbol NewLabel(string name) => LabelSymbol.CreateGenerated(name, _method);

    ///<summary>Stores a value, so that it can be read repeatedly</summary>
    private Cs.BoundExpression Capture(Cs.BoundExpression value, List<Cs.BoundStatement> sideEffects)
    {
        if (value is Cs.BoundThisExpression or Cs.BoundBaseExpression or Cs.BoundLiteralExpression)
            return value;

        LocalSymbol local = NewLocal("temp", value.Type);
        sideEffects.Add(_factory.Store(local, value));
        return _factory.Local(local);
    }
}
