using System;
using System.Collections.Immutable;
using System.Linq;
using Cnidaria.Cs;

namespace Cnidaria.Java;

///<summary>Creates the bound nodes that the shared IL emitter accepts</summary>
internal sealed class BoundNodeFactory(Compilation compilation, Erasure erasure)
{
    // The emitter never looks at syntax, and Java syntax has no place in these nodes
    private static readonly Cs.ThisExpressionSyntax s_syntax = new(default);

    private readonly NamedTypeSymbol _runtimeSupport = compilation.FindNamespace("Cnidaria.Java.Runtime")?.GetTypeMembers("RuntimeSupport", 0).FirstOrDefault()
        ?? throw new InvalidOperationException("The Java library has no runtime support.");

    private KnownTypes Types => compilation.KnownTypes;
    public Erasure Erasure => erasure;

    // Members

    public NamedTypeSymbol GetRuntimeType(string name) => compilation.FindNamespace("Cnidaria.Java.Runtime")!.GetTypeMembers(name, 0)[0];

    public static MethodSymbol FindMethod(TypeSymbol type, string name, params ReadOnlySpan<TypeSymbol> parameterTypes)
    {
        foreach (Symbol member in ((NamedTypeSymbol)type).GetMembers())
        {
            if (member is MethodSymbol method && method.MetadataName == name && HasParameters(method, parameterTypes))
                return method;
        }

        throw new InvalidOperationException($"The library has no matching method '{type.Name}.{name}'.");
    }

    private static bool HasParameters(MethodSymbol method, ReadOnlySpan<TypeSymbol> types)
    {
        if (method.Parameters.Length != types.Length)
            return false;

        for (int i = 0; i < types.Length; i++)
        {
            if (method.Parameters[i].Type != types[i])
                return false;
        }

        return true;
    }

    // Expressions

    public Cs.BoundExpression Literal(TypeSymbol type, object? value) => new Cs.BoundLiteralExpression(s_syntax, type, value);
    public Cs.BoundExpression Int(int value) => Literal(Types.Int, value);
    public Cs.BoundExpression Null() => Literal(Types.Object, null);
    public Cs.BoundExpression Local(LocalSymbol local) => new Cs.BoundLocalExpression(s_syntax, local);
    public Cs.BoundExpression Parameter(ParameterSymbol parameter) => new Cs.BoundParameterExpression(s_syntax, parameter);
    public Cs.BoundExpression This(NamedTypeSymbol type) => new Cs.BoundThisExpression(s_syntax, type);
    ///<summary>A method called on this receiver is not looked up at run time</summary>
    ///<param name="instance">Absent for the current one</param>
    public Cs.BoundExpression Base(NamedTypeSymbol type, NamedTypeSymbol baseType, Cs.BoundExpression? instance = null)
        => new Cs.BoundBaseExpression(s_syntax, type, baseType, instance);

    public Cs.BoundExpression Field(Cs.BoundExpression? receiver, FieldSymbol field)
        => new Cs.BoundMemberAccessExpression(s_syntax, receiver, field, field.Type, isLValue: true);

    public Cs.BoundExpression Element(Cs.BoundExpression array, Cs.BoundExpression index)
        => new Cs.BoundArrayElementAccessExpression(s_syntax, ((ArrayTypeSymbol)array.Type).ElementType, array, index);

    public Cs.BoundExpression ArrayLength(Cs.BoundExpression array)
        => Call(array, FindMethod(array.Type.BaseType!, "get_Length"));

    public Cs.BoundExpression NewArray(TypeSymbol elementType, Cs.BoundExpression size)
        => new Cs.BoundArrayCreationExpression(s_syntax, compilation.TypeManager.GetArrayType(elementType, 1), elementType, size, initializerOpt: null);

    public Cs.BoundExpression NewArray(TypeSymbol elementType, ImmutableArray<Cs.BoundExpression> elements)
        => new Cs.BoundArrayCreationExpression(
            s_syntax, compilation.TypeManager.GetArrayType(elementType, 1), elementType, Int(elements.Length),
            new Cs.BoundArrayInitializerExpression(s_syntax, elementType, elements));

    public Cs.BoundExpression Call(Cs.BoundExpression? receiver, MethodSymbol method, params ImmutableArray<Cs.BoundExpression> arguments)
        => new Cs.BoundCallExpression(s_syntax, receiver, method, arguments);

    ///<summary>Calls a method with arguments that can have other types than its parameters</summary>
    public Cs.BoundExpression CallWithConversions(Cs.BoundExpression? receiver, MethodSymbol method, ImmutableArray<Cs.BoundExpression> arguments)
        => Call(receiver, method, CoerceArguments(method, arguments));

    public ImmutableArray<Cs.BoundExpression> CoerceArguments(MethodSymbol method, ImmutableArray<Cs.BoundExpression> arguments)
        => [.. arguments.Select((a, i) => Coerce(a, method.Parameters[i].Type))];

    ///<summary>Calls the runtime support method that takes exactly the types of the arguments</summary>
    public Cs.BoundExpression CallRuntime(string name, params ImmutableArray<Cs.BoundExpression> arguments)
        => Call(null, FindMethod(_runtimeSupport, name, [.. arguments.Select(static a => a.Type)]), arguments);

    ///<summary>Calls the only generic runtime support method with a name</summary>
    public Cs.BoundExpression CallGenericRuntime(string name, ImmutableArray<TypeSymbol> typeArguments, params ImmutableArray<Cs.BoundExpression> arguments)
    {
        MethodSymbol definition = _runtimeSupport.GetMembers().OfType<MethodSymbol>().First(m => m.Name == name && m.TypeParameters.Length == typeArguments.Length);
        return Call(null, new ConstructedMethodSymbol(definition, typeArguments, compilation.TypeManager), arguments);
    }

    public Cs.BoundExpression New(NamedTypeSymbol type, MethodSymbol constructor, ImmutableArray<Cs.BoundExpression> arguments)
        => new Cs.BoundObjectCreationExpression(s_syntax, type, constructor, arguments);

    public Cs.BoundExpression Unary(BoundUnaryOperatorKind kind, Cs.BoundExpression operand)
        => new Cs.BoundUnaryExpression(s_syntax, kind, operand.Type, operand, default);

    public Cs.BoundExpression Not(Cs.BoundExpression operand) => Unary(BoundUnaryOperatorKind.LogicalNot, operand);

    public Cs.BoundExpression Binary(BoundBinaryOperatorKind kind, TypeSymbol type, Cs.BoundExpression left, Cs.BoundExpression right)
        => new Cs.BoundBinaryExpression(s_syntax, kind, type, left, right, default);

    public Cs.BoundExpression Compare(BoundBinaryOperatorKind kind, Cs.BoundExpression left, Cs.BoundExpression right)
        => Binary(kind, Types.Boolean, left, right);

    public Cs.BoundExpression Conditional(TypeSymbol type, Cs.BoundExpression condition, Cs.BoundExpression whenTrue, Cs.BoundExpression whenFalse)
        => new Cs.BoundConditionalExpression(s_syntax, type, condition, whenTrue, whenFalse, default);

    public Cs.BoundExpression Assign(Cs.BoundExpression target, Cs.BoundExpression value) => new Cs.BoundAssignmentExpression(s_syntax, target, value);

    public Cs.BoundExpression Convert(Cs.BoundExpression operand, TypeSymbol type, Cs.ConversionKind kind)
        => operand.Type == type ? operand : new Cs.BoundConversionExpression(s_syntax, type, operand, new Cs.Conversion(kind), isChecked: false);

    ///<summary>Gives a value the type that its use needs, with a check where erasure has lost the type</summary>
    public Cs.BoundExpression Coerce(Cs.BoundExpression operand, TypeSymbol type)
    {
        if (operand.Type == type)
            return operand;

        bool isValue = type is TypeParameterSymbol || type.IsValueType;
        if (operand is Cs.BoundLiteralExpression literal && literal.Value is null && type is not TypeParameterSymbol)
            return Literal(type, null);

        if (operand.Type is TypeParameterSymbol || operand.Type.IsValueType)
        {
            // A box has every interface of the value
            TypeSymbol boxed = TypeFacts.UnderlyingValueType(operand.Type) ?? operand.Type;
            bool isKnown = !isValue && boxed is not TypeParameterSymbol && boxed.Interfaces.Contains(type);
            operand = Convert(operand, isKnown ? type : Types.Object, Cs.ConversionKind.Boxing);
        }

        if (isValue)
            return Convert(operand, type, Cs.ConversionKind.Unboxing);

        return Convert(operand, type, erasure.IsSubtype(operand.Type, type) ? Cs.ConversionKind.ImplicitReference : Cs.ConversionKind.ExplicitReference);
    }

    ///<param name="variable">Gets the converted value when the test succeeds</param>
    public Cs.BoundExpression IsType(Cs.BoundExpression operand, TypeSymbol type, LocalSymbol? variable = null)
        => new Cs.BoundIsPatternExpression(s_syntax, operand, Types.Boolean, BoundIsPatternKind.Type, type, declaredLocalOpt: variable);

    public Cs.BoundExpression IsNull(Cs.BoundExpression operand)
        => new Cs.BoundIsPatternExpression(s_syntax, operand, Types.Boolean, BoundIsPatternKind.Null);

    public Cs.BoundExpression Sequence(ImmutableArray<Cs.BoundStatement> sideEffects, Cs.BoundExpression value)
        => sideEffects.IsEmpty ? value : new Cs.BoundSequenceExpression(s_syntax, [], sideEffects, value);

    // Statements

    public Cs.BoundStatement Evaluate(Cs.BoundExpression expression) => new Cs.BoundExpressionStatement(s_syntax, expression);
    public Cs.BoundStatement Store(LocalSymbol local, Cs.BoundExpression value) => Evaluate(Assign(Local(local), value));
    public Cs.BoundBlockStatement Block(ImmutableArray<Cs.BoundStatement> statements) => new(s_syntax, statements);
    public Cs.BoundStatement Label(LabelSymbol label) => new Cs.BoundLabelStatement(s_syntax, label);
    public Cs.BoundStatement Goto(LabelSymbol label) => new Cs.BoundGotoStatement(s_syntax, label);

    public Cs.BoundStatement GotoIf(Cs.BoundExpression condition, LabelSymbol label, bool jumpIfTrue)
        => new Cs.BoundConditionalGotoStatement(s_syntax, condition, label, jumpIfTrue);

    public Cs.BoundStatement Return(Cs.BoundExpression? value) => new Cs.BoundReturnStatement(s_syntax, value);
    public Cs.BoundStatement Throw(Cs.BoundExpression exception) => new Cs.BoundThrowStatement(s_syntax, exception);

    public Cs.BoundStatement Try(Cs.BoundBlockStatement body, ImmutableArray<Cs.BoundCatchBlock> catches, Cs.BoundBlockStatement? finallyBody)
        => new Cs.BoundTryStatement(s_syntax, body, catches, finallyBody);

    public Cs.BoundCatchBlock Catch(TypeSymbol type, LocalSymbol variable, Cs.BoundExpression? filter, Cs.BoundBlockStatement body)
        => new(s_syntax, type, variable, filter, body);

    public Cs.BoundMethodBody MethodBody(MethodSymbol method, ImmutableArray<Cs.BoundStatement> statements) => new(s_syntax, method, Block(statements));
}
