using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;

namespace Cnidaria.Cpp;

internal sealed partial class Binder
{
    private sealed class ClassContext(ClassSymbol symbol)
    {
        public ClassSymbol Symbol { get; } = symbol;
        public Accessibility Accessibility { get; set; } = symbol.ClassKind == ClassKind.Class ? Accessibility.Private : Accessibility.Public;
        public List<FieldSymbol> Fields { get; } = [];

        /// <summary>Gets the member functions in the order they are declared</summary>
        public List<FunctionSymbol> Functions { get; } = [];
        public Dictionary<FunctionSymbol, InitDeclaratorSyntax> Overrides { get; } = [];

        /// <summary>Gets the bases whose constructors the class takes over</summary>
        public List<ClassSymbol> InheritedBases { get; } = [];
        public List<FunctionSymbol> ThreeWayComparisons { get; } = [];
    }

    private ClassSymbol? BindClass(ClassSpecifierSyntax syntax)
    {
        (Scope scope, string name)? target = GetTypeTarget(syntax, syntax.Name);
        if (target is not (Scope scope, string name))
            return null;

        var @class = name.Length == 0 ? null : scope.LookupLocal(name).FirstOrDefault(IsTypeName) as ClassSymbol;
        if (@class is not null && (@class.IsComplete || @class.IsBeingDefined))
        {
            Report(syntax, $"'{@class}' is already defined.");
            @class = new ClassSymbol(name, @class.ClassKind, scope.Owner ?? _function!.Function, scope);
        }
        else if (@class is null)
        {
            @class = new ClassSymbol(name, GetClassKind(syntax.Keyword.Kind), scope.Owner ?? _function!.Function, scope);
            Declare(syntax, @class, scope);
        }

        DefineClass(syntax, @class);
        return @class;
    }

    private void DefineClass(ClassSpecifierSyntax syntax, ClassSymbol @class)
    {
        @class.DeclaringSyntax = syntax;
        @class.IsFinal = syntax.FinalKeyword is not null;
        @class.IsBeingDefined = true;
        _data.Declarations[syntax] = @class;
        _data.Scopes[syntax] = @class.Scope;

        SpecifierInfo attributes = default;
        BindAttributes(syntax.Attributes, ref attributes);
        @class.RequestedAlignment = attributes.Alignment;

        State state = SaveState();
        ClassQueue queue = _queue ?? new ClassQueue();
        BindBases(syntax, @class);

        _scope = @class.Scope;
        _class = new ClassContext(@class);
        _queue = queue;
        _thisType = null;
        _isUnevaluated = false;

        // The class finds its own name as a member
        if (@class.Name.Length != 0)
            _scope.Declare(@class);
        foreach (DeclarationSyntax member in syntax.Members)
            BindMember(member);
        CompleteClass(_class);

        // The table of the class needs these even if nothing calls them
        if (_isLazy)
        {
            foreach (FunctionSymbol function in @class.VirtualFunctions)
                MarkUsed(function);
        }

        RestoreState(state);

        if (state.Queue is null)
        {
            while (queue.Initializers.TryDequeue(out Action? action) || queue.Bodies.TryDequeue(out action))
                action();
        }
    }

    private void BindBases(ClassSpecifierSyntax syntax, ClassSymbol @class)
    {
        var bases = ImmutableArray.CreateBuilder<BaseClass>();
        foreach (BaseSpecifierSyntax specifier in syntax.Bases)
        {
            Accessibility accessibility = syntax.Keyword.Kind == SyntaxKind.ClassKeyword ? Accessibility.Private : Accessibility.Public;
            bool isVirtual = false;
            foreach (SyntaxToken modifier in specifier.Modifiers)
            {
                switch (modifier.Kind)
                {
                    case SyntaxKind.PublicKeyword: accessibility = Accessibility.Public; break;
                    case SyntaxKind.ProtectedKeyword: accessibility = Accessibility.Protected; break;
                    case SyntaxKind.PrivateKeyword: accessibility = Accessibility.Private; break;
                    case SyntaxKind.VirtualKeyword: isVirtual = true; break;
                }
            }

            if (specifier.EllipsisToken is null)
            {
                Add(specifier, BindTypeName(specifier.Name, IsTypeName).Type, accessibility, isVirtual);
                continue;
            }

            foreach (TypeSymbol type in ExpandPack(specifier, () => BindTypeName(specifier.Name, IsTypeName).Type, out _))
                Add(specifier, type, accessibility, isVirtual);
        }

        @class.Bases = bases.ToImmutable();
        @class.VirtualBases = [.. @class.Bases.SelectMany(static @base => @base.IsVirtual ? @base.Type.VirtualBases.Add(@base.Type) : @base.Type.VirtualBases).Distinct()];

        void Add(BaseSpecifierSyntax specifier, TypeSymbol type, Accessibility accessibility, bool isVirtual)
        {
            if (type.IsError)
                return;

            EnsureComplete(type, specifier);
            if (type is not ClassSymbol @base || @base.IsUnion || @class.IsUnion)
                Report(specifier, "Only classes that are not unions can have and be base classes.");
            else if (!@base.IsComplete)
                Report(specifier, $"The type '{@base}' is incomplete.");
            else if (@base.IsFinal)
                Report(specifier, $"'{@base}' is final.");
            else if (bases.Any(other => ReferenceEquals(other.Type, @base)))
                Report(specifier, $"'{@base}' is already a base class.");
            else
                bases.Add(new BaseClass(@base, accessibility, isVirtual));
        }
    }

    private void BindMember(DeclarationSyntax syntax)
    {
        ClassContext context = _class!;
        switch (syntax)
        {
            case AttributedDeclarationSyntax attributed:
                BindMember(attributed.Declaration);
                break;

            case ExtensionDeclarationSyntax extension:
                BindMember(extension.Declaration);
                break;

            case AccessDeclarationSyntax access:
                context.Accessibility = access.Keyword.Kind switch
                {
                    SyntaxKind.PublicKeyword => Accessibility.Public,
                    SyntaxKind.ProtectedKeyword => Accessibility.Protected,
                    _ => Accessibility.Private,
                };
                break;

            case SimpleDeclarationSyntax declaration:
                BindMemberDeclaration(declaration, context);
                break;

            case FunctionDefinitionSyntax definition:
                BindMemberFunction(definition, context);
                break;

            default:
                BindCommonDeclaration(syntax);
                break;
        }
    }

    private void BindMemberDeclaration(SimpleDeclarationSyntax syntax, ClassContext context)
    {
        if (syntax.Declarators is [InitDeclaratorSyntax single] && TryDeclareAbbreviatedTemplate(syntax, single))
            return;

        SpecifierInfo specifiers = BindSpecifiers(syntax.Specifiers, isAlone: syntax.Declarators.IsEmpty);
        if (syntax.Declarators.IsEmpty)
        {
            if (specifiers.IsFriend)
            {
                if (specifiers.Type.Type is ClassSymbol friend)
                    context.Symbol.Friends.Add(friend);
            }
            else if (specifiers.DeclaredType is ClassSymbol anonymous && anonymous.Name.Length == 0)
            {
                AddAnonymousMember(syntax, context, anonymous);
            }
            else if (specifiers.DeclaredType is null && !specifiers.Type.Type.IsError)
            {
                Report(syntax, "The declaration declares nothing.");
            }

            return;
        }

        foreach (InitDeclaratorSyntax declarator in syntax.Declarators)
        {
            DeclaratorInfo info = BindDeclarator(declarator.Declarator, specifiers);
            if (info.HasErrors)
            {
                DeclareError(info.Name);
                continue;
            }

            if (specifiers.IsTypedef)
            {
                DeclareTypedef(declarator, specifiers, info);
            }
            else if (info.Type.Type.IsFunction)
            {
                FunctionSymbol? function = DeclareFunction(declarator, specifiers, info, isDefinition: false);
                if (function is null)
                    continue;

                if (specifiers.IsFriend)
                    context.Symbol.Friends.Add(function);
                else
                    BindVirtualSpecifiers(declarator, function, context);
                if (declarator.Initializer is not null)
                    BindPureSpecifier(declarator.Initializer, function);
            }
            else if (specifiers.IsFriend)
            {
                Report(declarator, "Only functions and classes can be friends.");
            }
            else if (specifiers.StorageClass == StorageClass.Static)
            {
                if (BindVariable(declarator, specifiers, info) is BoundVariableDeclaration variable)
                    _variables.Add(variable);
            }
            else
            {
                BindField(declarator, specifiers, info, context);
            }
        }
    }

    private void BindVirtualSpecifiers(InitDeclaratorSyntax syntax, FunctionSymbol function, ClassContext context)
    {
        foreach (SyntaxToken token in syntax.VirtualSpecifiers)
        {
            if (token.ContextualKind == SyntaxKind.FinalKeyword)
                function.IsFinal = true;
            context.Overrides[function] = syntax;
        }
    }

    private void BindPureSpecifier(InitializerSyntax syntax, FunctionSymbol function)
    {
        if (syntax is not EqualsInitializerSyntax equals || equals.Value is not LiteralExpressionSyntax literal || literal.LiteralToken.Kind != SyntaxKind.IntegerLiteralToken || literal.LiteralToken.Text != "0")
            Report(syntax, "A function cannot have an initializer.");
        else if (!function.IsVirtual && !function.IsMember)
            Report(syntax, "Only a virtual function can be pure.");
        else
            function.IsPureVirtual = true;
    }

    private void BindMemberFunction(FunctionDefinitionSyntax syntax, ClassContext context)
    {
        if (TryDeclareAbbreviatedTemplate(syntax, syntax.Declarator))
            return;

        SpecifierInfo specifiers = BindSpecifiers(syntax.Specifiers);
        DeclaratorInfo info = BindDeclarator(syntax.Declarator.Declarator, specifiers);
        if (info.HasErrors)
        {
            DeclareError(info.Name);
            return;
        }

        if (!info.Type.Type.IsFunction || info.ParameterScope is null)
        {
            Report(syntax, "Expected a function in front of the body.");
            return;
        }

        FunctionSymbol? function = DeclareFunction(syntax.Declarator, specifiers, info, isDefinition: true);
        if (function is null)
            return;

        _data.Declarations[syntax] = function;
        if (specifiers.IsFriend)
            context.Symbol.Friends.Add(function);
        else
            BindVirtualSpecifiers(syntax.Declarator, function, context);
        DefineFunction(syntax, function, info.ParameterScope);
    }

    private void BindField(InitDeclaratorSyntax syntax, SpecifierInfo specifiers, DeclaratorInfo info, ClassContext context)
    {
        QualifiedType type = info.Type;
        if (info.Name is not (null or IdentifierNameSyntax))
        {
            Report(syntax, "A member needs a plain name.");
            return;
        }

        string name = (info.Name as IdentifierNameSyntax)?.IdentifierToken.Text ?? string.Empty;
        if (ContainsPlaceholder(type))
        {
            Report(syntax, "A non-static member cannot have the type 'auto'.");
            DeclareError(info.Name);
            return;
        }

        // The last member of a C struct can be an array without a bound, which takes up no space
        if (!type.Type.IsUnboundedArray && !RequireComplete(syntax, type))
        {
            DeclareError(info.Name);
            return;
        }

        BindAttributes(syntax.Attributes, ref specifiers);
        var field = new FieldSymbol(name, type, context.Fields.Count)
        {
            IsMutable = specifiers.IsMutable,
            Alignment = specifiers.Alignment,
            HasInitializer = syntax.Initializer is not null,
            HasNoUniqueAddress = specifiers.HasNoUniqueAddress,
        };

        if (syntax.BitFieldWidth is not null)
        {
            if (!type.Type.IsInteger && type.Type is not EnumSymbol)
            {
                Report(syntax, "A bit-field needs an integer or enumeration type.");
                return;
            }

            if (BindIntegerConstant(syntax.BitFieldWidth) is not Int128 width)
                return;
            if (width < 0 || (width == 0 && name.Length != 0) || width > 1 << 16)
            {
                Report(syntax.BitFieldWidth, "The width of the bit-field is not valid.");
                return;
            }

            field.BitWidth = (int)width;
        }
        else if (name.Length == 0)
        {
            Report(syntax, "Expected a name.");
            return;
        }

        context.Fields.Add(field);
        Declare(syntax, field);
        if (syntax.Initializer is not null)
        {
            Defer(isBody: false, () =>
            {
                _thisType = new QualifiedType(context.Symbol);
                field.Initializer = BindInitializer(syntax.Initializer, type, syntax);
            });
        }
    }

    private void AddAnonymousMember(SyntaxNode syntax, ClassContext context, ClassSymbol anonymous)
    {
        var field = new FieldSymbol(string.Empty, new QualifiedType(anonymous), context.Fields.Count);
        context.Fields.Add(field);
        Declare(syntax, field);
        anonymous.AnonymousField = field;
        anonymous.IsAnonymous = true;
        foreach (FieldSymbol member in anonymous.Scope.Symbols.OfType<FieldSymbol>())
        {
            if (_scope.LookupLocal(member.Name).Any(other => IsConflict(other, member)))
                Report(member.DeclaringSyntax, $"'{member.Name}' is already declared in this scope.");
            else
                _scope.Declare(member);
        }
    }

    private void AddMemberFunction(InitDeclaratorSyntax syntax, ClassContext context, FunctionSymbol function)
    {
        ClassSymbol @class = context.Symbol;
        if (function.IsDestructor && @class.Destructor is FunctionSymbol previous)
        {
            // Of two destructors the one that satisfies a constraint counts
            if (previous.Constraint is not null)
                return;
            context.Functions.Remove(previous);
        }

        context.Functions.Add(function);
        switch (function.FunctionKind)
        {
            case FunctionKind.Constructor:
                @class.Constructors = @class.Constructors.Add(function);
                break;

            case FunctionKind.Destructor:
                if (function.Name.AsSpan(1).SequenceEqual(@class.Name) && function.Parameters.IsEmpty)
                    @class.Destructor = function;
                else
                    Report(syntax, "A destructor has the name of its class and no parameters.");
                break;

            case FunctionKind.Conversion:
                @class.Conversions = @class.Conversions.Add(function);
                if (function.Parameters.Length != (function.HasExplicitObject ? 1 : 0) || function.IsStatic)
                    Report(syntax, "A conversion function has no parameters and is not static.");
                break;

            default:
                ReportFunctionConflict(syntax, @class.Scope, function);
                @class.Scope.Declare(function);
                break;
        }
    }

    private void InheritConstructors(SyntaxNode syntax, ClassContext context, ClassSymbol @base)
    {
        if (context.Symbol.Bases.Any(other => ReferenceEquals(other.Type, @base)))
            context.InheritedBases.Add(@base);
        else
            Report(syntax, $"'{@base}' is not a direct base of '{context.Symbol}'.");
    }

    private void AddInheritedConstructors(ClassSymbol @class, ClassSymbol @base)
    {
        foreach (FunctionSymbol origin in @base.Constructors)
        {
            if (origin.SpecialMember != SpecialMember.None)
                continue;

            ImmutableArray<ParameterSymbol> parameters = [.. origin.Parameters.Select(static parameter => new ParameterSymbol(parameter.Name, parameter.Type, parameter.Ordinal))];
            CopyDefaults(origin.Parameters, parameters);
            var function = new FunctionSymbol(@class.Name, origin.FunctionType, parameters, FunctionKind.Constructor)
            {
                DeclaringSyntax = origin.DeclaringSyntax,
                ContainingSymbol = @class,
                Accessibility = origin.Accessibility,
                IsConstexpr = origin.IsConstexpr,
                IsExplicit = origin.IsExplicit,
                IsDeleted = origin.IsDeleted,
                Constraint = origin.Constraint,
            };
            if (@class.Constructors.Any(other => IsSameFunction(other, function)))
                continue;

            if (origin.Template is FunctionTemplate template)
            {
                function.Template = new FunctionTemplate(template.Definition);
                function.InheritedFrom = origin;
            }
            else
            {
                MakeInherited(function, origin);
            }

            @class.Constructors = @class.Constructors.Add(function);
        }
    }

    /// <summary>Has a constructor pass its arguments to that of a base class</summary>
    private void MakeInherited(FunctionSymbol function, FunctionSymbol origin)
    {
        function.IsInline = true;
        function.IsDefined = true;
        function.InheritedFrom = origin;
        function.PendingBody = () => DefineImplicit(function, (syntax, _) => BindConstructorInitializers(null, function), static (_, _) => []);
    }

    private static SpecialMember GetSpecialMember(FunctionSymbol function, ClassSymbol @class)
    {
        if (function.IsDestructor)
            return SpecialMember.Destructor;

        bool isAssignment = function.OperatorKind == SyntaxKind.EqualsToken;
        if (!function.IsConstructor && !isAssignment)
            return SpecialMember.None;

        int next = function.HasExplicitObject ? 1 : 0;
        if (function.Parameters.Length == next)
            return isAssignment ? SpecialMember.None : SpecialMember.DefaultConstructor;

        QualifiedType type = function.Parameters[next].Type;
        TypeSymbol referred = (type.Type as ReferenceTypeSymbol)?.ReferredType.Type ?? type.Type;
        if (ReferenceEquals(referred, @class) && function.RequiredParameterCount <= next + 1)
        {
            bool isMove = type.Type is ReferenceTypeSymbol reference && reference.IsRValue;
            if (isAssignment)
                return isMove ? SpecialMember.MoveAssignment : SpecialMember.CopyAssignment;
            if (type.Type.IsReference)
                return isMove ? SpecialMember.MoveConstructor : SpecialMember.CopyConstructor;
        }

        return !isAssignment && function.RequiredParameterCount == 0 ? SpecialMember.DefaultConstructor : SpecialMember.None;
    }

    private bool CheckOperator(SyntaxNode syntax, FunctionSymbol function)
    {
        SyntaxKind kind = function.OperatorKind;
        if (kind is SyntaxKind.NewKeyword or SyntaxKind.DeleteKeyword)
            return true;

        bool isMember = function.IsMember;
        if (!isMember)
        {
            if (kind is SyntaxKind.EqualsToken or SyntaxKind.OpenParenToken or SyntaxKind.OpenBracketToken or SyntaxKind.ArrowToken)
            {
                Report(syntax, $"'{function.Name}' has to be a member function.");
                return false;
            }

            if (!function.Parameters.Any(static parameter => (parameter.Type.Type as ReferenceTypeSymbol)?.ReferredType.Type is ClassSymbol or EnumSymbol
                || parameter.Type.Type is ClassSymbol or EnumSymbol || parameter.Type.Type.IsDependent))
            {
                Report(syntax, "An operator function needs a parameter of a class or enumeration type.");
                return false;
            }
        }

        if (kind is SyntaxKind.OpenParenToken or SyntaxKind.OpenBracketToken)
            return true;

        int count = function.Parameters.Length + (isMember && !function.HasExplicitObject ? 1 : 0);
        bool isValid = kind switch
        {
            SyntaxKind.PlusToken or SyntaxKind.MinusToken or SyntaxKind.StarToken or SyntaxKind.AmpersandToken
                or SyntaxKind.PlusPlusToken or SyntaxKind.MinusMinusToken => count is 1 or 2,
            SyntaxKind.BangToken or SyntaxKind.TildeToken or SyntaxKind.ArrowToken => count == 1,
            _ => count == 2,
        };
        if (!isValid)
            Report(syntax, $"'{function.Name}' has the wrong number of parameters.");
        return isValid;
    }

    // Completion

    private void CompleteClass(ClassContext context)
    {
        ClassSymbol @class = context.Symbol;
        @class.Fields = [.. context.Fields];
        for (int i = 0; i < context.Fields.Count - 1; i++)
        {
            if (context.Fields[i].Type.Type.IsUnboundedArray)
                Report(context.Fields[i].DeclaringSyntax, "Only the last member can be an array without a size.");
        }

        foreach (ClassSymbol @base in context.InheritedBases)
            AddInheritedConstructors(@class, @base);
        if (@class.Destructor is null)
            context.Functions.Add(@class.Destructor = CreateSpecialMember(@class, SpecialMember.Destructor, []));

        DeclareEquality(context);
        BindOverrides(context);
        @class.IsPolymorphic = !@class.VirtualFunctions.IsEmpty || @class.Bases.Any(static @base => @base.Type.IsPolymorphic);
        if (@class.VirtualBases.IsEmpty)
        {
            @class.PureVirtualFunctions = [
                .. @class.VirtualFunctions.Where(static function => function.IsPureVirtual),
                .. @class.Bases.SelectMany(static @base => @base.Type.PureVirtualFunctions).Where(pure => !@class.VirtualFunctions.Any(function => function.OverriddenFunctions.Contains(pure)))];
        }
        else
        {
            @class.Object = Subobject.Create(@class);
            FindPureFunctions(@class);
        }

        @class.IsAbstract = !@class.PureVirtualFunctions.IsEmpty;
        @class.IsAggregate = @class.Constructors.IsEmpty
            && @class.VirtualFunctions.IsEmpty
            && @class.VirtualBases.IsEmpty
            && @class.Fields.All(static field => field.Accessibility == Accessibility.Public)
            && @class.Bases.All(static @base => @base.Accessibility == Accessibility.Public);

        // The destructor comes first, as the constructors depend on it
        ComputeSpecialMember(@class.Destructor, @class);
        DeclareImplicitMembers(@class);
        @class.Complete(ClassLayout.Compute(@class, _facts));

        // Its address goes into the table of the class
        if (@class.Destructor is FunctionSymbol destructor && destructor.IsVirtual && !destructor.IsUserProvided && !destructor.IsDeleted)
            QueueSpecialMember(destructor);
        foreach (FunctionSymbol function in @class.VirtualFunctions)
        {
            if (function.IsDefaulted && IsComparison(function.OperatorKind))
                MarkUsed(function);
        }
    }

    private void BindOverrides(ClassContext context)
    {
        ClassSymbol @class = context.Symbol;
        var virtualFunctions = ImmutableArray.CreateBuilder<FunctionSymbol>();
        foreach (FunctionSymbol function in context.Functions)
        {
            if (function.IsConstructor || function.IsStatic || function.HasExplicitObject)
                continue;

            var overridden = new List<FunctionSymbol>();
            foreach (BaseClass @base in @class.Bases)
                FindOverridden(@base.Type, function, overridden);

            SyntaxNode syntax = function.DeclaringSyntax ?? @class.DeclaringSyntax!;
            foreach (FunctionSymbol other in overridden)
            {
                if (other.IsFinal)
                    Report(syntax, $"'{other.ToDisplayString()}' is final.");
                if (!IsCovariant(function.FunctionType.ReturnType, other.FunctionType.ReturnType))
                    Report(syntax, $"The return type differs from that of '{other.ToDisplayString()}'.");
            }

            function.OverriddenFunctions = [.. overridden];
            function.IsVirtual |= overridden.Count != 0;
            if (overridden.Count == 0 && context.Overrides.TryGetValue(function, out InitDeclaratorSyntax? declarator)
                && (!function.IsVirtual || declarator.VirtualSpecifiers.Any(static token => token.ContextualKind == SyntaxKind.OverrideKeyword)))
            {
                Report(declarator, $"'{function.ToDisplayString()}' does not override anything.");
            }

            if (function.IsPureVirtual && !function.IsVirtual)
                Report(syntax, "Only a virtual function can be pure.");
            if (function.IsVirtual)
                virtualFunctions.Add(function);
        }

        @class.VirtualFunctions = virtualFunctions.ToImmutable();
    }

    // Classes on different ways to a virtual base can override the same function
    private void FindPureFunctions(ClassSymbol @class)
    {
        var pure = new List<FunctionSymbol>();
        foreach (Subobject item in @class.Object.All)
        {
            foreach (FunctionSymbol function in item.Class.VirtualFunctions)
            {
                if (@class.Object.FindOverrider(function, item) is not (FunctionSymbol overrider, _))
                    Report(@class.DeclaringSyntax, $"More than one class overrides '{function.ToDisplayString()}' in '{@class}'.");
                else if (overrider.IsPureVirtual && !pure.Contains(overrider))
                    pure.Add(overrider);
            }
        }

        @class.PureVirtualFunctions = [.. pure];
    }

    private static void FindOverridden(ClassSymbol @class, FunctionSymbol function, List<FunctionSymbol> result)
    {
        FunctionSymbol? match = @class.VirtualFunctions.FirstOrDefault(other => function.IsDestructor
            ? other.IsDestructor
            : !other.IsDestructor && other.Name == function.Name && IsSameFunction(other, function));
        if (match is not null)
        {
            if (!result.Contains(match))
                result.Add(match);
            return;
        }

        foreach (BaseClass @base in @class.Bases)
            FindOverridden(@base.Type, function, result);
    }

    // An override can return a pointer or reference to a class derived from the original one
    private static bool IsCovariant(QualifiedType type, QualifiedType original)
    {
        if (type == original)
            return true;

        (QualifiedType Target, QualifiedType OriginalTarget)? targets = (type.Type, original.Type) switch
        {
            (PointerTypeSymbol first, PointerTypeSymbol second) => (first.PointeeType, second.PointeeType),
            (ReferenceTypeSymbol first, ReferenceTypeSymbol second) when first.IsRValue == second.IsRValue => (first.ReferredType, second.ReferredType),
            _ => null,
        };
        return targets is (QualifiedType target, QualifiedType originalTarget)
            && target.Type is ClassSymbol derived
            && originalTarget.Type is ClassSymbol @base
            && derived.GetDistanceTo(@base) >= 0
            && (target.Qualifiers & ~originalTarget.Qualifiers) == 0;
    }

    // Special member functions

    private FunctionSymbol CreateSpecialMember(ClassSymbol @class, SpecialMember kind, ImmutableArray<QualifiedType> parameterTypes)
    {
        (string name, FunctionKind functionKind) = kind switch
        {
            SpecialMember.Destructor => ("~" + @class.Name, FunctionKind.Destructor),
            SpecialMember.CopyAssignment or SpecialMember.MoveAssignment => ("operator=", FunctionKind.Operator),
            _ => (@class.Name, FunctionKind.Constructor),
        };
        bool isAssignment = functionKind == FunctionKind.Operator;
        QualifiedType returnType = isAssignment ? _types.ReferenceTo(new QualifiedType(@class), isRValue: false) : TypeCatalog.Void;
        return new FunctionSymbol(
            name,
            _types.Function(returnType, parameterTypes, isNoexcept: kind == SpecialMember.Destructor),
            [.. parameterTypes.Select(static (type, index) => new ParameterSymbol(string.Empty, type, index))],
            functionKind)
        {
            ContainingSymbol = @class,
            SpecialMember = kind,
            OperatorKind = isAssignment ? SyntaxKind.EqualsToken : SyntaxKind.None,
            IsImplicit = true,
            IsInline = true,
        };
    }

    private void DeclareImplicitMembers(ClassSymbol @class)
    {
        ImmutableArray<FunctionSymbol> assignments = [.. @class.Scope.LookupLocal("operator=").OfType<FunctionSymbol>().Where(function => ReferenceEquals(function.ContainingClass, @class))];
        bool hasCopyConstructor = Has(@class.Constructors, SpecialMember.CopyConstructor);
        bool hasMoveConstructor = Has(@class.Constructors, SpecialMember.MoveConstructor);
        bool hasCopyAssignment = Has(assignments, SpecialMember.CopyAssignment);
        bool hasMoveAssignment = Has(assignments, SpecialMember.MoveAssignment);
        bool hasMove = hasMoveConstructor || hasMoveAssignment;
        bool canMove = !hasMove && !hasCopyConstructor && !hasCopyAssignment && @class.Destructor!.IsImplicit;

        foreach (FunctionSymbol function in @class.Constructors.Concat(assignments))
            ComputeSpecialMember(function, @class);

        if (@class.Constructors.All(static function => function.InheritedFrom is not null))
            AddConstructor(CreateSpecialMember(@class, SpecialMember.DefaultConstructor, []));

        var type = new QualifiedType(@class);
        if (!hasCopyConstructor)
            AddConstructor(CreateSpecialMember(@class, SpecialMember.CopyConstructor, [GetCopyParameter(SpecialMember.CopyConstructor)]), hasMove);
        if (!hasCopyAssignment)
            AddAssignment(CreateSpecialMember(@class, SpecialMember.CopyAssignment, [GetCopyParameter(SpecialMember.CopyAssignment)]), hasMove);
        if (!canMove)
            return;

        // An implicit move that would be deleted is left out, so that the copy takes its place
        FunctionSymbol constructor = CreateSpecialMember(@class, SpecialMember.MoveConstructor, [_types.ReferenceTo(type, isRValue: true)]);
        ComputeSpecialMember(constructor, @class);
        if (!constructor.IsDeleted)
            @class.Constructors = @class.Constructors.Add(constructor);

        FunctionSymbol assignment = CreateSpecialMember(@class, SpecialMember.MoveAssignment, [_types.ReferenceTo(type, isRValue: true)]);
        ComputeSpecialMember(assignment, @class);
        if (!assignment.IsDeleted)
            @class.Scope.Declare(assignment);

        static bool Has(ImmutableArray<FunctionSymbol> functions, SpecialMember kind)
            => functions.Any(function => function.SpecialMember == kind);

        void AddConstructor(FunctionSymbol function, bool isDeleted = false)
        {
            ComputeSpecialMember(function, @class);
            function.IsDeleted |= isDeleted;
            @class.Constructors = @class.Constructors.Add(function);
        }

        void AddAssignment(FunctionSymbol function, bool isDeleted)
        {
            ComputeSpecialMember(function, @class);
            function.IsDeleted |= isDeleted;
            @class.Scope.Declare(function);
        }

        // The source is const unless some part can only be copied from an object that is not
        QualifiedType GetCopyParameter(SpecialMember kind)
        {
            bool isConst = GetSubobjects(@class, kind).All(part => part.Type is not ClassSymbol element
                || FindSpecialMember(element, kind)?.Parameters is not [ParameterSymbol source, ..]
                || source.Type.Type is not ReferenceTypeSymbol reference || reference.ReferredType.IsConst);
            return _types.ReferenceTo(isConst ? _types.Qualify(type, TypeQualifiers.Const) : type, isRValue: false);
        }
    }

    /// <summary>Gets the parts a special member of a class is made of</summary>
    private static IEnumerable<(TypeSymbol Type, FieldSymbol? Field)> GetSubobjects(ClassSymbol @class, SpecialMember kind)
    {
        // Assignment leaves indirect bases to the direct ones, and an abstract class never constructs virtual bases
        bool isAssignment = kind is SpecialMember.CopyAssignment or SpecialMember.MoveAssignment;
        foreach (BaseClass @base in @class.Bases)
        {
            if (!@base.IsVirtual || isAssignment)
                yield return (@base.Type, null);
        }

        if (!isAssignment && (!@class.IsAbstract || kind == SpecialMember.Destructor))
        {
            foreach (ClassSymbol @base in @class.VirtualBases)
                yield return (@base, null);
        }

        foreach (FieldSymbol field in @class.Fields)
        {
            if (!field.IsUnnamedBitField)
                yield return (GetElementType(field.Type.Type), field);
        }
    }

    private static TypeSymbol GetElementType(TypeSymbol type)
    {
        while (type is ArrayTypeSymbol array)
            type = array.ElementType.Type;
        return type;
    }

    /// <summary>Finds the special member an object of a class is made, copied, moved or destroyed with</summary>
    private static FunctionSymbol? FindSpecialMember(ClassSymbol @class, SpecialMember kind)
    {
        IEnumerable<FunctionSymbol> functions = kind switch
        {
            SpecialMember.Destructor => @class.Destructor is null ? [] : [@class.Destructor],
            SpecialMember.CopyAssignment or SpecialMember.MoveAssignment => @class.Scope.LookupLocal("operator=").OfType<FunctionSymbol>(),
            _ => @class.Constructors,
        };
        FunctionSymbol? result = kind == SpecialMember.DefaultConstructor
            ? functions.FirstOrDefault(static function => function.RequiredParameterCount == 0 && !function.IsTemplate)
            : functions.Where(function => function.SpecialMember == kind).MinBy(static function => function.Constraint is null);
        return result ?? kind switch
        {
            SpecialMember.MoveConstructor => FindSpecialMember(@class, SpecialMember.CopyConstructor),
            SpecialMember.MoveAssignment => FindSpecialMember(@class, SpecialMember.CopyAssignment),
            _ => null,
        };
    }

    /// <summary>Finds out whether a special member the user did not write is trivial or deleted</summary>
    private void ComputeSpecialMember(FunctionSymbol function, ClassSymbol @class)
    {
        SpecialMember kind = function.SpecialMember;
        if (kind == SpecialMember.None || function.IsUserProvided)
            return;

        bool isConstructor = kind is SpecialMember.DefaultConstructor or SpecialMember.CopyConstructor or SpecialMember.MoveConstructor;
        bool isTrivial = kind == SpecialMember.Destructor ? !function.IsVirtual : !@class.HasTable;
        bool isDeleted = false, isNoexcept = true;
        foreach ((TypeSymbol type, FieldSymbol? field) in GetSubobjects(@class, kind))
        {
            bool isTrivialPart = true;
            if (kind == SpecialMember.DefaultConstructor && field?.HasInitializer == true)
            {
                isTrivial = false;
            }
            else if (type is ClassSymbol element)
            {
                FunctionSymbol? used = FindSpecialMember(element, kind);
                isDeleted |= used is null || used.IsDeleted || !CanUse(used, field is null);
                isTrivialPart = used?.IsTrivial == true;
                isNoexcept &= used?.FunctionType.IsNoexcept == true;

                // An anonymous union can leave its members uninitialized
                if (kind == SpecialMember.DefaultConstructor && field?.IsAnonymous == true && element.IsUnion && element.Fields.Any(static member => member.HasInitializer))
                    isTrivial = false;
            }
            else if (type.IsReference)
            {
                isDeleted |= kind is SpecialMember.DefaultConstructor or SpecialMember.CopyAssignment or SpecialMember.MoveAssignment;
            }

            if (field is not null && field.Type.IsConst)
            {
                isDeleted |= kind is SpecialMember.CopyAssignment or SpecialMember.MoveAssignment
                    || (kind == SpecialMember.DefaultConstructor && !@class.IsUnion && !field.HasInitializer && type is not ClassSymbol);
            }

            if (isConstructor && (type as ClassSymbol)?.Destructor is FunctionSymbol destructor)
                isDeleted |= destructor.IsDeleted || !CanUse(destructor, field is null);

            // Nothing knows which member of a union to take care of
            isDeleted |= @class.IsUnion && !isTrivialPart;
            isTrivial &= isTrivialPart;
        }

        function.IsTrivial = isTrivial && !function.HasExplicitObject;
        function.IsDeleted |= isDeleted;
        if (isNoexcept && !function.FunctionType.IsNoexcept)
            function.Type = new QualifiedType(_types.WithNoexcept(function.FunctionType, true));

        bool CanUse(FunctionSymbol used, bool isBase)
            => used.Accessibility == Accessibility.Public
                || (isBase && used.Accessibility == Accessibility.Protected)
                || used.ContainingClass!.Friends.Contains(@class);
    }

    private void MarkUsed(FunctionSymbol function)
    {
        if (_isUnevaluated)
            return;

        if (function.SpecialMember != SpecialMember.None && !function.IsUserProvided && !function.IsTrivial && !function.IsDeleted)
            QueueSpecialMember(function);
        if (function.IsUsed)
            return;

        function.IsUsed = true;
        if (function.PendingBody is not null)
            _pendingFunctions.Enqueue(function);
    }

    private void QueueSpecialMember(FunctionSymbol function)
    {
        if (function.IsQueued)
            return;

        function.IsQueued = true;
        function.IsDefined = true;
        _usedSpecialMembers.Enqueue(function);
    }

    private void UseDestructor(SyntaxNode? syntax, QualifiedType type)
    {
        if (GetElementType(type.Type) is not ClassSymbol @class || @class.Destructor is not FunctionSymbol destructor || _isUnevaluated)
            return;

        if (destructor.IsDeleted)
            Report(syntax, $"The destructor of '{destructor.ContainingClass}' is deleted.");
        else
            CheckAccess(syntax, destructor, null);
        MarkUsed(destructor);
    }

    private void UseSubobjectDestructors(SyntaxNode? syntax, ClassSymbol @class)
    {
        foreach ((TypeSymbol type, FieldSymbol? field) in GetSubobjects(@class, SpecialMember.Destructor))
        {
            // What an anonymous union holds is up to the class around it
            if (!@class.IsUnion && type is ClassSymbol && field?.IsAnonymous != true)
                UseDestructor(field?.DeclaringSyntax ?? syntax, new QualifiedType(type));
        }
    }

    /// <summary>Writes the body of a special member the program uses but does not define</summary>
    private void DefineSpecialMember(FunctionSymbol function) => DefineImplicit(
        function,
        (syntax, @class) => function.SpecialMember switch
        {
            SpecialMember.DefaultConstructor => BindConstructorInitializers(null, function),
            SpecialMember.CopyConstructor or SpecialMember.MoveConstructor => CopySubobjects(syntax, function, @class),
            _ => [],
        },
        (syntax, @class) => function.SpecialMember is SpecialMember.CopyAssignment or SpecialMember.MoveAssignment ? AssignSubobjects(syntax, function, @class) : []);

    private void DefineImplicit(
        FunctionSymbol function,
        Func<SyntaxNode, ClassSymbol, ImmutableArray<BoundMemberInitializer>> bindInitializers,
        Func<SyntaxNode, ClassSymbol, ImmutableArray<BoundStatement>> bindStatements)
    {
        if (_bodies.ContainsKey(function))
            return;

        ClassSymbol @class = function.ContainingClass ?? GetComparedClass(function)!;
        SyntaxNode syntax = function.DeclaringSyntax ?? @class.DeclaringSyntax!;
        State state = SaveState();
        RestoreState(new State(
            new Scope(ScopeKind.Parameters, @class.Scope), new FunctionContext(function),
            function.HasThis ? new QualifiedType(@class, function.FunctionType.Qualifiers) : null,
            LanguageLinkage.Cpp, null, null, false, _data, false, _isLazy, null, _instantiated));
        ImmutableArray<BoundMemberInitializer> initializers = bindInitializers(syntax, @class);
        ImmutableArray<BoundStatement> statements = bindStatements(syntax, @class);
        if (function.IsConstructor || function.IsDestructor)
            UseSubobjectDestructors(syntax, @class);
        AddFunction(new BoundFunctionDefinition(function.DeclaringSyntax, function, initializers, new BoundCompoundStatement(null, statements)));
        RestoreState(state);
    }

    private BoundExpression GetCopySource(FunctionSymbol function)
    {
        BoundExpression source = MakeVariableExpression(null, function.Parameters[^1]);
        return function.SpecialMember is SpecialMember.MoveConstructor or SpecialMember.MoveAssignment ? ToXValue(source) : source;
    }

    private BoundExpression ToXValue(BoundExpression expression)
        => new BoundConversion(expression.Syntax, ConversionKind.Reinterpret, expression, expression.Type, ValueCategory.XValue);

    private ImmutableArray<BoundMemberInitializer> CopySubobjects(SyntaxNode syntax, FunctionSymbol function, ClassSymbol @class)
    {
        BoundExpression source = GetCopySource(function);
        var initializers = ImmutableArray.CreateBuilder<BoundMemberInitializer>();
        foreach ((ClassSymbol @base, bool isVirtual) in GetConstructedBases(@class))
            initializers.Add(new BoundMemberInitializer(null, @base, DirectInitialize(new QualifiedType(@base), [GetBasePart(syntax, source, @base, isVirtual)], syntax)) { IsVirtualBase = isVirtual });

        foreach (FieldSymbol field in @class.Fields)
        {
            if (field.IsUnnamedBitField)
                continue;

            BoundExpression part = MakeFieldAccess(syntax, source, field);
            BoundExpression value = field.Type.Type switch
            {
                ReferenceTypeSymbol reference when reference.IsRValue => ToXValue(part),
                ReferenceTypeSymbol => part,
                ArrayTypeSymbol array => CopyArray(array, part, SpecialMember.CopyConstructor, field.Type),
                _ => DirectInitialize(field.Type, [part], syntax),
            };
            initializers.Add(new BoundMemberInitializer(null, field, value));
        }

        return initializers.ToImmutable();
    }

    private ImmutableArray<BoundStatement> AssignSubobjects(SyntaxNode syntax, FunctionSymbol function, ClassSymbol @class)
    {
        BoundExpression source = GetCopySource(function);
        BoundExpression target = function.HasThis ? MakeThisObject(null)! : MakeVariableExpression(null, function.Parameters[0]);
        var statements = ImmutableArray.CreateBuilder<BoundStatement>();
        foreach (BaseClass @base in @class.Bases)
            Add(BindAssignment(syntax, GetBasePart(syntax, target, @base.Type, @base.IsVirtual), GetBasePart(syntax, source, @base.Type, @base.IsVirtual)));

        foreach (FieldSymbol field in @class.Fields)
        {
            if (field.IsUnnamedBitField)
                continue;

            BoundExpression left = MakeFieldAccess(syntax, target, field);
            BoundExpression right = MakeFieldAccess(syntax, source, field);
            Add(field.Type.Type is ArrayTypeSymbol array
                ? new BoundAssignmentExpression(null, left, CopyArray(array, right, SpecialMember.CopyAssignment, field.Type))
                : BindAssignment(syntax, left, right));
        }

        statements.Add(new BoundReturnStatement(null, target));
        return statements.ToImmutable();

        void Add(BoundExpression expression) => statements.Add(new BoundExpressionStatement(null, expression));
    }

    /// <summary>Gets a direct or virtual base of an object, even if a conversion to its class would be ambiguous or lack access</summary>
    private static BoundExpression GetBasePart(SyntaxNode? syntax, BoundExpression value, ClassSymbol @base, bool isVirtual)
    {
        // Only a direct base is certain to be meant if the class has more of the same type
        var derived = (ClassSymbol)value.Type.Type;
        while (isVirtual && derived.CountSubobjects(@base) > 1 && !derived.Bases.Any(item => item.IsVirtual && ReferenceEquals(item.Type, @base)))
        {
            derived = derived.Bases.First(item => item.Type.VirtualBases.Contains(@base)).Type;
            Convert(derived);
        }

        Convert(@base);
        return value;

        void Convert(ClassSymbol type)
            => value = new BoundConversion(syntax, ConversionKind.DerivedToBase, value, new QualifiedType(type, value.Type.Qualifiers), value.Category);
    }

    private BoundArrayCopy CopyArray(ArrayTypeSymbol array, BoundExpression source, SpecialMember kind, QualifiedType type)
    {
        FunctionSymbol? function = null;
        if (GetElementType(array) is ClassSymbol element)
        {
            if (source.Category == ValueCategory.XValue)
                kind = kind == SpecialMember.CopyConstructor ? SpecialMember.MoveConstructor : SpecialMember.MoveAssignment;
            function = FindSpecialMember(element, kind);
            if (function is not null)
                MarkUsed(function);
        }

        return new BoundArrayCopy(source, function?.IsTrivial == true ? null : function, type);
    }

    // Member initializers

    private static IEnumerable<(ClassSymbol Base, bool IsVirtual)> GetConstructedBases(ClassSymbol @class)
    {
        IEnumerable<ClassSymbol> virtualBases = @class.IsAbstract ? [] : @class.VirtualBases;
        return virtualBases.Select(static @base => (@base, true)).Concat(@class.Bases.Where(static @base => !@base.IsVirtual).Select(static @base => (@base.Type, false)));
    }

    private ImmutableArray<BoundMemberInitializer> BindConstructorInitializers(ConstructorInitializerSyntax? syntax, FunctionSymbol constructor)
    {
        ClassSymbol @class = constructor.ContainingClass!;
        var type = new QualifiedType(@class);
        var written = new Dictionary<Symbol, (MemberInitializerSyntax Syntax, int? Element)>();
        foreach (MemberInitializerSyntax initializer in syntax?.Initializers ?? [])
        {
            if (initializer.EllipsisToken is null)
                AddWritten(initializer, FindInitializedMember(initializer, @class), null);
            else
                ExpandPack(initializer, () => { AddWritten(initializer, FindInitializedMember(initializer, @class), _expansion!.Index); return initializer; }, out _);
        }

        if (written.TryGetValue(@class, out (MemberInitializerSyntax Syntax, int? Element) delegation))
        {
            MemberInitializerSyntax @delegate = delegation.Syntax;
            if (written.Count > 1)
                Report(@delegate, "A constructor that delegates to another one cannot initialize anything else.");
            BoundExpression? value = BuildInPlace(BindWritten(delegation, type), @class);
            if (value is BoundConstruction construction && ReferenceEquals(construction.Constructor, constructor))
                Report(@delegate, "The constructor delegates to itself.");
            return value is null ? [] : [new BoundMemberInitializer(@delegate, @class, value)];
        }

        SyntaxNode place = constructor.DeclaringSyntax ?? @class.DeclaringSyntax!;
        var initializers = ImmutableArray.CreateBuilder<BoundMemberInitializer>();
        foreach ((ClassSymbol @base, bool isVirtual) in GetConstructedBases(@class))
        {
            var baseType = new QualifiedType(@base);
            BoundExpression? value;
            if (written.TryGetValue(@base, out (MemberInitializerSyntax Syntax, int? Element) initializer))
                value = BuildInPlace(BindWritten(initializer, baseType), @base);
            else if (constructor.InheritedFrom is FunctionSymbol origin && ReferenceEquals(origin.ContainingClass, @base))
                value = ForwardParameters(place, constructor, origin);
            else
                value = DefaultInitialize(baseType, place);
            if (value is not null)
                initializers.Add(new BoundMemberInitializer(initializer.Syntax, @base, value) { IsVirtualBase = isVirtual });
        }

        AddFields(@class);
        return initializers.ToImmutable();

        void AddWritten(MemberInitializerSyntax initializer, Symbol? member, int? element)
        {
            // An empty pack names nothing
            if (member is null || (element is not null && _expansion!.Count == 0))
                return;

            if (!written.TryAdd(member, (initializer, element)))
                Report(initializer, $"'{member.Name}' is already initialized.");
            _data.References[initializer.Name] = member;
        }

        BoundExpression? BindWritten((MemberInitializerSyntax Syntax, int? Element) initializer, QualifiedType target)
        {
            PackExpansion? outer = _expansion;
            if (initializer.Element is int index)
                _expansion = new PackExpansion { Index = index };
            BoundExpression? value = BindInitializer(initializer.Syntax.Initializer, target, initializer.Syntax);
            _expansion = outer;
            return value;
        }

        // A function that returns an object writes all of it, which is too much for a part that others share space with
        BoundExpression? BuildInPlace(BoundExpression? value, ClassSymbol part)
            => value is null or BoundConstruction or BoundAggregate or BoundZeroInitialization or BoundErrorExpression || (part.VirtualBases.IsEmpty && (part.Layout!.NonVirtualSize == part.Layout.Size || part.IsEmpty))
                ? value
                : Construct(new QualifiedType(part), part, [ToGLValue(value)], value.Syntax);

        void AddFields(ClassSymbol owner)
        {
            // Only one member of a union gets a value
            FieldSymbol? active = !owner.IsUnion ? null : owner.Fields.FirstOrDefault(IsWritten) ?? owner.Fields.FirstOrDefault(static field => field.HasInitializer);
            foreach (FieldSymbol field in owner.Fields)
            {
                if (field.IsUnnamedBitField || (owner.IsUnion && !ReferenceEquals(field, active)))
                    continue;

                if (field.IsAnonymous)
                {
                    AddFields((ClassSymbol)field.Type.Type);
                    continue;
                }

                BoundExpression? value;
                if (written.TryGetValue(field, out (MemberInitializerSyntax Syntax, int? Element) initializer))
                {
                    value = BindWritten(initializer, field.Type);
                }
                else if (field.HasInitializer)
                {
                    value = UseMemberInitializer(field);
                }
                else
                {
                    if (field.Type.Type.IsReference || (field.Type.IsConst && field.Type.Type.IsScalar))
                        Report(place, $"The constructor has to initialize '{field.Name}'.");
                    value = field.Type.Type.IsReference ? null : DefaultInitialize(field.Type, place);
                }

                if (value is not null)
                    initializers.Add(new BoundMemberInitializer(initializer.Syntax, field, value));
            }
        }

        bool IsWritten(FieldSymbol field)
            => written.ContainsKey(field) || (field.IsAnonymous && ((ClassSymbol)field.Type.Type).Fields.Any(IsWritten));
    }

    /// <summary>Calls the constructor of a base class with what an inherited constructor was called with</summary>
    private BoundExpression ForwardParameters(SyntaxNode syntax, FunctionSymbol constructor, FunctionSymbol origin)
    {
        ImmutableArray<BoundExpression> arguments = [.. constructor.Parameters.Select(parameter =>
        {
            BoundExpression value = MakeVariableExpression(null, parameter);
            return parameter.Type.Type is ReferenceTypeSymbol reference && !reference.IsRValue ? value : ToXValue(value);
        })];
        ImmutableArray<ImplicitConversion> conversions = [.. arguments.Zip(origin.Parameters, (argument, parameter) => Classify(argument, parameter.Type))];
        return MakeConstruction(syntax, new QualifiedType(origin.ContainingClass!), origin, arguments, conversions);
    }

    private static BoundDefaultMemberInitializer UseMemberInitializer(FieldSymbol field)
        => field.Type.Type is ReferenceTypeSymbol reference
            ? new BoundDefaultMemberInitializer(null, field, reference.ReferredType, reference.IsRValue ? ValueCategory.XValue : ValueCategory.LValue)
            : new BoundDefaultMemberInitializer(null, field, field.Type, ValueCategory.PRValue);

    private Symbol? FindInitializedMember(MemberInitializerSyntax syntax, ClassSymbol @class)
    {
        if (syntax.Name is IdentifierNameSyntax identifier
            && @class.Scope.LookupLocal(identifier.IdentifierToken.Text).OfType<FieldSymbol>().FirstOrDefault() is FieldSymbol field)
        {
            return field;
        }

        TypeSymbol type = BindTypeName(syntax.Name).Type;
        if (type.IsError)
            return null;
        if (ReferenceEquals(type, @class) || @class.Bases.Any(@base => ReferenceEquals(@base.Type, type)) || @class.VirtualBases.Contains(type))
        {
            if (@class.VirtualBases.Contains(type) && @class.Bases.Any(@base => !@base.IsVirtual && ReferenceEquals(@base.Type, type)))
                Report(syntax, $"'{type}' is both a direct base and an indirect virtual base of '{@class}'.");
            return type;
        }

        Report(syntax, $"'{type}' is neither a member nor a direct or virtual base of '{@class}'.");
        return null;
    }
}
