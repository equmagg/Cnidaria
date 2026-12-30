using System.Collections.Immutable;
using System.Linq;
using Cnidaria.Cs;

namespace Cnidaria.Java;

///<summary>Holds what the code around a local or an anonymous class brings into its scope</summary>
///<param name="typeParameters">Those of the class with the code, unless it is static, and those of the method</param>
///<param name="variables">The variables declared so far, inner ones come last</param>
///<param name="types">The local classes declared so far</param>
///<param name="isStatic">The code has no instance</param>
///<param name="isInPrologue">The code runs before the constructor call and cannot use its instance</param>
internal sealed class LocalScope(
    ImmutableArray<TypeParameterSymbol> typeParameters, ImmutableArray<Symbol> variables, ImmutableArray<SourceTypeSymbol> types, LocalVariableSymbol? variableWithoutType, bool isStatic, bool isInPrologue)
{
    public ImmutableArray<TypeParameterSymbol> TypeParameters { get; } = typeParameters;
    public bool IsStatic { get; } = isStatic;
    public bool IsInPrologue { get; } = isInPrologue;
    ///<summary>The variable whose initializer declares the class, when its type follows from the initializer</summary>
    public LocalVariableSymbol? VariableWithoutType { get; } = variableWithoutType;
    ///<summary>The class that the scope belongs to, absent for an anonymous one</summary>
    public SourceTypeSymbol? DeclaredType { get; set; }

    public Symbol? FindVariable(string name) => variables.LastOrDefault(v => v.Name == name);

    public SourceTypeSymbol? FindType(string name) => DeclaredType is not null && DeclaredType.Name == name ? DeclaredType : types.LastOrDefault(t => t.Name == name);
}
