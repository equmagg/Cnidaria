using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Cnidaria.Cs;

namespace Cnidaria.Java;

///<summary>Base node produced by semantic binding</summary>
internal abstract class BoundNode(SyntaxNode syntax)
{
    public SyntaxNode Syntax { get; } = syntax;
}

///<summary>Base node for a bound expression with a resolved type</summary>
internal abstract class BoundExpression(SyntaxNode syntax, TypeSymbol type, Optional<object> constantValue = default) : BoundNode(syntax)
{
    public TypeSymbol Type { get; } = type;
    public Optional<object> ConstantValueOpt { get; } = constantValue;
    ///<summary>The expression or a part that decides its type failed to bind, and the error is already reported</summary>
    public bool HasErrors => Type.Kind == SymbolKind.Error && Type != NullTypeSymbol.Instance;
}

///<summary>Base node for an executable bound statement</summary>
internal abstract class BoundStatement(SyntaxNode syntax) : BoundNode(syntax);

// Primary expressions

///<summary>Represents an expression that failed to bind</summary>
internal sealed class BoundBadExpression(SyntaxNode syntax) : BoundExpression(syntax, ErrorType)
{
    public static readonly ErrorTypeSymbol ErrorType = new("error", containing: null, []);
}

///<summary>Represents a literal or null</summary>
internal sealed class BoundLiteralExpression(SyntaxNode syntax, TypeSymbol type, object? value)
    : BoundExpression(syntax, type, value is null ? default : new Optional<object>(value));

///<summary>Represents a type that qualifies a member</summary>
internal sealed class BoundTypeExpression(SyntaxNode syntax, TypeSymbol type) : BoundExpression(syntax, type);

///<summary>Represents a package that qualifies a type</summary>
internal sealed class BoundNamespaceExpression(SyntaxNode syntax, NamespaceSymbol @namespace)
    : BoundExpression(syntax, BoundBadExpression.ErrorType)
{
    public NamespaceSymbol Namespace { get; } = @namespace;
}

///<summary>Represents a read or a target of a local variable</summary>
internal sealed class BoundLocalExpression(SyntaxNode syntax, LocalVariableSymbol local)
    : BoundExpression(syntax, local.Type, local.ConstantValueOpt)
{
    public LocalVariableSymbol Local { get; } = local;
}

///<summary>Represents a read or a target of a parameter</summary>
internal sealed class BoundParameterExpression(SyntaxNode syntax, ParameterSymbol parameter) : BoundExpression(syntax, parameter.Type)
{
    public ParameterSymbol Parameter { get; } = parameter;
}

///<summary>Represents a read of a variable outside of the inner class that has a copy of it</summary>
internal sealed class BoundCapturedVariableExpression(SyntaxNode syntax, Symbol variable, TypeSymbol type) : BoundExpression(syntax, type)
{
    ///<summary>A local variable or a parameter</summary>
    public Symbol Variable { get; } = variable;
}

///<summary>Represents the current instance or one of an enclosing class, written or implied by a simple name</summary>
internal sealed class BoundThisExpression(SyntaxNode syntax, NamedTypeSymbol type) : BoundExpression(syntax, type)
{
    public SourceTypeSymbol Definition { get; } = (SourceTypeSymbol)type.OriginalDefinition;
}

///<summary>Represents the current instance as its superclass or a superinterface</summary>
///<param name="enclosing">The class whose superclass is meant, absent for the current one</param>
internal sealed class BoundSuperExpression(SyntaxNode syntax, TypeSymbol type, SourceTypeSymbol? enclosing = null) : BoundExpression(syntax, type)
{
    public SourceTypeSymbol? EnclosingOpt { get; } = enclosing;
}

///<summary>Represents a read or a target of a field</summary>
///<remarks>A static field keeps the receiver only when it has to be evaluated</remarks>
internal sealed class BoundFieldExpression(SyntaxNode syntax, BoundExpression? receiver, FieldSymbol field, Optional<object> constantValue)
    : BoundExpression(syntax, field.Type, constantValue)
{
    public BoundExpression? ReceiverOpt { get; } = receiver;
    public FieldSymbol Field { get; } = field;
}

///<summary>Represents a read or a target of a C# property or indexer</summary>
///<remarks>A static property keeps the receiver only when it has to be evaluated</remarks>
///<param name="getter">Absent when the code cannot read the property</param>
///<param name="setter">Absent when the code cannot assign the property</param>
///<param name="arguments">Not empty for an indexer</param>
internal sealed class BoundPropertyExpression(
    SyntaxNode syntax,
    BoundExpression? receiver,
    PropertySymbol property,
    MethodSymbol? getter,
    MethodSymbol? setter,
    ImmutableArray<BoundExpression> arguments,
    TypeSymbol type) : BoundExpression(syntax, type)
{
    public BoundExpression? ReceiverOpt { get; } = receiver;
    public PropertySymbol Property { get; } = property;
    public MethodSymbol? GetterOpt { get; } = getter;
    public MethodSymbol? SetterOpt { get; } = setter;
    public ImmutableArray<BoundExpression> Arguments { get; } = arguments;
}

///<summary>Represents the length of an array</summary>
internal sealed class BoundArrayLengthExpression(SyntaxNode syntax, BoundExpression array, TypeSymbol type) : BoundExpression(syntax, type)
{
    public BoundExpression Array { get; } = array;
}

///<summary>Represents an array element</summary>
internal sealed class BoundArrayAccessExpression(SyntaxNode syntax, BoundExpression array, BoundExpression index, TypeSymbol elementType)
    : BoundExpression(syntax, elementType)
{
    public BoundExpression Array { get; } = array;
    public BoundExpression Index { get; } = index;
}

///<summary>Represents a method call or an explicit constructor call</summary>
///<remarks>
///Java members of a system type are static methods that take the receiver first, the arguments do not include it.
///A static method keeps the receiver only when it has to be evaluated
///</remarks>
internal sealed class BoundCallExpression(
    SyntaxNode syntax,
    BoundExpression? receiver,
    MethodSymbol method,
    ImmutableArray<BoundExpression> arguments,
    bool isVirtual,
    TypeSymbol? type = null) : BoundExpression(syntax, type ?? method.ReturnType)
{
    public BoundExpression? ReceiverOpt { get; } = receiver;
    public MethodSymbol Method { get; } = method;
    public ImmutableArray<BoundExpression> Arguments { get; } = arguments;
    ///<summary>The runtime type of the receiver selects the method</summary>
    public bool IsVirtual { get; } = isVirtual;
    ///<summary>Present for a constructor call of an inner class</summary>
    public BoundExpression? OuterInstanceOpt { get; init; }

    public BoundCallExpression WithOuterInstance(BoundExpression? outerInstance)
        => outerInstance is null ? this : new BoundCallExpression(Syntax, ReceiverOpt, Method, Arguments, IsVirtual, Type) { OuterInstanceOpt = outerInstance };
}

///<summary>Represents a call whose type arguments also depend on its context</summary>
///<remarks>Only the arguments of another call keep it, which then infers the type arguments of both</remarks>
internal sealed class BoundPendingCall(
    SyntaxNode syntax,
    BoundExpression? receiver,
    MethodSymbol method,
    ImmutableArray<TypeParameterSymbol> variables,
    TypeInference inference,
    ImmutableArray<BoundExpression> arguments,
    bool isExpanded,
    TypeSymbol type) : BoundExpression(syntax, type)
{
    public BoundExpression? ReceiverOpt { get; } = receiver;
    ///<summary>The method or the constructor without type arguments</summary>
    public MethodSymbol Method { get; } = method;
    ///<summary>Stand for the type parameters of the method, the type of the expression refers to them</summary>
    public ImmutableArray<TypeParameterSymbol> Variables { get; } = variables;
    public TypeInference Inference { get; } = inference;
    public ImmutableArray<BoundExpression> Arguments { get; } = arguments;
    public bool IsExpanded { get; } = isExpanded;
    ///<summary>Present for the creation of an inner class instance</summary>
    public BoundExpression? OuterInstanceOpt { get; init; }
}

///<summary>Base node for a lambda expression or a method reference without a target type</summary>
///<remarks>Only the arguments of a call keep it, whose parameters then decide the type</remarks>
///<param name="variables">The variables in scope</param>
internal abstract class BoundUnboundFunction(ExpressionSyntax syntax, LocalScopeBinder binder, ImmutableArray<Symbol> variables)
    : BoundExpression(syntax, FunctionTypeSymbol.Instance)
{
    public new ExpressionSyntax Syntax { get; } = syntax;
    public LocalScopeBinder Binder { get; } = binder;
    public ImmutableArray<Symbol> Variables { get; } = variables;
    ///<summary>The results that the body has with the given parameter types</summary>
    public List<(ImmutableArray<TypeSymbol> ParameterTypes, ImmutableArray<BoundExpression> Results)> KnownResults { get; } = [];
}

///<summary>Represents a lambda expression without a target type</summary>
///<param name="parameterTypes">Default when the types are left out</param>
internal sealed class BoundUnboundLambda(
    LambdaExpressionSyntax syntax, LocalScopeBinder binder, ImmutableArray<Symbol> variables, ImmutableArray<ParameterSyntax> parameters, ImmutableArray<TypeSymbol> parameterTypes)
    : BoundUnboundFunction(syntax, binder, variables)
{
    public LambdaExpressionSyntax Lambda { get; } = syntax;
    public ImmutableArray<ParameterSyntax> Parameters { get; } = parameters;
    public ImmutableArray<TypeSymbol> ParameterTypes { get; } = parameterTypes;
    public bool HasParameterTypes => !ParameterTypes.IsDefault;
}

///<summary>Represents a method reference without a target type</summary>
///<param name="qualifier">The type, the instance or 'super' in front of the name</param>
///<param name="receiverVariable">Holds an instance that is evaluated together with the reference</param>
internal sealed class BoundUnboundMethodReference(
    MethodReferenceExpressionSyntax syntax, LocalScopeBinder binder, ImmutableArray<Symbol> variables, BoundExpression qualifier,
    LocalVariableSymbol? receiverVariable, ImmutableArray<TypeSymbol> typeArguments) : BoundUnboundFunction(syntax, binder, variables)
{
    public MethodReferenceExpressionSyntax Reference { get; } = syntax;
    public BoundExpression Qualifier { get; } = qualifier;
    public LocalVariableSymbol? ReceiverVariableOpt { get; } = receiverVariable;
    public ImmutableArray<TypeSymbol> TypeArguments { get; } = typeArguments;
    public bool IsCreation => Reference.NameToken.Kind == SyntaxKind.NewKeyword;
    public string Name => Reference.NameToken.ValueText ?? "";
}

///<summary>Represents a lambda expression or a method reference as an object of a functional interface</summary>
internal sealed class BoundLambdaExpression(SyntaxNode syntax, LambdaSymbol symbol, BoundBlockStatement body, TypeSymbol type) : BoundExpression(syntax, type)
{
    public LambdaSymbol Symbol { get; } = symbol;
    public BoundBlockStatement Body { get; } = body;
    ///<summary>The instance of a method reference, which is evaluated before the body runs</summary>
    public BoundExpression? ReceiverOpt { get; init; }
    ///<summary>Holds the instance, present together with it</summary>
    public LocalVariableSymbol? ReceiverVariableOpt { get; init; }
    ///<summary>The method or the constructor that a method reference names</summary>
    public MethodSymbol? ReferencedMethodOpt { get; init; }
}

///<summary>Represents the creation of a class instance</summary>
///<remarks>The type of an enum constant with a body is a subclass, whose constructor only passes the arguments on</remarks>
internal sealed class BoundObjectCreationExpression(
    SyntaxNode syntax,
    MethodSymbol constructor,
    ImmutableArray<BoundExpression> arguments,
    TypeSymbol type) : BoundExpression(syntax, type)
{
    public MethodSymbol Constructor { get; } = constructor;
    public ImmutableArray<BoundExpression> Arguments { get; } = arguments;
    ///<summary>Present for an inner class</summary>
    public BoundExpression? OuterInstanceOpt { get; init; }
}

///<summary>Represents the creation of an array with the given sizes, or with the given elements</summary>
internal sealed class BoundArrayCreationExpression(
    SyntaxNode syntax,
    ArrayTypeSymbol type,
    ImmutableArray<BoundExpression> sizes,
    ImmutableArray<BoundExpression> elements) : BoundExpression(syntax, type)
{
    ///<summary>The sizes of the outermost dimensions, the remaining dimensions stay null</summary>
    public ImmutableArray<BoundExpression> Sizes { get; } = sizes;
    ///<summary>Default without an initializer</summary>
    public ImmutableArray<BoundExpression> Elements { get; } = elements;
}

// Operators

///<summary>Represents one conversion step</summary>
internal sealed class BoundConversionExpression(
    SyntaxNode syntax,
    BoundExpression operand,
    ConversionKind conversionKind,
    TypeSymbol type,
    bool isExplicit,
    Optional<object> constantValue) : BoundExpression(syntax, type, constantValue)
{
    public BoundExpression Operand { get; } = operand;
    public ConversionKind ConversionKind { get; } = conversionKind;
    ///<summary>The conversion is a step of a cast</summary>
    public bool IsExplicit { get; } = isExplicit;
}

///<summary>Represents a unary operator that does not write its operand</summary>
internal sealed class BoundUnaryExpression(
    SyntaxNode syntax,
    BoundUnaryOperatorKind operatorKind,
    BoundExpression operand,
    TypeSymbol type,
    Optional<object> constantValue) : BoundExpression(syntax, type, constantValue)
{
    public BoundUnaryOperatorKind OperatorKind { get; } = operatorKind;
    public BoundExpression Operand { get; } = operand;
}

///<summary>Represents a binary operator</summary>
///<remarks>The operands have the promoted type, except for shifts and for the parts of a string concatenation</remarks>
internal sealed class BoundBinaryExpression(
    SyntaxNode syntax,
    BoundBinaryOperatorKind operatorKind,
    BoundExpression left,
    BoundExpression right,
    TypeSymbol type,
    Optional<object> constantValue) : BoundExpression(syntax, type, constantValue)
{
    public BoundBinaryOperatorKind OperatorKind { get; } = operatorKind;
    public BoundExpression Left { get; } = left;
    public BoundExpression Right { get; } = right;
}

///<summary>Represents a simple assignment</summary>
internal sealed class BoundAssignmentExpression(SyntaxNode syntax, BoundExpression target, BoundExpression value)
    : BoundExpression(syntax, target.Type)
{
    public BoundExpression Target { get; } = target;
    public BoundExpression Value { get; } = value;
}

///<summary>Represents an assignment combined with a binary operator</summary>
internal sealed class BoundCompoundAssignmentExpression(
    SyntaxNode syntax,
    BoundExpression target,
    BoundBinaryOperatorKind operatorKind,
    BoundExpression value,
    TypeSymbol operationType,
    Conversion operandConversion,
    Conversion resultConversion,
    MethodSymbol? operatorMethod) : BoundExpression(syntax, target.Type)
{
    ///<summary>Evaluated once, then read and written</summary>
    public BoundExpression Target { get; } = target;
    public BoundBinaryOperatorKind OperatorKind { get; } = operatorKind;
    public BoundExpression Value { get; } = value;
    ///<summary>The type of the result</summary>
    public TypeSymbol OperationType { get; } = operationType;
    ///<summary>Converts the old value to the type of the operation or of the first parameter of its method</summary>
    public Conversion OperandConversion { get; } = operandConversion;
    ///<summary>Converts the result back to the type of the target</summary>
    public Conversion ResultConversion { get; } = resultConversion;
    ///<summary>Present for a user-defined operator</summary>
    public MethodSymbol? OperatorMethodOpt { get; } = operatorMethod;
}

///<summary>Represents '++' or '--' before or after a variable</summary>
internal sealed class BoundIncrementExpression(
    SyntaxNode syntax,
    BoundExpression target,
    bool isIncrement,
    bool isPrefix,
    TypeSymbol operationType,
    Conversion operandConversion,
    Conversion resultConversion,
    MethodSymbol? operatorMethod = null) : BoundExpression(syntax, target.Type)
{
    public BoundExpression Target { get; } = target;
    public bool IsIncrement { get; } = isIncrement;
    ///<summary>The value of the expression is the new value of the variable</summary>
    public bool IsPrefix { get; } = isPrefix;
    public TypeSymbol OperationType { get; } = operationType;
    public Conversion OperandConversion { get; } = operandConversion;
    public Conversion ResultConversion { get; } = resultConversion;
    ///<summary>Present for a user-defined operator</summary>
    public MethodSymbol? OperatorMethodOpt { get; } = operatorMethod;
}

///<summary>Represents a test against a pattern, which null never passes</summary>
internal sealed class BoundInstanceOfExpression(SyntaxNode syntax, BoundExpression operand, BoundPattern pattern, TypeSymbol booleanType)
    : BoundExpression(syntax, booleanType)
{
    public BoundExpression Operand { get; } = operand;
    public BoundPattern Pattern { get; } = pattern;
}

///<summary>Represents the conditional operator</summary>
internal sealed class BoundConditionalExpression(
    SyntaxNode syntax,
    BoundExpression condition,
    BoundExpression whenTrue,
    BoundExpression whenFalse,
    TypeSymbol type,
    Optional<object> constantValue) : BoundExpression(syntax, type, constantValue)
{
    public BoundExpression Condition { get; } = condition;
    public BoundExpression WhenTrue { get; } = whenTrue;
    public BoundExpression WhenFalse { get; } = whenFalse;
}

///<summary>Represents a switch that yields a value</summary>
internal sealed class BoundSwitchExpression(
    SyntaxNode syntax,
    BoundExpression selector,
    ImmutableArray<BoundSwitchSection> sections,
    LabelSymbol yieldLabel,
    TypeSymbol type) : BoundExpression(syntax, type)
{
    public BoundExpression Selector { get; } = selector;
    public ImmutableArray<BoundSwitchSection> Sections { get; } = sections;
    public LabelSymbol YieldLabel { get; } = yieldLabel;
}

// Patterns

///<summary>Base node for patterns</summary>
internal abstract class BoundPattern(SyntaxNode syntax, TypeSymbol type) : BoundNode(syntax)
{
    ///<summary>The type of the values that match</summary>
    public TypeSymbol Type { get; } = type;
}

///<summary>Represents a type test, which can store the value in a variable</summary>
internal sealed class BoundTypePattern(SyntaxNode syntax, TypeSymbol type, LocalVariableSymbol? variable, bool isUnconditional) : BoundPattern(syntax, type)
{
    public LocalVariableSymbol? VariableOpt { get; } = variable;
    ///<summary>The type of the tested value shows that every value matches, inside of a record even null</summary>
    public bool IsUnconditional { get; } = isUnconditional;
}

///<summary>Represents a test of a record and its components</summary>
internal sealed class BoundRecordPattern(SyntaxNode syntax, NamedTypeSymbol type, ImmutableArray<BoundPattern> components) : BoundPattern(syntax, type)
{
    public SourceTypeSymbol Record { get; } = (SourceTypeSymbol)type.OriginalDefinition;
    public ImmutableArray<BoundPattern> Components { get; } = components;
}

// Statements

///<summary>Represents a statement that failed to bind</summary>
internal sealed class BoundBadStatement(SyntaxNode syntax) : BoundStatement(syntax);

///<summary>Represents a statement without an effect</summary>
internal sealed class BoundEmptyStatement(SyntaxNode syntax) : BoundStatement(syntax);

///<summary>Represents statements in a scope of their own</summary>
internal sealed class BoundBlockStatement(SyntaxNode syntax, ImmutableArray<BoundStatement> statements) : BoundStatement(syntax)
{
    public ImmutableArray<BoundStatement> Statements { get; } = statements;
}

///<summary>Represents the declaration of one local variable</summary>
internal sealed class BoundLocalDeclaration(SyntaxNode syntax, LocalVariableSymbol local, BoundExpression? initializer) : BoundNode(syntax)
{
    public LocalVariableSymbol Local { get; } = local;
    public BoundExpression? InitializerOpt { get; } = initializer;
}

///<summary>Represents the declaration of local variables</summary>
internal sealed class BoundLocalDeclarationStatement(SyntaxNode syntax, ImmutableArray<BoundLocalDeclaration> declarations) : BoundStatement(syntax)
{
    public ImmutableArray<BoundLocalDeclaration> Declarations { get; } = declarations;
}

///<summary>Represents the declaration of a local class</summary>
internal sealed class BoundLocalTypeStatement(SyntaxNode syntax, SourceTypeSymbol type) : BoundStatement(syntax)
{
    public SourceTypeSymbol Type { get; } = type;
}

///<summary>Represents an expression whose value is not used</summary>
internal sealed class BoundExpressionStatement(SyntaxNode syntax, BoundExpression expression) : BoundStatement(syntax)
{
    public BoundExpression Expression { get; } = expression;
}

///<summary>Represents an if statement</summary>
internal sealed class BoundIfStatement(SyntaxNode syntax, BoundExpression condition, BoundStatement whenTrue, BoundStatement? whenFalse)
    : BoundStatement(syntax)
{
    public BoundExpression Condition { get; } = condition;
    public BoundStatement WhenTrue { get; } = whenTrue;
    public BoundStatement? WhenFalseOpt { get; } = whenFalse;
}

///<summary>Base node for statements that 'break' and 'continue' can target</summary>
internal abstract class BoundLoopStatement(SyntaxNode syntax, BoundStatement body, LabelSymbol breakLabel, LabelSymbol continueLabel)
    : BoundStatement(syntax)
{
    public BoundStatement Body { get; } = body;
    public LabelSymbol BreakLabel { get; } = breakLabel;
    public LabelSymbol ContinueLabel { get; } = continueLabel;
}

///<summary>Represents a while loop</summary>
internal sealed class BoundWhileStatement(
    SyntaxNode syntax, BoundExpression condition, BoundStatement body, LabelSymbol breakLabel, LabelSymbol continueLabel)
    : BoundLoopStatement(syntax, body, breakLabel, continueLabel)
{
    public BoundExpression Condition { get; } = condition;
}

///<summary>Represents a do loop</summary>
internal sealed class BoundDoStatement(
    SyntaxNode syntax, BoundStatement body, BoundExpression condition, LabelSymbol breakLabel, LabelSymbol continueLabel)
    : BoundLoopStatement(syntax, body, breakLabel, continueLabel)
{
    public BoundExpression Condition { get; } = condition;
}

///<summary>Represents a basic for loop</summary>
internal sealed class BoundForStatement(
    SyntaxNode syntax,
    ImmutableArray<BoundStatement> initializers,
    BoundExpression? condition,
    ImmutableArray<BoundStatement> incrementors,
    BoundStatement body,
    LabelSymbol breakLabel,
    LabelSymbol continueLabel) : BoundLoopStatement(syntax, body, breakLabel, continueLabel)
{
    public ImmutableArray<BoundStatement> Initializers { get; } = initializers;
    public BoundExpression? ConditionOpt { get; } = condition;
    public ImmutableArray<BoundStatement> Incrementors { get; } = incrementors;
}

///<summary>Holds the methods that return the elements of an Iterable one after another</summary>
internal sealed record IterationMethods(MethodSymbol Iterator, MethodSymbol HasNext, MethodSymbol Next);

///<summary>Represents a for loop over the elements of an array or an Iterable</summary>
internal sealed class BoundForEachStatement(
    SyntaxNode syntax,
    LocalVariableSymbol variable,
    BoundExpression collection,
    IterationMethods? iteration,
    Conversion elementConversion,
    BoundStatement body,
    LabelSymbol breakLabel,
    LabelSymbol continueLabel) : BoundLoopStatement(syntax, body, breakLabel, continueLabel)
{
    public LocalVariableSymbol Variable { get; } = variable;
    public BoundExpression Collection { get; } = collection;
    ///<summary>Absent for an array</summary>
    public IterationMethods? IterationOpt { get; } = iteration;
    public Conversion ElementConversion { get; } = elementConversion;
}

///<summary>Represents a labeled statement that is not a loop</summary>
internal sealed class BoundLabeledStatement(SyntaxNode syntax, BoundStatement statement, LabelSymbol breakLabel) : BoundStatement(syntax)
{
    public BoundStatement Statement { get; } = statement;
    public LabelSymbol BreakLabel { get; } = breakLabel;
}

///<summary>Represents 'break' or 'continue' with its target resolved</summary>
internal sealed class BoundJumpStatement(SyntaxNode syntax, LabelSymbol label) : BoundStatement(syntax)
{
    public LabelSymbol Label { get; } = label;
}

///<summary>Represents the result of a switch expression, written with 'yield' or as the expression of a rule</summary>
internal sealed class BoundYieldStatement(SyntaxNode syntax, BoundExpression value, LabelSymbol label) : BoundStatement(syntax)
{
    ///<summary>Converted once the results of all sections have decided the type of the switch</summary>
    public BoundExpression Value { get; internal set; } = value;
    public LabelSymbol Label { get; } = label;
}

///<summary>Represents a return statement</summary>
internal sealed class BoundReturnStatement(SyntaxNode syntax, BoundExpression? value) : BoundStatement(syntax)
{
    public BoundExpression? ValueOpt { get; } = value;
}

///<summary>Represents a throw statement</summary>
internal sealed class BoundThrowStatement(SyntaxNode syntax, BoundExpression exception) : BoundStatement(syntax)
{
    public BoundExpression Exception { get; } = exception;
}

///<summary>Represents a handler for one or more exception types</summary>
internal sealed class BoundCatchClause(
    SyntaxNode syntax, ImmutableArray<TypeSymbol> exceptionTypes, LocalVariableSymbol variable, BoundBlockStatement body) : BoundNode(syntax)
{
    public ImmutableArray<TypeSymbol> ExceptionTypes { get; } = exceptionTypes;
    public LocalVariableSymbol Variable { get; } = variable;
    public BoundBlockStatement Body { get; } = body;
}

///<summary>Represents a try statement without resources</summary>
internal sealed class BoundTryStatement(
    SyntaxNode syntax, BoundBlockStatement body, ImmutableArray<BoundCatchClause> catches, BoundBlockStatement? finallyBody) : BoundStatement(syntax)
{
    public BoundBlockStatement Body { get; } = body;
    public ImmutableArray<BoundCatchClause> Catches { get; } = catches;
    public BoundBlockStatement? FinallyOpt { get; } = finallyBody;
}

///<summary>Base node for what a case label selects</summary>
internal abstract class BoundSwitchCase(SyntaxNode syntax) : BoundNode(syntax);

///<summary>Represents a number or a string</summary>
internal sealed class BoundConstantCase(SyntaxNode syntax, object value) : BoundSwitchCase(syntax)
{
    public object Value { get; } = value;
}

///<summary>Represents an enum constant</summary>
internal sealed class BoundEnumConstantCase(SyntaxNode syntax, SourceFieldSymbol constant) : BoundSwitchCase(syntax)
{
    public SourceFieldSymbol Constant { get; } = constant;
}

///<summary>Represents 'case null'</summary>
internal sealed class BoundNullCase(SyntaxNode syntax) : BoundSwitchCase(syntax);

///<summary>Represents the patterns of one label, any of them can match</summary>
internal sealed class BoundPatternCase(SyntaxNode syntax, ImmutableArray<BoundPattern> patterns, BoundExpression? guard) : BoundSwitchCase(syntax)
{
    public ImmutableArray<BoundPattern> Patterns { get; } = patterns;
    ///<summary>Absent also when the guard is always true</summary>
    public BoundExpression? GuardOpt { get; } = guard;
}

///<summary>Represents the labels and the statements of one switch section</summary>
internal sealed class BoundSwitchSection(
    SwitchSectionSyntax syntax, ImmutableArray<BoundSwitchCase> cases, bool hasDefault, ImmutableArray<BoundStatement> statements) : BoundNode(syntax)
{
    public ImmutableArray<BoundSwitchCase> Cases { get; } = cases;
    public bool HasDefault { get; } = hasDefault;
    public ImmutableArray<BoundStatement> Statements { get; } = statements;
    ///<summary>Written with '->', so the section never falls through</summary>
    public bool IsRule { get; } = syntax.IsRule;
}

///<summary>Represents a switch statement</summary>
internal sealed class BoundSwitchStatement(
    SyntaxNode syntax, BoundExpression selector, ImmutableArray<BoundSwitchSection> sections, bool isExhaustive, LabelSymbol breakLabel) : BoundStatement(syntax)
{
    public BoundExpression Selector { get; } = selector;
    public ImmutableArray<BoundSwitchSection> Sections { get; } = sections;
    ///<summary>One of the sections always runs, or an exception is thrown</summary>
    public bool IsExhaustive { get; } = isExhaustive;
    public LabelSymbol BreakLabel { get; } = breakLabel;
}

// Bodies

///<summary>Represents the body of a method or a constructor</summary>
///<remarks>A constructor body contains its constructor call, also when the source leaves out 'super()'</remarks>
internal sealed class BoundMethodBody(SyntaxNode syntax, SourceMethodSymbol method, BoundBlockStatement body) : BoundNode(syntax)
{
    public SourceMethodSymbol Method { get; } = method;
    public BoundBlockStatement Body { get; } = body;
    ///<summary>The method is a constructor that leaves the fields to another one of the same class</summary>
    public bool CallsOwnConstructor => Method.IsConstructor &&
        Body.Statements.Any(static s => s is BoundExpressionStatement statement && statement.Expression is BoundCallExpression call && call.Method.IsConstructor && call.ReceiverOpt is BoundThisExpression);
}

///<summary>Represents a field initializer or an initializer block in declaration order</summary>
internal sealed class BoundInitializer(SyntaxNode syntax, SourceFieldSymbol? field, BoundExpression? value, BoundBlockStatement? block) : BoundNode(syntax)
{
    public SourceFieldSymbol? FieldOpt { get; } = field;
    ///<summary>Present together with the field</summary>
    public BoundExpression? ValueOpt { get; } = value;
    public BoundBlockStatement? BlockOpt { get; } = block;
}

///<summary>Holds the executable code of one type</summary>
internal sealed class BoundTypeBody(
    SourceTypeSymbol type,
    ImmutableArray<BoundInitializer> staticInitializers,
    ImmutableArray<BoundInitializer> instanceInitializers,
    ImmutableArray<BoundMethodBody> methods)
{
    public SourceTypeSymbol Type { get; } = type;
    public ImmutableArray<BoundInitializer> StaticInitializers { get; } = staticInitializers;
    ///<summary>Run right after the call of a superclass constructor</summary>
    public ImmutableArray<BoundInitializer> InstanceInitializers { get; } = instanceInitializers;
    public ImmutableArray<BoundMethodBody> Methods { get; } = methods;
}
