using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Cnidaria.Cs;

namespace Cnidaria.Java;

internal sealed partial class LocalScopeBinder
{
    // A name is a variable if there is one, otherwise a type and only then a package
    private BoundExpression BindName(IdentifierNameSyntax syntax)
    {
        string name = syntax.Identifier.ValueText ?? "";
        if (name.Length == 0)
            return Bad(syntax);

        switch (LookupVariable(name))
        {
            case LocalVariableSymbol local when local == _localWithoutType:
                Report("CNJ_LOCAL005", $"'{name}' cannot be used in its own initializer when its type is inferred.", syntax.Span);
                return Bad(syntax);
            case LocalVariableSymbol local:
                local.IsCaptured |= _lambda is not null && local.ContainingSymbol != _owner;
                return new BoundLocalExpression(syntax, local);
            case ParameterSymbol parameter:
                return new BoundParameterExpression(syntax, parameter);
        }

        for (SourceTypeSymbol? type = Type; type is not null; type = type.ContainingSymbol as SourceTypeSymbol)
        {
            ImmutableArray<FieldSymbol> fields = MemberLookup.FindFields(GetThisType(type), name);
            if (!fields.IsEmpty)
                return BindImplicitField(syntax, type, fields);
            if (MemberLookup.FindProperty(GetThisType(type), name) is PropertyAccessors property)
                return BindImplicitProperty(syntax, type, property);
            if (type.EnclosingScope?.FindVariable(name) is Symbol variable)
                return BindCapturedVariable(syntax, type, variable);
        }

        if (FindStaticImport(name, FindStaticField) is FieldSymbol importedField)
            return CreateFieldAccess(syntax, receiver: null, importedField, syntax.Span);
        if (FindStaticImport(name, FindStaticProperty) is PropertyAccessors importedProperty)
            return CreatePropertyAccess(syntax, receiver: null, importedProperty, [], syntax.Span);
        if (LookupType(name, syntax.Span) is TypeSymbol found)
        {
            if (found is TypeParameterSymbol)
                Report("CNJ_NAME003", $"Cannot find variable '{name}', and a type parameter has no static members.", syntax.Span);

            return TypeFacts.IsError(found) || found is TypeParameterSymbol ? Bad(syntax) : new BoundTypeExpression(syntax, found);
        }

        if (Compilation.FindNamespace(Compilation.GlobalNamespace, name) is NamespaceSymbol package)
            return new BoundNamespaceExpression(syntax, package);

        Report("CNJ_NAME003", $"Cannot find variable '{name}'.", syntax.Span);
        return Bad(syntax);
    }

    private T? FindStaticImport<T>(string name, Func<TypeSymbol, string, T?> find) where T : class
        => File.StaticImports.Where(i => i.Name == name).Select(static i => i.Type).Concat(File.OnDemandStaticImports)
            .Select(t => find(KnownTypes.Unmap(t), name)).FirstOrDefault(static m => m is not null);

    private FieldSymbol? FindStaticField(TypeSymbol type, string name)
        => MemberLookup.FindFields(type, name).FirstOrDefault(f => f.IsStatic && IsAccessible(f, receiverType: null));

    private PropertyAccessors? FindStaticProperty(TypeSymbol type, string name)
        => MemberLookup.FindProperty(type, name) is PropertyAccessors property && property.Property.IsStatic && IsAccessible(property.Property, receiverType: null) ? property : null;

    ///<param name="type">The class inside of the method with the variable</param>
    private BoundExpression BindCapturedVariable(IdentifierNameSyntax syntax, SourceTypeSymbol type, Symbol variable)
    {
        var container = (SourceTypeSymbol)type.ContainingSymbol!;
        var local = variable as LocalVariableSymbol;
        if (local is not null && local == type.EnclosingScope!.VariableWithoutType)
        {
            Report("CNJ_LOCAL005", $"'{variable.Name}' cannot be used in its own initializer when its type is inferred.", syntax.Span);
            return Bad(syntax);
        }

        if (local is not null && local.ConstantValueOpt.HasValue)
            return new BoundLocalExpression(syntax, local);
        if (IsCutOff(container))
        {
            Report("CNJ_NAME004", $"The variable '{variable.Name}' of the method around the class cannot be used in static code.", syntax.Span);
            return Bad(syntax);
        }

        type.Capture(variable, syntax);
        if (local is not null)
            local.IsCaptured = true;

        return new BoundCapturedVariableExpression(syntax, variable, EnterInnerTypes(local?.Type ?? ((ParameterSymbol)variable).Type, container));
    }

    private BoundExpression BindImplicitField(IdentifierNameSyntax syntax, SourceTypeSymbol type, ImmutableArray<FieldSymbol> fields)
    {
        FieldSymbol? field = SelectField(syntax, type, fields, syntax.Span);
        if (field is null)
            return Bad(syntax);
        if (field.IsStatic)
        {
            CheckForwardReference(syntax, field);
            return CreateFieldAccess(syntax, receiver: null, field, syntax.Span);
        }

        if (IsStaticIn(type))
        {
            Report("CNJ_NAME004", $"The instance field '{field.Name}' cannot be used without an instance.", syntax.Span);
            return Bad(syntax);
        }

        if (IsInPrologueOf(type) && !IsUsableInPrologue(field))
        {
            ReportEarlyUse(field.Name, syntax.Span);
            return Bad(syntax);
        }

        CheckForwardReference(syntax, field);
        return CreateFieldAccess(syntax, new BoundThisExpression(syntax, GetThisType(type)), field, syntax.Span);
    }

    // The fields of the class itself can be used early, unless an initializer would overwrite them
    private bool IsUsableInPrologue(FieldSymbol field)
        => _lambda is null && field.OriginalDefinition is SourceFieldSymbol source && source.DeclaringType == Type && (source.Initializer is null || Type.IsInitializedEarly);

    // An initializer runs before the ones behind it, so it cannot read their fields by simple name, and those of an enum not at all
    private void CheckForwardReference(ExpressionSyntax syntax, FieldSymbol field)
    {
        if (_initializerPosition < 0 || field is not SourceFieldSymbol source || source.DeclaringType != Type || source.IsStatic != _isStatic ||
            ReferenceEquals(syntax, _assignmentTarget))
        {
            return;
        }

        if (source == _initializedField)
            Report("CNJ_NAME005", $"The initializer of '{field.Name}' cannot use '{field.Name}' itself.", syntax.Span);
        else if (source.Syntax.Span.Start > _initializerPosition)
            Report("CNJ_NAME005", $"'{field.Name}' cannot be used before its declaration.", syntax.Span);
    }

    private FieldSymbol? SelectField(SyntaxNode syntax, TypeSymbol type, ImmutableArray<FieldSymbol> fields, TextSpan position)
    {
        if (fields.Length == 1)
            return fields[0];

        string owners = string.Join("' and '", fields.Select(f => TypeFacts.Display(KnownTypes.GetDeclaringType(f))));
        Report("CNJ_NAME002", $"The reference to '{fields[0].Name}' in '{TypeFacts.Display(type)}' is ambiguous, '{owners}' declare it.", position);
        RecordCandidates(syntax, [.. fields], CandidateReason.Ambiguous);
        return null;
    }

    private void RecordCandidates(SyntaxNode syntax, ImmutableArray<Symbol> symbols, CandidateReason reason)
    {
        if (Recorder is not null)
            Recorder.Candidates[syntax] = (symbols, reason);
    }

    // Instances

    ///<summary>Returns the type of the instance of an enclosing class</summary>
    private NamedTypeSymbol GetThisType(SourceTypeSymbol type) => type == Type ? ThisType : (NamedTypeSymbol)EnterInnerTypes(Relations.GetThisType(type), type);

    ///<summary>Whether the code has no instance of an enclosing class</summary>
    private bool IsStaticIn(SourceTypeSymbol type)
    {
        bool isStatic = _isStatic;
        for (SourceTypeSymbol current = Type; current != type; current = (SourceTypeSymbol)current.ContainingSymbol!)
            isStatic |= !current.HasOuterInstance;

        return isStatic;
    }

    ///<summary>Whether the code runs before the constructor call of an enclosing class</summary>
    private bool IsInPrologueOf(SourceTypeSymbol type)
    {
        bool isInPrologue = _isInPrologue;
        for (SourceTypeSymbol current = Type; current != type; current = (SourceTypeSymbol)current.ContainingSymbol!)
            isInPrologue = current.EnclosingScope?.IsInPrologue == true;

        return isInPrologue;
    }

    ///<summary>Whether static code separates the current class from the method of an enclosing one, whose variables it cannot use then</summary>
    private bool IsCutOff(SourceTypeSymbol container)
    {
        bool isStatic = _isStatic && Type != container;
        for (SourceTypeSymbol current = Type; current != container; current = (SourceTypeSymbol)current.ContainingSymbol!)
            isStatic |= current.ContainingSymbol == container ? !current.IsInner : !current.HasOuterInstance;

        return isStatic;
    }

    private BoundExpression BindThis(ThisExpressionSyntax syntax)
    {
        SourceTypeSymbol? type = Type;
        if (syntax.Qualifier is not null)
        {
            BoundExpression bound = BindExpression(syntax.Qualifier);
            type = (bound as BoundTypeExpression)?.Type is TypeSymbol named ? FindEnclosingType(named) : null;
            if (type is null && (bound is BoundTypeExpression || !bound.HasErrors))
                Report("CNJ_EXPR006", "The name in front of 'this' must be an enclosing class with an instance.", syntax.Qualifier.Span);
        }

        return type is not null && CheckInstance(syntax, "this", type) ? new BoundThisExpression(syntax, GetThisType(type)) : Bad(syntax);
    }

    private SourceTypeSymbol? FindEnclosingType(TypeSymbol type)
    {
        SourceTypeSymbol? current = Type;
        while (current is not null && current != TypeRelations.GetDefinition(type))
            current = current.ContainingSymbol as SourceTypeSymbol;

        return current;
    }

    private bool CheckInstance(SyntaxNode syntax, string keyword, SourceTypeSymbol type)
    {
        if (IsStaticIn(type))
        {
            Report("CNJ_EXPR007", $"'{keyword}' cannot be used without an instance.", syntax.Span);
            return false;
        }

        if (IsInPrologueOf(type))
        {
            ReportEarlyUse(keyword, syntax.Span);
            return false;
        }

        return true;
    }

    // 'Interface.super' selects the default methods of a direct superinterface
    private BoundExpression BindSuper(SuperExpressionSyntax syntax)
    {
        TypeSymbol superType = Type.BaseType ?? KnownTypes.Object;
        SourceTypeSymbol? enclosing = null;
        if (syntax.Qualifier is not null)
        {
            BoundExpression qualifier = BindExpression(syntax.Qualifier);
            if (qualifier is BoundTypeExpression type && Type.Interfaces.FirstOrDefault(i => TypeRelations.GetDefinition(i) == type.Type) is TypeSymbol @interface)
                superType = @interface;
            else if (qualifier is BoundTypeExpression current && FindEnclosingType(current.Type) is SourceTypeSymbol found && !TypeFacts.IsInterface(found))
            {
                enclosing = found == Type ? null : found;
                superType = EnterInnerTypes(found.BaseType!, found);
            }
            else
            {
                if (qualifier is BoundTypeExpression || !qualifier.HasErrors)
                    Report("CNJ_EXPR006", "The name in front of 'super' must be an enclosing class or a direct superinterface.", syntax.Qualifier.Span);

                return Bad(syntax);
            }
        }
        else if (TypeFacts.IsInterface(Type))
        {
            Report("CNJ_EXPR007", "'super' cannot be used in an interface.", syntax.Span);
            return Bad(syntax);
        }

        return CheckInstance(syntax, "super", enclosing ?? Type) ? new BoundSuperExpression(syntax, superType, enclosing) : Bad(syntax);
    }

    // Members

    private BoundExpression BindMemberAccess(MemberAccessExpressionSyntax syntax)
    {
        string name = syntax.Name.Identifier.ValueText ?? "";
        TextSpan position = syntax.Name.Span;
        BoundExpression receiver;
        // 'this.field' can come before the constructor call
        if (_isInPrologue && syntax.Expression is ThisExpressionSyntax thisExpression && thisExpression.Qualifier is null &&
            MemberLookup.FindFields(Type, name) is [FieldSymbol assigned] && IsUsableInPrologue(assigned))
        {
            receiver = Record(syntax.Expression, new BoundThisExpression(syntax.Expression, ThisType));
        }
        else
            receiver = BindExpression(syntax.Expression);

        if (name.Length == 0)
            return Bad(syntax);
        if (syntax.TypeArgumentList is not null)
        {
            Report("CNJ_GENERIC002", "Only a call can have type arguments here.", syntax.TypeArgumentList.Span);
            return Bad(syntax);
        }

        if (receiver is BoundNamespaceExpression package)
            return BindMemberOfNamespaceOrType(package.Namespace, name, position) is Symbol member ? CreateTypeOrNamespace(syntax, member) : Bad(syntax);
        if (receiver.HasErrors)
            return Bad(syntax);
        if (TypeFacts.IsVoid(receiver.Type) || TypeFacts.IsPrimitive(receiver.Type))
        {
            Report("CNJ_NAME006", $"'{TypeFacts.Display(receiver.Type)}' has no members.", syntax.Expression.Span);
            return Bad(syntax);
        }

        bool isType = receiver is BoundTypeExpression;
        if (receiver.Type is ArrayTypeSymbol && !isType && name == "length")
            return new BoundArrayLengthExpression(syntax, receiver, KnownTypes.Int);

        ImmutableArray<FieldSymbol> fields = MemberLookup.FindFields(Relations.Capture(receiver.Type), name);
        if (!fields.IsEmpty)
        {
            FieldSymbol? field = SelectField(syntax, receiver.Type, fields, position);
            if (field is null)
                return Bad(syntax);
            if (!isType || field.IsStatic)
                return CreateFieldAccess(syntax, isType ? null : receiver, field, position);

            Report("CNJ_NAME004", $"The instance field '{name}' cannot be used without an instance.", position);
            return Bad(syntax);
        }

        if (MemberLookup.FindProperty(Relations.Capture(receiver.Type), name) is PropertyAccessors property)
        {
            if (!isType || property.Property.IsStatic)
                return CreatePropertyAccess(syntax, isType ? null : receiver, property, [], position);

            Report("CNJ_NAME004", $"The instance property '{name}' cannot be used without an instance.", position);
            return Bad(syntax);
        }

        if (isType && FindMemberType(receiver.Type, name) is not null)
            return BindMemberOfNamespaceOrType(receiver.Type, name, position) is Symbol nested ? CreateTypeOrNamespace(syntax, nested) : Bad(syntax);

        if (MemberLookup.HasEvent(receiver.Type, name))
            Report("CNJ_INTEROP002", $"'{name}' of '{TypeFacts.Display(receiver.Type)}' is an event, which Java can only use through its methods.", position);
        else
            Report("CNJ_NAME006", $"Cannot find field '{name}' in '{TypeFacts.Display(receiver.Type)}'.", position);

        return Bad(syntax);
    }

    private static BoundExpression CreateTypeOrNamespace(SyntaxNode syntax, Symbol symbol)
        => symbol is NamespaceSymbol package ? new BoundNamespaceExpression(syntax, package) : new BoundTypeExpression(syntax, (TypeSymbol)symbol);

    private BoundExpression CreateFieldAccess(ExpressionSyntax syntax, BoundExpression? receiver, FieldSymbol field, TextSpan position)
    {
        if (!IsAccessible(field, field.IsStatic || receiver is BoundSuperExpression ? null : receiver?.Type))
        {
            Report("CNJ_ACCESS001", $"'{field.Name}' of '{TypeFacts.Display(KnownTypes.GetDeclaringType(field))}' cannot be accessed from here.", position);
            RecordCandidates(syntax, [field], CandidateReason.Inaccessible);
            return Bad(syntax);
        }

        if (field.OriginalDefinition is SourceFieldSymbol && TypeFacts.IsError(field.Type))
            return Bad(syntax);
        if (IsUninitializedInEnum(field))
        {
            Report("CNJ_NAME008", $"The constants of an enum are created before its static field '{field.Name}' is set, so constructors and instance initializers cannot use it.", position);
            return Bad(syntax);
        }

        if (syntax is not IdentifierNameSyntax && field.IsStatic && !field.IsConst && Type.IsEnum)
            CheckForwardReference(syntax, field);

        if (field.OriginalDefinition is not SourceFieldSymbol && !TypeFacts.IsExpressible(field.Type))
        {
            Report("CNJ_INTEROP003", $"The type of '{field.Name}' cannot be expressed in Java.", position);
            return Bad(syntax);
        }

        // Only a simple name and a static field of a named type are constant expressions
        Optional<object> constant = default;
        if ((receiver is null || syntax is IdentifierNameSyntax) && (TypeFacts.IsPrimitive(field.Type) || TypeFacts.IsString(field.Type)))
            constant = field.ConstantValueOpt;

        return new BoundFieldExpression(syntax, field.IsStatic ? KeepSideEffects(receiver) : receiver, field, constant);
    }

    private bool IsUninitializedInEnum(FieldSymbol field)
        => field.IsStatic && !field.IsConst && field is SourceFieldSymbol source && source.DeclaringType.IsEnum && (source.DeclaringType == Type || source.DeclaringType == Type.BaseType) &&
            !_isStatic && (_owner is not MethodSymbol method || method.IsConstructor);

    ///<summary>Drops the receiver of a static member when nobody can notice that it is not evaluated</summary>
    private static BoundExpression? KeepSideEffects(BoundExpression? receiver)
        => receiver is BoundTypeExpression or BoundThisExpression or BoundSuperExpression or BoundLocalExpression or BoundParameterExpression ? null : receiver;
}
