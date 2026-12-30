using System;
using System.Collections.Immutable;
using System.Linq;

namespace Cnidaria.Cs;

internal sealed partial class LocalScopeBinder
{
    private BoundExpression BindWithExpression(WithExpressionSyntax syntax, BindingContext context, DiagnosticBag diagnostics)
    {
        var receiver = BindExpression(syntax.Expression, context, diagnostics);
        if (receiver.HasErrors)
            return receiver;
        if (AnonymousTypeBuilder.IsAnonymousType(receiver.Type))
            return BindAnonymousWithExpression(syntax, receiver, context, diagnostics);
        BoundExpression copy = receiver;
        if (!receiver.Type.IsValueType)
        {
            NamedTypeSymbol? type = receiver.Type as NamedTypeSymbol;
            if (receiver.Type is TypeParameterSymbol parameter)
                type = EnumerateConstraintTypes(parameter).FirstOrDefault(t => t.IsRecord);
            var clone = type?.IsRecord == true ? RecordBinder.FindMethod(type, "<Clone>$") : null;
            if (clone is null || clone.IsStatic || clone.DeclaredAccessibility != Accessibility.Public)
            {
                diagnostics.Add(new Diagnostic("CS8858", DiagnosticSeverity.Error,
                    "The receiver of a with expression must be a record or a struct.", new Location(context.SemanticModel.SyntaxTree, syntax.Expression.Span)));
                return new BoundBadExpression(syntax);
            }
            copy = new BoundCallExpression(syntax, receiver, clone, ImmutableArray<BoundExpression>.Empty);
            if (!AreSameType(copy.Type, receiver.Type))
                copy = new BoundConversionExpression(syntax, receiver.Type, copy, new Conversion(ConversionKind.ExplicitReference), false);
        }
        return BindObjectCreationInitializer(syntax, copy, syntax.Initializer, context, diagnostics);
    }

    // Anonymous objects have no clone method, so the copy comes from the constructor
    private BoundExpression BindAnonymousWithExpression(WithExpressionSyntax syntax, BoundExpression receiver, BindingContext context, DiagnosticBag diagnostics)
    {
        MethodSymbol constructor = LookupConstructors((NamedTypeSymbol)receiver.Type)[0];
        string[] parameterNames = constructor.Parameters.Select(p => p.Name).ToArray();
        var arguments = new BoundExpression?[parameterNames.Length];
        var locals = ImmutableArray.CreateBuilder<LocalSymbol>();
        var sideEffects = ImmutableArray.CreateBuilder<BoundStatement>();
        BoundExpression source = Store(receiver);
        foreach (ExpressionSyntax initializer in syntax.Initializer.Expressions)
        {
            var assignment = initializer as AssignmentExpressionSyntax;
            string? name = (assignment?.Left as IdentifierNameSyntax)?.Identifier.ValueText;
            int index = Array.FindIndex(parameterNames, p => p == name);
            if (assignment is null || index < 0 || arguments[index] is not null)
            {
                diagnostics.Add(index < 0
                    ? new Diagnostic("CS0117", DiagnosticSeverity.Error, $"The anonymous type does not contain a definition for '{name}'.", new Location(context.SemanticModel.SyntaxTree, initializer.Span))
                    : new Diagnostic("CS1912", DiagnosticSeverity.Error, $"Duplicate initialization of member '{name}'.", new Location(context.SemanticModel.SyntaxTree, initializer.Span)));
                return new BoundBadExpression(syntax);
            }
            BoundExpression value = ApplyConversion(
                assignment.Right, BindExpression(assignment.Right, context, diagnostics), constructor.Parameters[index].Type, initializer, context, diagnostics, requireImplicit: true);
            if (value.HasErrors)
                return new BoundBadExpression(syntax);
            arguments[index] = Store(value);
        }
        for (int i = 0; i < arguments.Length; i++)
        {
            IdentifierNameSyntax name = MakeIdentifierName(parameterNames[i], syntax.WithKeyword.Span);
            arguments[i] ??= BindMemberOnBoundReceiver(name, source, name, BindValueKind.RValue, context, diagnostics);
        }
        var creation = new BoundObjectCreationExpression(syntax, (NamedTypeSymbol)receiver.Type, constructor, ImmutableArray.Create<BoundExpression>(arguments!));
        return new BoundSequenceExpression(syntax, locals.ToImmutable(), sideEffects.ToImmutable(), creation);

        BoundExpression Store(BoundExpression value)
        {
            LocalSymbol temp = NewTemp("$with_value", value.Type);
            locals.Add(temp);
            sideEffects.Add(new BoundLocalDeclarationStatement(syntax, temp, value));
            return new BoundLocalExpression(value.Syntax, temp);
        }
    }

    private static bool CanAssignInitOnlyProperty(BoundExpression? receiver, BindingContext context)
        => receiver is BoundThisExpression or BoundBaseExpression &&
           context.ContainingSymbol is MethodSymbol method && !method.IsStatic && (method.IsConstructor || method.IsInitOnly);
}
