using System;
using System.Collections.Generic;
using System.Collections.Immutable;

namespace Cnidaria.Cpp;

public enum BoundNodeKind : byte
{
    // Declarations

    FunctionDefinition,
    VariableDeclaration,
    MemberInitializer,
    Condition,
    CatchClause,

    // Statements

    CompoundStatement,
    DeclarationStatement,
    ExpressionStatement,
    IfStatement,
    SwitchStatement,
    WhileStatement,
    DoStatement,
    ForStatement,
    RangeForStatement,
    BreakStatement,
    ContinueStatement,
    GotoStatement,
    LabelStatement,
    CaseStatement,
    DefaultStatement,
    ReturnStatement,
    TryStatement,
    AsmStatement,
    EmptyStatement,
    ErrorStatement,

    // Expressions

    Error,
    Literal,
    StringLiteral,
    Symbol,
    OverloadGroup,
    List,
    This,
    Unary,
    Increment,
    Binary,
    Assignment,
    Conditional,
    Conversion,
    DynamicCast,
    TypeInfo,
    Call,
    Construction,
    ZeroInitialization,
    MemberPointer,
    MemberPointerAccess,
    Aggregate,
    ArrayCopy,
    Temporary,
    FieldAccess,
    DefaultArgument,
    DefaultMemberInitializer,
    New,
    Delete,
    Throw,
    ExceptionObject,
}

///<summary>Tells whether an expression names an object and whether that object can be moved from</summary>
public enum ValueCategory : byte
{
    PRValue,
    LValue,
    XValue,
}

public enum UnaryOperatorKind : byte
{
    Plus,
    Negate,
    Complement,
    Not,
    Dereference,
    AddressOf,
}

public enum BinaryOperatorKind : byte
{
    Multiply,
    Divide,
    Remainder,
    Add,
    Subtract,
    ShiftLeft,
    ShiftRight,
    And,
    Xor,
    Or,
    Equal,
    NotEqual,
    Less,
    LessOrEqual,
    Greater,
    GreaterOrEqual,
    LogicalAnd,
    LogicalOr,
    Comma,

    // A pointer moved by an integer, which stands on the right, and the distance between two pointers in elements

    PointerAdd,
    PointerSubtract,
    PointerDifference,
}

///<summary>Identifies the one step a conversion node performs</summary>
public enum ConversionKind : byte
{
    LValueToRValue,
    ArrayToPointer,
    FunctionToPointer,

    /// <summary>Between integers and enumerations, by extension or truncation</summary>
    Integer,
    Floating,
    IntegerToFloating,
    FloatingToInteger,

    /// <summary>Compares an arithmetic, enumeration or pointer value with zero, and one of a pointer to a member with null</summary>
    ToBool,
    NullToPointer,
    PointerToInteger,
    IntegerToPointer,

    /// <summary>Changes only the type of a pointer or glvalue, as qualifiers and reinterpret_cast do</summary>
    Reinterpret,

    /// <summary>Moves a pointer or glvalue to a base class subobject. A null pointer stays null</summary>
    DerivedToBase,
    BaseToDerived,

    /// <summary>Makes a pointer to a member work on objects of a derived class, or back of a base class</summary>
    MemberToDerived,
    MemberToBase,
    ToVoid,
}

///<summary>Holds what binding a translation unit gives</summary>
public sealed class BoundTree
{
    internal BoundTree(
        SemanticModel semanticModel,
        NamespaceSymbol globalNamespace,
        ImmutableArray<BoundFunctionDefinition> functions,
        ImmutableArray<BoundVariableDeclaration> variables,
        ImmutableArray<C.SemanticDiagnostic> diagnostics,
        TypeCatalog types)
    {
        SemanticModel = semanticModel;
        GlobalNamespace = globalNamespace;
        Functions = functions;
        Variables = variables;
        Diagnostics = diagnostics;
        Types = types;
    }

    public SemanticModel SemanticModel { get; }
    public NamespaceSymbol GlobalNamespace { get; }

    /// <summary>Gets every function with a body, the special members the program uses without writing them included</summary>
    public ImmutableArray<BoundFunctionDefinition> Functions { get; }

    /// <summary>Gets the variables of namespaces and classes in the order they are initialized</summary>
    public ImmutableArray<BoundVariableDeclaration> Variables { get; }
    public ImmutableArray<C.SemanticDiagnostic> Diagnostics { get; }
    internal TypeCatalog Types { get; }
}

///<summary>Base class for nodes the binder creates</summary>
public abstract class BoundNode(SyntaxNode? syntax)
{
    public abstract BoundNodeKind Kind { get; }

    /// <summary>Gets the source of the node, null when the binder made it up</summary>
    public SyntaxNode? Syntax { get; } = syntax;
}

// Declarations

///<summary>Represents a function with its body</summary>
public sealed class BoundFunctionDefinition(
    SyntaxNode? syntax,
    FunctionSymbol function,
    ImmutableArray<BoundMemberInitializer> initializers,
    BoundCompoundStatement body) : BoundNode(syntax)
{
    public override BoundNodeKind Kind => BoundNodeKind.FunctionDefinition;
    public FunctionSymbol Function { get; } = function;

    /// <summary>Gets what a constructor initializes, in the order of the bases and members</summary>
    public ImmutableArray<BoundMemberInitializer> Initializers { get; } = initializers;
    public BoundCompoundStatement Body { get; } = body;

    /// <summary>Gets the handlers of a function whose body is a try block, which also covers its initializers</summary>
    public ImmutableArray<BoundCatchClause> Handlers { get; init; } = [];
}

///<summary>Represents one exception handler</summary>
public sealed class BoundCatchClause(SyntaxNode? syntax, VariableSymbol? variable, BoundExpression? initializer, BoundCompoundStatement block) : BoundNode(syntax)
{
    public override BoundNodeKind Kind => BoundNodeKind.CatchClause;

    /// <summary>Gets the variable whose type tells what is caught, null for a handler of every exception</summary>
    public VariableSymbol? Variable { get; } = variable;

    /// <summary>Gets the value of the variable, made from a <see cref="BoundExceptionObject"/></summary>
    public BoundExpression? Initializer { get; } = initializer;
    public BoundCompoundStatement Block { get; } = block;
}

///<summary>Represents the initialization of a base or member by a constructor, or of the whole object when another constructor does it</summary>
public sealed class BoundMemberInitializer(SyntaxNode? syntax, Symbol member, BoundExpression value) : BoundNode(syntax)
{
    public override BoundNodeKind Kind => BoundNodeKind.MemberInitializer;

    /// <summary>Gets the field, the class of the base, or the class itself for a delegating constructor</summary>
    public Symbol Member { get; } = member;
    public BoundExpression Value { get; } = value;

    /// <summary>Tells that only the constructor of a whole object runs the initializer</summary>
    public bool IsVirtualBase { get; init; }
}

///<summary>Represents the definition of a variable</summary>
public sealed class BoundVariableDeclaration(SyntaxNode? syntax, VariableSymbol variable, BoundExpression? initializer) : BoundNode(syntax)
{
    public override BoundNodeKind Kind => BoundNodeKind.VariableDeclaration;
    public VariableSymbol Variable { get; } = variable;

    /// <summary>Gets a value of the type of the variable, or the object a reference is bound to. Null leaves the variable uninitialized</summary>
    public BoundExpression? Initializer { get; } = initializer;
}

///<summary>Represents the condition of a statement, which can declare the variable it tests</summary>
public sealed class BoundCondition(SyntaxNode? syntax, BoundVariableDeclaration? declaration, BoundExpression expression) : BoundNode(syntax)
{
    public override BoundNodeKind Kind => BoundNodeKind.Condition;
    public BoundVariableDeclaration? Declaration { get; } = declaration;
    public BoundExpression Expression { get; } = expression;
}

// Statements

///<summary>Base class for statements</summary>
public abstract class BoundStatement(SyntaxNode? syntax) : BoundNode(syntax);

///<summary>Represents a block, at whose end the variables declared in it are destroyed</summary>
public sealed class BoundCompoundStatement(SyntaxNode? syntax, ImmutableArray<BoundStatement> statements) : BoundStatement(syntax)
{
    public override BoundNodeKind Kind => BoundNodeKind.CompoundStatement;
    public ImmutableArray<BoundStatement> Statements { get; } = statements;
}

///<summary>Represents the variables one declaration defines in a block</summary>
public sealed class BoundDeclarationStatement(SyntaxNode? syntax, ImmutableArray<BoundVariableDeclaration> declarations) : BoundStatement(syntax)
{
    public override BoundNodeKind Kind => BoundNodeKind.DeclarationStatement;
    public ImmutableArray<BoundVariableDeclaration> Declarations { get; } = declarations;
}

public sealed class BoundExpressionStatement(SyntaxNode? syntax, BoundExpression expression) : BoundStatement(syntax)
{
    public override BoundNodeKind Kind => BoundNodeKind.ExpressionStatement;
    public BoundExpression Expression { get; } = expression;
}

public sealed class BoundIfStatement(
    SyntaxNode? syntax,
    BoundStatement? initializer,
    BoundCondition condition,
    BoundStatement thenStatement,
    BoundStatement? elseStatement) : BoundStatement(syntax)
{
    public override BoundNodeKind Kind => BoundNodeKind.IfStatement;
    public BoundStatement? Initializer { get; } = initializer;
    public BoundCondition Condition { get; } = condition;
    public BoundStatement ThenStatement { get; } = thenStatement;
    public BoundStatement? ElseStatement { get; } = elseStatement;
}

public sealed class BoundSwitchStatement(
    SyntaxNode? syntax,
    BoundStatement? initializer,
    BoundCondition condition,
    BoundStatement body) : BoundStatement(syntax)
{
    public override BoundNodeKind Kind => BoundNodeKind.SwitchStatement;
    public BoundStatement? Initializer { get; } = initializer;
    public BoundCondition Condition { get; } = condition;
    public BoundStatement Body { get; } = body;
}

public sealed class BoundWhileStatement(SyntaxNode? syntax, BoundCondition condition, BoundStatement body) : BoundStatement(syntax)
{
    public override BoundNodeKind Kind => BoundNodeKind.WhileStatement;
    public BoundCondition Condition { get; } = condition;
    public BoundStatement Body { get; } = body;
}

public sealed class BoundDoStatement(SyntaxNode? syntax, BoundStatement body, BoundExpression condition) : BoundStatement(syntax)
{
    public override BoundNodeKind Kind => BoundNodeKind.DoStatement;
    public BoundStatement Body { get; } = body;
    public BoundExpression Condition { get; } = condition;
}

public sealed class BoundForStatement(
    SyntaxNode? syntax,
    BoundStatement? initializer,
    BoundCondition? condition,
    BoundExpression? increment,
    BoundStatement body) : BoundStatement(syntax)
{
    public override BoundNodeKind Kind => BoundNodeKind.ForStatement;
    public BoundStatement? Initializer { get; } = initializer;
    public BoundCondition? Condition { get; } = condition;
    public BoundExpression? Increment { get; } = increment;
    public BoundStatement Body { get; } = body;
}

///<summary>Represents a range-based loop by the variables and expressions the language defines it with</summary>
public sealed class BoundRangeForStatement(
    SyntaxNode? syntax,
    BoundStatement? initializer,
    BoundVariableDeclaration range,
    BoundVariableDeclaration begin,
    BoundVariableDeclaration end,
    BoundExpression condition,
    BoundExpression increment,
    ImmutableArray<BoundVariableDeclaration> variables,
    BoundStatement body) : BoundStatement(syntax)
{
    public override BoundNodeKind Kind => BoundNodeKind.RangeForStatement;
    public BoundStatement? Initializer { get; } = initializer;
    public BoundVariableDeclaration Range { get; } = range;
    public BoundVariableDeclaration Begin { get; } = begin;
    public BoundVariableDeclaration End { get; } = end;
    public BoundExpression Condition { get; } = condition;
    public BoundExpression Increment { get; } = increment;

    /// <summary>Gets the loop variable, initialized from the current element at the start of every iteration. A structured binding can need several</summary>
    public ImmutableArray<BoundVariableDeclaration> Variables { get; } = variables;
    public BoundStatement Body { get; } = body;
}

public sealed class BoundBreakStatement(SyntaxNode? syntax) : BoundStatement(syntax)
{
    public override BoundNodeKind Kind => BoundNodeKind.BreakStatement;
}

public sealed class BoundContinueStatement(SyntaxNode? syntax) : BoundStatement(syntax)
{
    public override BoundNodeKind Kind => BoundNodeKind.ContinueStatement;
}

public sealed class BoundGotoStatement(SyntaxNode? syntax, LabelSymbol label) : BoundStatement(syntax)
{
    public override BoundNodeKind Kind => BoundNodeKind.GotoStatement;
    public LabelSymbol Label { get; } = label;
}

public sealed class BoundLabelStatement(SyntaxNode? syntax, LabelSymbol label, BoundStatement statement) : BoundStatement(syntax)
{
    public override BoundNodeKind Kind => BoundNodeKind.LabelStatement;
    public LabelSymbol Label { get; } = label;
    public BoundStatement Statement { get; } = statement;
}

///<summary>Represents a case label, whose bounds differ only in a GNU case range</summary>
public sealed class BoundCaseStatement(SyntaxNode? syntax, Int128 lowerBound, Int128 upperBound, BoundStatement statement) : BoundStatement(syntax)
{
    public override BoundNodeKind Kind => BoundNodeKind.CaseStatement;
    public Int128 LowerBound { get; } = lowerBound;
    public Int128 UpperBound { get; } = upperBound;
    public BoundStatement Statement { get; } = statement;
}

public sealed class BoundDefaultStatement(SyntaxNode? syntax, BoundStatement statement) : BoundStatement(syntax)
{
    public override BoundNodeKind Kind => BoundNodeKind.DefaultStatement;
    public BoundStatement Statement { get; } = statement;
}

public sealed class BoundReturnStatement(SyntaxNode? syntax, BoundExpression? expression) : BoundStatement(syntax)
{
    public override BoundNodeKind Kind => BoundNodeKind.ReturnStatement;

    /// <summary>Gets a value of the return type, or the object a returned reference is bound to</summary>
    public BoundExpression? Expression { get; } = expression;
}

///<summary>Represents a try block and its handlers</summary>
public sealed class BoundTryStatement(SyntaxNode? syntax, BoundCompoundStatement block, ImmutableArray<BoundCatchClause> handlers) : BoundStatement(syntax)
{
    public override BoundNodeKind Kind => BoundNodeKind.TryStatement;
    public BoundCompoundStatement Block { get; } = block;
    public ImmutableArray<BoundCatchClause> Handlers { get; } = handlers;
}

///<summary>Represents an operand of an assembly statement</summary>
///<param name="Name">The symbolic name the text can use, null when it has none</param>
///<param name="Expression">The object an output is stored in, or the value of an input, which is a glvalue for an operand in memory</param>
///<param name="IsReadWrite">Tells that the assembly also reads the output</param>
public sealed record BoundAsmOperand(string? Name, string Constraint, BoundExpression Expression, bool IsReadWrite);

///<summary>Represents a basic or extended assembly statement</summary>
public sealed class BoundAsmStatement(
    SyntaxNode? syntax,
    string text,
    bool isVolatile,
    bool isInline,
    ImmutableArray<BoundAsmOperand> outputs,
    ImmutableArray<BoundAsmOperand> inputs,
    ImmutableArray<string> clobbers,
    ImmutableArray<LabelSymbol> labels) : BoundStatement(syntax)
{
    public override BoundNodeKind Kind => BoundNodeKind.AsmStatement;
    public string Text { get; } = text;

    /// <summary>Tells that the statement has effects its operands do not show</summary>
    public bool IsVolatile { get; } = isVolatile;
    public bool IsInline { get; } = isInline;
    public ImmutableArray<BoundAsmOperand> Outputs { get; } = outputs;
    public ImmutableArray<BoundAsmOperand> Inputs { get; } = inputs;
    public ImmutableArray<string> Clobbers { get; } = clobbers;

    /// <summary>Gets the labels the assembly can jump to</summary>
    public ImmutableArray<LabelSymbol> Labels { get; } = labels;
}

public sealed class BoundEmptyStatement(SyntaxNode? syntax) : BoundStatement(syntax)
{
    public override BoundNodeKind Kind => BoundNodeKind.EmptyStatement;
}

public sealed class BoundErrorStatement(SyntaxNode? syntax) : BoundStatement(syntax)
{
    public override BoundNodeKind Kind => BoundNodeKind.ErrorStatement;
}

// Expressions

///<summary>Base class for expressions, whose type is never a reference</summary>
public abstract class BoundExpression(
    SyntaxNode? syntax,
    QualifiedType type,
    ValueCategory category = ValueCategory.PRValue,
    ConstantValue? constantValue = null) : BoundNode(syntax)
{
    public QualifiedType Type { get; } = type;
    public ValueCategory Category { get; } = category;
    public ConstantValue? ConstantValue { get; } = constantValue;

    public bool IsLValue => Category == ValueCategory.LValue;
    public bool IsGLValue => Category != ValueCategory.PRValue;
    public bool HasErrors => Type.Type.IsError;
    internal bool IsBitField => this is BoundFieldAccess access && access.Field.IsBitField;
}

public sealed class BoundErrorExpression(SyntaxNode? syntax) : BoundExpression(syntax, TypeCatalog.Error)
{
    public override BoundNodeKind Kind => BoundNodeKind.Error;
}

///<summary>Represents a literal or another expression that is only its constant value, such as sizeof</summary>
public sealed class BoundLiteral(SyntaxNode? syntax, QualifiedType type, ConstantValue value) : BoundExpression(syntax, type, ValueCategory.PRValue, value)
{
    public override BoundNodeKind Kind => BoundNodeKind.Literal;
}

///<summary>Represents a string literal, an array whose element type tells the encoding</summary>
public sealed class BoundStringLiteral(SyntaxNode? syntax, QualifiedType type, string value, ValueCategory category = ValueCategory.LValue) : BoundExpression(syntax, type, category)
{
    public override BoundNodeKind Kind => BoundNodeKind.StringLiteral;

    /// <summary>Gets the text without the terminating null character, with the bytes of a narrow literal as <see cref="C.NarrowStringEncoding"/> keeps them</summary>
    public string Value { get; } = value;
}

///<summary>Represents a variable, parameter, enumerator or function that is used as a value</summary>
public sealed class BoundSymbolExpression(
    SyntaxNode? syntax,
    TypedSymbol symbol,
    QualifiedType type,
    ValueCategory category,
    ConstantValue? constantValue = null) : BoundExpression(syntax, type, category, constantValue)
{
    public override BoundNodeKind Kind => BoundNodeKind.Symbol;
    public TypedSymbol Symbol { get; } = symbol;
}

///<summary>Holds the functions a name can mean until a call or target type picks one</summary>
internal sealed class BoundOverloadGroup(
    SyntaxNode? syntax,
    string name,
    ImmutableArray<FunctionSymbol> functions,
    BoundExpression? receiver,
    bool isQualified) : BoundExpression(syntax, TypeCatalog.Void)
{
    public override BoundNodeKind Kind => BoundNodeKind.OverloadGroup;
    public string Name { get; } = name;
    public ImmutableArray<FunctionSymbol> Functions { get; } = functions;

    /// <summary>Gets the object member functions are called on</summary>
    public BoundExpression? Receiver { get; } = receiver;

    /// <summary>Tells that the name has a qualifier, which rules out virtual dispatch and lookup by argument types</summary>
    public bool IsQualified { get; } = isQualified;

    /// <summary>Tells that the program writes '&amp;C::f', the only form that gives a pointer to a member function</summary>
    public bool IsMemberAddress { get; init; }

    /// <summary>Gets the class the functions were looked up in</summary>
    public ClassSymbol? NamingClass { get; init; }

    /// <summary>Gets the arguments written for the templates among the functions, default when there are none</summary>
    public ImmutableArray<TemplateArgument> TemplateArguments { get; init; }
}

///<summary>Holds a braced list until the type it initializes is known</summary>
internal sealed class BoundList(InitializerListSyntax syntax, ImmutableArray<BoundExpression> items) : BoundExpression(syntax, TypeCatalog.Void)
{
    public override BoundNodeKind Kind => BoundNodeKind.List;
    public InitializerListSyntax List { get; } = syntax;
    public ImmutableArray<BoundExpression> Items { get; } = items;
    public bool HasDesignators { get; init; }
}

public sealed class BoundThis(SyntaxNode? syntax, QualifiedType type) : BoundExpression(syntax, type)
{
    public override BoundNodeKind Kind => BoundNodeKind.This;
}

///<summary>Represents a built-in prefix operator</summary>
public sealed class BoundUnaryExpression(
    SyntaxNode? syntax,
    UnaryOperatorKind @operator,
    BoundExpression operand,
    QualifiedType type,
    ValueCategory category = ValueCategory.PRValue,
    ConstantValue? constantValue = null) : BoundExpression(syntax, type, category, constantValue)
{
    public override BoundNodeKind Kind => BoundNodeKind.Unary;
    public UnaryOperatorKind Operator { get; } = @operator;
    public BoundExpression Operand { get; } = operand;
}

///<summary>Represents the address of a member within the objects of the class the type names</summary>
public sealed class BoundMemberPointer(SyntaxNode? syntax, TypedSymbol member, QualifiedType type) : BoundExpression(syntax, type)
{
    public override BoundNodeKind Kind => BoundNodeKind.MemberPointer;

    /// <summary>Gets the field or function, which can belong to a base or derived class of the one in the type</summary>
    public TypedSymbol Member { get; } = member;
}

///<summary>Represents '.*' with an object of the class the pointer is for. What it gives for a function can only be called</summary>
public sealed class BoundMemberPointerAccess(SyntaxNode? syntax, BoundExpression receiver, BoundExpression pointer, QualifiedType type, ValueCategory category)
    : BoundExpression(syntax, type, category)
{
    public override BoundNodeKind Kind => BoundNodeKind.MemberPointerAccess;
    public BoundExpression Receiver { get; } = receiver;
    public BoundExpression Pointer { get; } = pointer;
}

///<summary>Represents a built-in increment or decrement, which gives the object in prefix form and its old value in postfix form</summary>
public sealed class BoundIncrementExpression(SyntaxNode? syntax, BoundExpression operand, bool isDecrement, bool isPostfix)
    : BoundExpression(syntax, isPostfix ? operand.Type.Unqualified : operand.Type, isPostfix ? ValueCategory.PRValue : ValueCategory.LValue)
{
    public override BoundNodeKind Kind => BoundNodeKind.Increment;
    public BoundExpression Operand { get; } = operand;
    public bool IsDecrement { get; } = isDecrement;
    public bool IsPostfix { get; } = isPostfix;
}

///<summary>Represents a built-in binary operator, whose operands have been converted to the type it works on</summary>
public sealed class BoundBinaryExpression(
    SyntaxNode? syntax,
    BinaryOperatorKind @operator,
    BoundExpression left,
    BoundExpression right,
    QualifiedType type,
    ValueCategory category = ValueCategory.PRValue,
    ConstantValue? constantValue = null) : BoundExpression(syntax, type, category, constantValue)
{
    public override BoundNodeKind Kind => BoundNodeKind.Binary;
    public BinaryOperatorKind Operator { get; } = @operator;
    public BoundExpression Left { get; } = left;
    public BoundExpression Right { get; } = right;
}

///<summary>Represents a built-in assignment, which gives the object assigned to</summary>
public sealed class BoundAssignmentExpression(
    SyntaxNode? syntax,
    BoundExpression left,
    BoundExpression right,
    BinaryOperatorKind? @operator = null,
    QualifiedType? computationType = null) : BoundExpression(syntax, left.Type, ValueCategory.LValue)
{
    public override BoundNodeKind Kind => BoundNodeKind.Assignment;
    public BoundExpression Left { get; } = left;
    public BoundExpression Right { get; } = right;

    /// <summary>Gets the operator of a compound assignment</summary>
    public BinaryOperatorKind? Operator { get; } = @operator;

    /// <summary>Gets the type the left operand is converted to for the operator, whose result is converted back</summary>
    public QualifiedType? ComputationType { get; } = computationType;
}

public sealed class BoundConditionalExpression(
    SyntaxNode? syntax,
    BoundExpression condition,
    BoundExpression whenTrue,
    BoundExpression whenFalse,
    QualifiedType type,
    ValueCategory category,
    ConstantValue? constantValue = null) : BoundExpression(syntax, type, category, constantValue)
{
    public override BoundNodeKind Kind => BoundNodeKind.Conditional;
    public BoundExpression Condition { get; } = condition;
    public BoundExpression WhenTrue { get; } = whenTrue;
    public BoundExpression WhenFalse { get; } = whenFalse;
}

///<summary>Represents one built-in conversion step, whether the source asks for it or not</summary>
public sealed class BoundConversion(
    SyntaxNode? syntax,
    ConversionKind conversion,
    BoundExpression operand,
    QualifiedType type,
    ValueCategory category = ValueCategory.PRValue,
    ConstantValue? constantValue = null) : BoundExpression(syntax, type, category, constantValue)
{
    public override BoundNodeKind Kind => BoundNodeKind.Conversion;
    public ConversionKind Conversion { get; } = conversion;
    public BoundExpression Operand { get; } = operand;
}

///<summary>Represents a call of a known function or through a pointer</summary>
public sealed class BoundCall(
    SyntaxNode? syntax,
    FunctionSymbol? function,
    BoundExpression? callee,
    BoundExpression? receiver,
    ImmutableArray<BoundExpression> arguments,
    bool isVirtual,
    QualifiedType type,
    ValueCategory category) : BoundExpression(syntax, type, category)
{
    public override BoundNodeKind Kind => BoundNodeKind.Call;
    public FunctionSymbol? Function { get; } = function;

    /// <summary>Gets the pointer or pointer to a member to call through when the function is not known</summary>
    public BoundExpression? Callee { get; } = callee;

    /// <summary>Gets the object 'this' points to, a glvalue of the class the function belongs to</summary>
    public BoundExpression? Receiver { get; } = receiver;

    /// <summary>Gets a value for every parameter, or the object a reference parameter is bound to, then those for '...'</summary>
    public ImmutableArray<BoundExpression> Arguments { get; } = arguments;

    /// <summary>Tells that the type of the object decides which function is called</summary>
    public bool IsVirtual { get; } = isVirtual;
}

///<summary>Represents an object made by a constructor</summary>
public sealed class BoundConstruction(
    SyntaxNode? syntax,
    QualifiedType type,
    FunctionSymbol constructor,
    ImmutableArray<BoundExpression> arguments,
    bool isZeroedFirst = false) : BoundExpression(syntax, type)
{
    public override BoundNodeKind Kind => BoundNodeKind.Construction;
    public FunctionSymbol Constructor { get; } = constructor;
    public ImmutableArray<BoundExpression> Arguments { get; } = arguments;

    /// <summary>Tells that the memory is cleared in front of the call, as value initialization does</summary>
    public bool IsZeroedFirst { get; } = isZeroedFirst;
}

///<summary>Represents a value whose bytes are all zero</summary>
public sealed class BoundZeroInitialization(SyntaxNode? syntax, QualifiedType type) : BoundExpression(syntax, type)
{
    public override BoundNodeKind Kind => BoundNodeKind.ZeroInitialization;
}

///<summary>Gives the value of one part of an aggregate</summary>
///<param name="Member">The field, the class of the base, or null for an array element</param>
///<param name="Index">The position of an array element</param>
public readonly record struct BoundAggregateElement(Symbol? Member, long Index, BoundExpression Value);

///<summary>Represents an array or class initialized part by part</summary>
public sealed class BoundAggregate(
    SyntaxNode? syntax,
    QualifiedType type,
    ImmutableArray<BoundAggregateElement> elements,
    BoundExpression? filler = null) : BoundExpression(syntax, type)
{
    public override BoundNodeKind Kind => BoundNodeKind.Aggregate;

    /// <summary>Gets the parts in the order they are initialized</summary>
    public ImmutableArray<BoundAggregateElement> Elements { get; } = elements;

    /// <summary>Gets the value of every array element that is not listed, evaluated for each. Null leaves them uninitialized</summary>
    public BoundExpression? Filler { get; } = filler;
}

///<summary>Represents an array initialized element by element from another one</summary>
public sealed class BoundArrayCopy(BoundExpression source, FunctionSymbol? elementFunction, QualifiedType type) : BoundExpression(null, type)
{
    public override BoundNodeKind Kind => BoundNodeKind.ArrayCopy;
    public BoundExpression Source { get; } = source;

    /// <summary>Gets the constructor or assignment operator for the elements, null when copying bytes will do</summary>
    public FunctionSymbol? ElementFunction { get; } = elementFunction;
}

///<summary>Represents the object a value is put in where one is needed</summary>
///<remarks>It is destroyed at the end of the full expression unless a reference extends its lifetime</remarks>
public sealed class BoundTemporary(SyntaxNode? syntax, BoundExpression value) : BoundExpression(syntax, value.Type, ValueCategory.XValue)
{
    public override BoundNodeKind Kind => BoundNodeKind.Temporary;
    public BoundExpression Value { get; } = value;

    /// <summary>Gets the reference variable whose lifetime the object shares</summary>
    public VariableSymbol? ExtendingVariable { get; internal set; }
}

///<summary>Represents a non-static data member of an object</summary>
public sealed class BoundFieldAccess(
    SyntaxNode? syntax,
    BoundExpression receiver,
    FieldSymbol field,
    QualifiedType type,
    ValueCategory category) : BoundExpression(syntax, type, category)
{
    public override BoundNodeKind Kind => BoundNodeKind.FieldAccess;

    /// <summary>Gets a glvalue of the class that declares the field</summary>
    public BoundExpression Receiver { get; } = receiver;
    public FieldSymbol Field { get; } = field;
}

///<summary>Represents an argument left out of a call</summary>
public sealed class BoundDefaultArgument(SyntaxNode? syntax, ParameterSymbol parameter, QualifiedType type, ValueCategory category) : BoundExpression(syntax, type, category)
{
    public override BoundNodeKind Kind => BoundNodeKind.DefaultArgument;
    public ParameterSymbol Parameter { get; } = parameter;

    /// <summary>Gets the argument, which a class provides only once it is complete</summary>
    public BoundExpression? Value => Parameter.Default;
}

///<summary>Represents the use of a default member initializer</summary>
public sealed class BoundDefaultMemberInitializer(SyntaxNode? syntax, FieldSymbol field, QualifiedType type, ValueCategory category) : BoundExpression(syntax, type, category)
{
    public override BoundNodeKind Kind => BoundNodeKind.DefaultMemberInitializer;
    public FieldSymbol Field { get; } = field;

    /// <summary>Gets the initializer, in which 'this' is the object being initialized</summary>
    public BoundExpression? Value => Field.Initializer;
}

///<summary>Represents an allocation and the initialization of what was allocated</summary>
public sealed class BoundNewExpression(
    SyntaxNode? syntax,
    QualifiedType type,
    QualifiedType allocatedType,
    FunctionSymbol allocator,
    ImmutableArray<BoundExpression> placementArguments,
    BoundExpression? count,
    BoundExpression? initializer,
    FunctionSymbol? deallocator,
    bool hasPlacement) : BoundExpression(syntax, type)
{
    public override BoundNodeKind Kind => BoundNodeKind.New;

    /// <summary>Gets the type of the object, or of one element when there is a count</summary>
    public QualifiedType AllocatedType { get; } = allocatedType;
    public FunctionSymbol Allocator { get; } = allocator;

    /// <summary>Gets the arguments for the parameters after the size</summary>
    public ImmutableArray<BoundExpression> PlacementArguments { get; } = placementArguments;

    /// <summary>Gets the number of elements of an array, of the type of a size</summary>
    public BoundExpression? Count { get; } = count;

    /// <summary>Gets the value of the object. For an array it is a <see cref="BoundAggregate"/> of unknown bound</summary>
    public BoundExpression? Initializer { get; } = initializer;

    /// <summary>Gets the function that frees the memory again if initialization throws</summary>
    public FunctionSymbol? Deallocator { get; } = deallocator;

    /// <summary>Tells that the source gives placement arguments, which the deallocator then takes as well</summary>
    public bool HasPlacement { get; } = hasPlacement;
}

///<summary>Represents the destruction of an object or array and the release of its memory. A null pointer does nothing</summary>
public sealed class BoundDeleteExpression(
    SyntaxNode? syntax,
    BoundExpression operand,
    bool isArray,
    FunctionSymbol? destructor,
    FunctionSymbol deallocator) : BoundExpression(syntax, TypeCatalog.Void)
{
    public override BoundNodeKind Kind => BoundNodeKind.Delete;
    public BoundExpression Operand { get; } = operand;
    public bool IsArray { get; } = isArray;

    /// <summary>Gets the destructor of the object, null when there is nothing to destroy. A virtual one also frees the memory</summary>
    public FunctionSymbol? Destructor { get; } = destructor;
    public FunctionSymbol Deallocator { get; } = deallocator;
}

///<summary>Represents throwing an exception, or throwing the current one again</summary>
public sealed class BoundThrowExpression(SyntaxNode? syntax, BoundExpression? value) : BoundExpression(syntax, TypeCatalog.Void)
{
    public override BoundNodeKind Kind => BoundNodeKind.Throw;

    /// <summary>Gets the value the exception object is initialized with, null to throw the current exception again</summary>
    public BoundExpression? Value { get; } = value;
}

///<summary>Represents a 'dynamic_cast' that needs the type of the whole object. A pointer that does not lead to the wanted class becomes null</summary>
public sealed class BoundDynamicCast(SyntaxNode? syntax, BoundExpression operand, QualifiedType type, ValueCategory category) : BoundExpression(syntax, type, category)
{
    public override BoundNodeKind Kind => BoundNodeKind.DynamicCast;

    /// <summary>Gets a pointer or, if the result is one, an object</summary>
    public BoundExpression Operand { get; } = operand;
}

///<summary>Represents the type information 'typeid' gives</summary>
public sealed class BoundTypeInfo(SyntaxNode? syntax, TypeSymbol operandType, BoundExpression? operand, QualifiedType type) : BoundExpression(syntax, type, ValueCategory.LValue)
{
    public override BoundNodeKind Kind => BoundNodeKind.TypeInfo;
    public TypeSymbol OperandType { get; } = operandType;

    /// <summary>Gets the object whose table knows the type, or null when it is known already</summary>
    public BoundExpression? Operand { get; } = operand;
}

///<summary>Represents the exception object, seen by a handler as what it catches</summary>
public sealed class BoundExceptionObject(SyntaxNode? syntax, QualifiedType type) : BoundExpression(syntax, type, ValueCategory.LValue)
{
    public override BoundNodeKind Kind => BoundNodeKind.ExceptionObject;
}
