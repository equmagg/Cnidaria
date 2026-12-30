using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Cnidaria.Cs;

namespace Cnidaria.Java;

internal sealed partial class LocalScopeBinder
{
    private BoundExpression BindImplicitProperty(IdentifierNameSyntax syntax, SourceTypeSymbol type, PropertyAccessors property)
    {
        if (property.Property.IsStatic)
            return CreatePropertyAccess(syntax, receiver: null, property, [], syntax.Span);
        if (IsStaticIn(type))
        {
            Report("CNJ_NAME004", $"The instance property '{property.Property.Name}' cannot be used without an instance.", syntax.Span);
            return Bad(syntax);
        }

        if (IsInPrologueOf(type))
        {
            ReportEarlyUse(property.Property.Name, syntax.Span);
            return Bad(syntax);
        }

        return CreatePropertyAccess(syntax, new BoundThisExpression(syntax, GetThisType(type)), property, [], syntax.Span);
    }

    private BoundExpression BindIndexer(ElementAccessExpressionSyntax syntax, BoundExpression receiver)
    {
        BoundExpression index = BindValue(syntax.Index);
        ImmutableArray<PropertyAccessors> indexers = [.. MemberLookup.FindIndexers(Relations.Capture(receiver.Type)).Where(static i => i.Getter is not null)];
        if (indexers.IsEmpty)
        {
            Report("CNJ_EXPR005", $"'{TypeFacts.Display(receiver.Type)}' is not an array and has no indexer.", syntax.Expression.Span);
            return Bad(syntax);
        }

        ImmutableArray<BoundExpression> arguments = [index];
        MethodSymbol? getter = SelectMethod(syntax, [.. indexers.Select(static i => i.Getter!)], arguments, receiver.Type, isSuper: false, syntax.Index.Span).Method;
        if (getter is null)
            return Bad(syntax);

        return CreatePropertyAccess(syntax, receiver, indexers.First(i => i.Getter == getter), ConvertArguments(syntax, getter, arguments, isExpanded: false), syntax.Index.Span);
    }

    private BoundExpression CreatePropertyAccess(
        ExpressionSyntax syntax, BoundExpression? receiver, PropertyAccessors accessors, ImmutableArray<BoundExpression> arguments, TextSpan position)
    {
        PropertySymbol property = accessors.Property;
        bool isSuper = receiver is BoundSuperExpression;
        TypeSymbol? receiverType = property.IsStatic || isSuper ? null : receiver?.Type;
        MethodSymbol? getter = accessors.Getter is MethodSymbol get && IsAccessible(get, receiverType) ? get : null;
        MethodSymbol? setter = accessors.Setter is MethodSymbol set && IsAccessible(set, receiverType) && (!set.IsInitOnly || IsInitializedInstance(receiver)) ? set : null;
        if ((getter ?? setter) is not MethodSymbol accessor)
        {
            Report("CNJ_ACCESS001", $"'{property.Name}' of '{TypeFacts.Display(KnownTypes.GetDeclaringType(property))}' cannot be accessed from here.", position);
            RecordCandidates(syntax, [property], CandidateReason.Inaccessible);
            return Bad(syntax);
        }

        if (!MemberLookup.IsExpressible(accessor))
        {
            Report("CNJ_INTEROP003", $"The type of '{property.Name}' cannot be expressed in Java.", position);
            return Bad(syntax);
        }

        if (isSuper && accessor.IsAbstract)
        {
            Report("CNJ_CALL003", $"The abstract property '{property.Name}' cannot be used through 'super'.", position);
            return Bad(syntax);
        }

        if (getter is null && !ReferenceEquals(syntax, _assignmentTarget))
        {
            Report("CNJ_INTEROP002", $"The property '{property.Name}' cannot be read from here.", position);
            return Bad(syntax);
        }

        return new BoundPropertyExpression(
            syntax, property.IsStatic ? KeepSideEffects(receiver) : receiver, property, getter, setter, arguments, getter?.ReturnType ?? setter!.Parameters[^1].Type);
    }

    // C# lets the constructors of a subclass call an 'init' accessor
    private bool IsInitializedInstance(BoundExpression? receiver)
        => !_isStatic && _lambda is null && (_owner is not MethodSymbol method || method.IsConstructor) &&
            (receiver is BoundThisExpression instance && instance.Definition == Type || receiver is BoundSuperExpression super && super.EnclosingOpt is null);
}
