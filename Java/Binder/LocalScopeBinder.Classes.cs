using System.Collections.Immutable;
using System.Linq;
using Cnidaria.Cs;

namespace Cnidaria.Java;

internal sealed partial class LocalScopeBinder
{
    protected override SourceTypeSymbol? FindLocalType(string name) => _localTypes.FindLast(t => t.Name == name);

    private LocalScope CreateLocalScope() => new(AllTypeParameters, [.. _variables], [.. _localTypes], _localWithoutType, _isStatic, _isInPrologue);

    private BoundStatement BindLocalType(LocalTypeDeclarationStatementSyntax syntax)
    {
        SyntaxToken identifier = syntax.Declaration.Identifier;
        if (FindLocalType(identifier.ValueText ?? "") is not null)
            Report("CNJ_TYPE011", $"The class '{identifier.ValueText}' is already declared.", identifier.Span);

        int errorCount = Diagnostics.Count;
        ImmutableArray<SourceTypeSymbol> types = DeclarationsBinder.DeclareLocalType(File, Type, CreateLocalScope(), syntax.Declaration, Diagnostics);
        // The parser has already reported a missing name
        if (types.IsEmpty)
            return new BoundBadStatement(syntax);

        _localTypes.Add(types[0]);
        BindBodies(types);
        return Diagnostics.Count == errorCount ? new BoundLocalTypeStatement(syntax, types[0]) : new BoundBadStatement(syntax);
    }

    // The variables that a class captures are known once its code is bound
    private void BindBodies(ImmutableArray<SourceTypeSymbol> types)
    {
        foreach (SourceTypeSymbol type in types)
        {
            if (!type.IsUnsupported)
                BindType(Compilation.GetBinder(type), Diagnostics, Recorder, _bodies);
        }
    }

    ///<param name="outerInstance">The enclosing instance of the superclass</param>
    private BoundObjectCreationExpression CreateAnonymousObject(
        ObjectCreationExpressionSyntax syntax, NamedTypeSymbol supertype, MethodSymbol constructor, ImmutableArray<BoundExpression> arguments, BoundExpression? outerInstance)
    {
        ImmutableArray<TypeSymbol> parameters = [.. constructor.Parameters.Select(static p => p.Type)];
        if (outerInstance is not null)
        {
            parameters = parameters.Insert(0, outerInstance.Type);
            arguments = arguments.Insert(0, outerInstance);
        }

        ImmutableArray<SourceTypeSymbol> types = DeclarationsBinder.DeclareAnonymousType(File, Type, CreateLocalScope(), syntax.Body!, supertype, parameters, Diagnostics);
        SourceMethodSymbol passing = types[0].GetMembers().OfType<SourceMethodSymbol>().First(static m => m.IsConstructor);
        passing.PassedConstructor = constructor.OriginalDefinition;
        passing.PassesOuterInstance = outerInstance is not null;
        BindBodies(types);

        NamedTypeSymbol type = AddOuterTypeArguments(types[0], outer: null);
        return new BoundObjectCreationExpression(syntax, MemberLookup.GetMethods(type).First(static m => m.IsConstructor), arguments, type)
        {
            OuterInstanceOpt = types[0].HasOuterInstance ? new BoundThisExpression(syntax, ThisType) : null,
        };
    }

    private BoundExpressionStatement CreateAnonymousConstructorCall(SyntaxNode syntax, SourceMethodSymbol constructor)
    {
        var receiver = new BoundSuperExpression(syntax, Type.BaseType!);
        MethodSymbol called = MemberLookup.GetMethods((NamedTypeSymbol)receiver.Type).First(m => m.IsConstructor && m.OriginalDefinition == constructor.PassedConstructor);
        ImmutableArray<BoundExpression> arguments = [.. constructor.Parameters.Select(p => new BoundParameterExpression(syntax, p))];
        if (called.OriginalDefinition.ContainingSymbol is SourceTypeSymbol superclass)
            CaptureFor(superclass, syntax);

        BoundExpression? outerInstance = constructor.PassesOuterInstance ? arguments[0] : null;
        return new BoundExpressionStatement(
            syntax, new BoundCallExpression(syntax, receiver, called, outerInstance is null ? arguments : arguments.RemoveAt(0), isVirtual: false).WithOuterInstance(outerInstance));
    }

    ///<summary>Finds the enclosing instance that a new object of a class needs</summary>
    ///<param name="written">The instance in front of 'new' or 'super'</param>
    ///<param name="start">The innermost class whose instance is possible</param>
    ///<param name="instance">Absent when the class does not need one</param>
    ///<returns>False after an error was reported</returns>
    private bool TryGetOuterInstance(
        SyntaxNode syntax, NamedTypeSymbol type, BoundExpression? written, SourceTypeSymbol? start, TextSpan position, out BoundExpression? instance)
    {
        instance = null;
        if (written is not null && written.HasErrors)
            return false;

        var definition = type.OriginalDefinition as SourceTypeSymbol;
        if (definition is null || !definition.IsInner || definition.EnclosingScope is not null)
        {
            if (written is not null)
            {
                Report("CNJ_INNER001", $"'{TypeFacts.Display(type)}' is not a member of an instance.", position);
                return false;
            }

            if (definition is null || !definition.IsInner)
                return true;
        }

        var container = (SourceTypeSymbol)definition.ContainingSymbol!;
        if (definition.EnclosingScope is not null)
        {
            if (IsCutOff(container))
            {
                Report("CNJ_INNER002", $"The local class '{definition.Name}' cannot be created in static code outside of its method.", position);
                return false;
            }

            CaptureFor(definition, syntax);
            instance = definition.HasOuterInstance ? new BoundThisExpression(syntax, GetThisType(container)) : null;
            return true;
        }

        NamedTypeSymbol outerType = type is SubstitutedNamedTypeSymbol substituted && container.Arity != 0
            ? Relations.Construct(container, substituted.TypeArguments.Take(container.Arity))
            : container;
        if (written is not null)
        {
            instance = Convert(written, outerType);
            return !instance.HasErrors;
        }

        while (start is not null && Relations.AsSuper(GetThisType(start), container) is null)
            start = start.ContainingSymbol as SourceTypeSymbol;
        if (start is null || IsStaticIn(start) || IsInPrologueOf(start))
        {
            Report("CNJ_INNER003", $"An instance of '{container.Name}' is needed to create '{TypeFacts.Display(type)}'.", position);
            return false;
        }

        instance = Convert(new BoundThisExpression(syntax, GetThisType(start)), outerType);
        return !instance.HasErrors;
    }

    ///<summary>Gives the current class the variables that a local class around it needs to create or extend another one</summary>
    private void CaptureFor(SourceTypeSymbol definition, SyntaxNode syntax)
    {
        if (definition.EnclosingScope is null || Type == definition.ContainingSymbol)
            return;

        SourceTypeSymbol current = Type;
        while (current.ContainingSymbol != definition.ContainingSymbol)
            current = (SourceTypeSymbol)current.ContainingSymbol!;
        if (current == definition)
            return;

        foreach ((Symbol variable, _) in definition.CapturedVariables)
            current.Capture(variable, syntax);
    }
}
