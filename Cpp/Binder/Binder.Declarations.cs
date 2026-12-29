using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;

namespace Cnidaria.Cpp;

internal sealed partial class Binder
{
    private struct SpecifierInfo
    {
        public QualifiedType Type;
        public bool HasType;

        /// <summary>The class or enumeration the specifiers define or declare</summary>
        public TypeSymbol? DeclaredType;
        public StorageClass StorageClass;
        public bool IsTypedef;
        public bool IsFriend;
        public bool IsThreadLocal;
        public bool IsInline;
        public bool IsConstexpr;
        public bool IsConsteval;
        public bool IsVirtual;
        public bool IsExplicit;
        public bool IsMutable;
        public bool IsNoReturn;
        public bool HasNoUniqueAddress;
        public int Alignment;
    }

    private sealed class DeclaratorInfo
    {
        public QualifiedType Type;
        public NameSyntax? Name;

        /// <summary>What the qualifier of the name stands for</summary>
        public Symbol? Qualifier;
        public FunctionKind FunctionKind;
        public ImmutableArray<ParameterSymbol> Parameters = [];
        public Scope? ParameterScope;
        public bool HasErrors;
    }

    // Declarations of namespaces

    private void BindNamespaceMember(DeclarationSyntax syntax)
    {
        switch (syntax)
        {
            case EmptyDeclarationSyntax or SkippedDeclarationSyntax:
                break;

            case AttributedDeclarationSyntax attributed:
                BindNamespaceMember(attributed.Declaration);
                break;

            case ExtensionDeclarationSyntax extension:
                BindNamespaceMember(extension.Declaration);
                break;

            case SimpleDeclarationSyntax declaration:
                _variables.AddRange(BindSimpleDeclaration(declaration));
                break;

            case FunctionDefinitionSyntax definition:
                BindFunctionDefinition(definition);
                break;

            case NamespaceDefinitionSyntax definition:
                BindNamespaceDefinition(definition);
                break;

            case LinkageDeclarationSyntax linkage:
                BindLinkageDeclaration(linkage);
                break;

            default:
                BindCommonDeclaration(syntax);
                break;
        }
    }

    /// <summary>Binds the declarations that mean the same in namespaces, classes and blocks</summary>
    private void BindCommonDeclaration(DeclarationSyntax syntax)
    {
        switch (syntax)
        {
            case AliasDeclarationSyntax alias:
                QualifiedType type = BindTypeId(alias.Type);
                DeclareAlias(alias, alias.IdentifierToken.Text, type);
                break;

            case UsingDeclarationSyntax declaration:
                foreach (UsingDeclaratorSyntax declarator in declaration.Declarators)
                {
                    if (declarator.EllipsisToken is null)
                        BindUsingDeclarator(declarator);
                    else
                        ExpandPack(declarator, () => { BindUsingDeclarator(declarator); return declarator; }, out _);
                }

                break;

            case UsingDirectiveSyntax directive:
                if (BindNamespaceName(directive.Name) is NamespaceSymbol used)
                    _scope.AddUsingDirective(used);
                break;

            case UsingEnumDeclarationSyntax declaration:
                if (BindTypeName(declaration.Name, IsTypeName).Type is EnumSymbol enumeration)
                {
                    foreach (EnumConstantSymbol constant in enumeration.Constants)
                        _scope.Declare(constant);
                }

                break;

            case NamespaceAliasSyntax alias:
                if (BindNamespaceName(alias.Name) is NamespaceSymbol target)
                    Declare(alias, new NamespaceAliasSymbol(alias.IdentifierToken.Text, target));
                break;

            case StaticAssertDeclarationSyntax assertion:
                BindStaticAssert(assertion);
                break;

            case TemplateDeclarationSyntax template:
                DeclareTemplate(template);
                break;

            case ConceptDefinitionSyntax concept:
                Report(concept, "A concept has to be a template.");
                _scope.Declare(new ErrorSymbol(concept.IdentifierToken.Text));
                break;

            case ExplicitInstantiationSyntax instantiation:
                BindExplicitInstantiation(instantiation);
                break;

            case AsmDeclarationSyntax:
                ReportUnsupported(syntax, "Assembly statements outside of functions are");
                break;

            case GlobalModuleFragmentSyntax or ModuleDeclarationSyntax or PrivateModuleFragmentSyntax or ImportDeclarationSyntax or ExportDeclarationSyntax:
                ReportUnsupported(syntax, "Modules are");
                break;

            case SkippedDeclarationSyntax or EmptyDeclarationSyntax:
                break;

            default:
                Report(syntax, "This declaration is not allowed here.");
                break;
        }
    }

    private void BindNamespaceDefinition(NamespaceDefinitionSyntax syntax)
    {
        State state = SaveState();
        if (syntax.NameParts.IsEmpty)
        {
            _scope = OpenNamespace(syntax, string.Empty, isInline: syntax.InlineKeyword is not null);
        }
        else
        {
            foreach (NamespaceNamePartSyntax part in syntax.NameParts)
                _scope = OpenNamespace(part, part.IdentifierToken.Text, isInline: part.InlineKeyword is not null || (syntax.InlineKeyword is not null && syntax.NameParts.Length == 1));
        }

        _data.Declarations[syntax] = _scope.Owner!;
        _data.Scopes[syntax] = _scope;
        foreach (DeclarationSyntax member in syntax.Members)
            BindNamespaceMember(member);
        RestoreState(state);
    }

    private Scope OpenNamespace(SyntaxNode syntax, string name, bool isInline)
    {
        ImmutableArray<Symbol> existing = _scope.LookupLocal(name);
        if (existing is [NamespaceSymbol known])
            return known.Scope;
        if (existing is [NamespaceAliasSymbol alias])
            return alias.Target.Scope;
        if (!existing.IsEmpty)
            Report(syntax, $"'{name}' is already declared as something else.");

        var parent = (NamespaceSymbol)_scope.Owner!;
        var created = new NamespaceSymbol(name, parent, isInline) { DeclaringSyntax = syntax };
        _scope.Declare(created);

        // The namespace around it sees the names of an unnamed or inline one
        if (created.IsUnnamed || isInline)
            _scope.AddUsingDirective(created);
        return created.Scope;
    }

    private void BindLinkageDeclaration(LinkageDeclarationSyntax syntax)
    {
        LanguageLinkage previous = _linkage;
        switch (syntax.LanguageToken.Value as string)
        {
            case "C":
                _linkage = LanguageLinkage.C;
                break;
            case "C++":
                _linkage = LanguageLinkage.Cpp;
                break;
            default:
                Report(syntax, "Expected \"C\" or \"C++\".");
                break;
        }

        foreach (DeclarationSyntax member in syntax.Members)
            BindNamespaceMember(member);
        _linkage = previous;
    }

    private void BindUsingDeclarator(UsingDeclaratorSyntax syntax)
    {
        if (syntax.Name is not QualifiedNameSyntax qualified)
        {
            Report(syntax, "Expected a qualified name.");
            return;
        }

        NameResult result = LookupName(qualified);
        if (result.HasErrors)
            return;

        if (_class is not null && result.Qualifier is ClassSymbol @base && qualified.Right is IdentifierNameSyntax constructor
            && (constructor.IdentifierToken.Text == @base.Name || (GetLastName(qualified.Left) is string last && constructor.IdentifierToken.Text == last)))
        {
            InheritConstructors(syntax, _class, @base);
            return;
        }

        if (result.Symbols.IsEmpty)
        {
            ReportUnknownName(syntax, result);
            return;
        }

        ImmutableArray<Symbol> existing = _scope.LookupLocal(result.Name);
        foreach (Symbol symbol in result.Symbols)
        {
            if (existing.Contains(symbol))
                continue;

            CheckAccess(syntax, symbol, result.NamingClass);
            if (existing.Any(other => IsConflict(other, symbol)))
            {
                Report(syntax, $"'{symbol}' conflicts with a declaration in this scope.");
                continue;
            }

            _scope.Declare(result.Name, symbol);
            if (_class is ClassContext context)
                context.Symbol.UsingAccessibility[symbol] = context.Accessibility;
        }

        _data.References[syntax.Name] = result.Symbols[0];
    }

    private static string? GetLastName(NameSyntax? name) => name switch
    {
        IdentifierNameSyntax identifier => identifier.IdentifierToken.Text,
        TemplateNameSyntax template => GetLastName(template.Name),
        QualifiedNameSyntax qualified => GetLastName(qualified.Right),
        _ => null,
    };

    private void BindStaticAssert(StaticAssertDeclarationSyntax syntax)
    {
        BoundExpression condition = BindConstantCondition(syntax.Condition);
        if (condition.HasErrors)
            return;

        if (condition.ConstantValue is not ConstantValue value)
            Report(syntax.Condition, "Expected a constant expression.");
        else if (value.IsZero)
            Report(syntax, syntax.Message is StringLiteralExpressionSyntax message ? $"Static assertion failed: {GetStringValue(message.LiteralTokens)}" : "Static assertion failed.");
    }

    private void DeclareAlias(SyntaxNode syntax, string name, QualifiedType type)
    {
        if (name.Length == 0)
            return;

        ImmutableArray<Symbol> existing = _scope.LookupLocal(name);
        if (existing.Any(symbol => IsTypeName(symbol) && GetNamedType(symbol) == type))
        {
            _data.Declarations[syntax] = existing.First(symbol => IsTypeName(symbol) && GetNamedType(symbol) == type);
            return;
        }

        Declare(syntax, new TypeAliasSymbol(name, type));
    }

    /// <summary>Adds a symbol to the current scope unless its name is taken</summary>
    private void Declare(SyntaxNode syntax, Symbol symbol, Scope? scope = null)
    {
        scope ??= _scope.Declaring;
        symbol.DeclaringSyntax ??= syntax;
        symbol.ContainingSymbol ??= scope.Owner ?? _function?.Function;
        if (_class is ClassContext context && ReferenceEquals(scope, context.Symbol.Scope))
            symbol.Accessibility = context.Accessibility;

        _data.Declarations[syntax] = symbol;
        if (symbol.Name.Length == 0)
            return;

        ImmutableArray<Symbol> existing = scope.LookupLocal(symbol.Name);
        if (existing.Any(other => IsConflict(other, symbol)))
            Report(syntax, $"'{symbol.Name}' is already declared in this scope.");
        else if (scope.Kind == ScopeKind.Block && !scope.IsHead && scope.Parent is Scope parent && (parent.IsHead || parent.Kind == ScopeKind.Parameters)
            && parent.LookupLocal(symbol.Name).Any(other => IsConflict(other, symbol)))
        {
            Report(syntax, parent.IsHead ? $"'{symbol.Name}' is already declared in front of this block." : $"'{symbol.Name}' is already declared as a parameter.");
        }
        else
            scope.Declare(symbol);
    }

    // A class or enumeration can share its name with a variable or function, and functions with each other
    private static bool IsConflict(Symbol first, Symbol second) => (first, second) switch
    {
        (FunctionSymbol, FunctionSymbol) => false,
        (ErrorSymbol, _) or (_, ErrorSymbol) => false,
        (ClassSymbol or EnumSymbol, not (TypeSymbol or TypeAliasSymbol or NamespaceSymbol or NamespaceAliasSymbol)) => false,
        (not (TypeSymbol or TypeAliasSymbol or NamespaceSymbol or NamespaceAliasSymbol), ClassSymbol or EnumSymbol) => false,
        _ => true,
    };

    // Simple declarations

    /// <summary>Binds a declaration in a namespace or block and gives the variables it defines</summary>
    private ImmutableArray<BoundVariableDeclaration> BindSimpleDeclaration(SimpleDeclarationSyntax syntax)
    {
        if (IsDeductionGuide(syntax))
        {
            DeclareDeductionGuide(new TemplateDefinition([], null, syntax, _scope), syntax.Declarators[0]);
            return [];
        }

        if (syntax.Declarators is [InitDeclaratorSyntax single] && TryDeclareAbbreviatedTemplate(syntax, single))
            return [];

        SpecifierInfo specifiers = BindSpecifiers(syntax.Specifiers, isAlone: syntax.Declarators.IsEmpty);
        CheckOutsideClass(syntax, specifiers);
        if (syntax.Declarators.IsEmpty)
        {
            if (specifiers.DeclaredType is null)
            {
                if (!specifiers.Type.Type.IsError)
                    Report(syntax, "The declaration declares nothing.");
            }
            else if (specifiers.DeclaredType is ClassSymbol @class && @class.Name.Length == 0 && @class.IsUnion)
            {
                ReportUnsupported(syntax, "Anonymous unions outside of classes are");
            }

            return [];
        }

        var variables = ImmutableArray.CreateBuilder<BoundVariableDeclaration>();
        foreach (InitDeclaratorSyntax declarator in syntax.Declarators)
        {
            if (FindBinding(declarator.Declarator) is StructuredBindingDeclaratorSyntax binding)
                variables.AddRange(BindStructuredBinding(declarator, binding, specifiers));
            else if (BindInitDeclarator(declarator, specifiers) is BoundVariableDeclaration variable)
                variables.Add(variable);
        }

        return variables.ToImmutable();
    }

    private void CheckOutsideClass(SyntaxNode syntax, in SpecifierInfo specifiers)
    {
        string? name = specifiers switch
        {
            _ when specifiers.IsFriend => "friend",
            _ when specifiers.IsVirtual => "virtual",
            _ when specifiers.IsExplicit => "explicit",
            _ when specifiers.IsMutable => "mutable",
            _ => null,
        };
        if (name is not null)
            Report(syntax, $"'{name}' is only allowed inside of a class.");
    }

    private BoundVariableDeclaration? BindInitDeclarator(InitDeclaratorSyntax syntax, in SpecifierInfo specifiers)
    {
        DeclaratorInfo info = BindDeclarator(syntax.Declarator, specifiers);
        if (info.HasErrors)
        {
            DeclareError(info.Name);
            return null;
        }

        if (specifiers.IsTypedef)
        {
            DeclareTypedef(syntax, specifiers, info);
            return null;
        }

        if (info.Type.Type.IsFunction)
        {
            DeclareFunction(syntax, specifiers, info, isDefinition: false);
            if (syntax.Initializer is not null)
                Report(syntax.Initializer, "A function cannot have an initializer.");
            return null;
        }

        return BindVariable(syntax, specifiers, info);
    }

    // Uses of a name whose declaration failed say nothing new
    private void DeclareError(NameSyntax? name)
    {
        if (name is IdentifierNameSyntax identifier && _scope.LookupLocal(identifier.IdentifierToken.Text).IsEmpty)
            _scope.Declare(new ErrorSymbol(identifier.IdentifierToken.Text));
    }

    private void DeclareTypedef(InitDeclaratorSyntax syntax, in SpecifierInfo specifiers, DeclaratorInfo info)
    {
        if (info.Name is not IdentifierNameSyntax identifier)
        {
            Report(syntax, "A typedef needs a plain name.");
            return;
        }

        // An unnamed class or enumeration takes the first name a typedef gives it
        string name = identifier.IdentifierToken.Text;
        if (specifiers.DeclaredType is ClassSymbol or EnumSymbol && specifiers.DeclaredType.Name.Length == 0 && ReferenceEquals(info.Type.Type, specifiers.DeclaredType))
            specifiers.DeclaredType.Name = name;
        DeclareAlias(syntax, name, info.Type);
    }

    // Specifiers

    private SpecifierInfo BindSpecifiers(ImmutableArray<SpecifierSyntax> syntax, bool isAlone = false)
    {
        var info = new SpecifierInfo { Type = TypeCatalog.Error };
        var qualifiers = TypeQualifiers.None;
        BuiltinTypeKind? builtin = null;
        int longCount = 0;
        bool isShort = false, isSigned = false, isUnsigned = false, hasError = false;
        QualifiedType? type = null;

        foreach (SpecifierSyntax specifier in syntax)
        {
            switch (specifier)
            {
                case KeywordSpecifierSyntax keyword:
                    switch (keyword.Keyword.Kind)
                    {
                        case SyntaxKind.TypedefKeyword: info.IsTypedef = true; break;
                        case SyntaxKind.StaticKeyword: info.StorageClass = StorageClass.Static; break;
                        case SyntaxKind.ExternKeyword: info.StorageClass = StorageClass.Extern; break;
                        case SyntaxKind.ThreadLocalKeyword: info.IsThreadLocal = true; break;
                        case SyntaxKind.InlineKeyword: info.IsInline = true; break;
                        case SyntaxKind.ConstexprKeyword: info.IsConstexpr = true; break;
                        case SyntaxKind.ConstevalKeyword: info.IsConsteval = true; break;
                        case SyntaxKind.FriendKeyword: info.IsFriend = true; break;
                        case SyntaxKind.VirtualKeyword: info.IsVirtual = true; break;
                        case SyntaxKind.MutableKeyword: info.IsMutable = true; break;
                        case SyntaxKind.ConstinitKeyword or SyntaxKind.RegisterKeyword or SyntaxKind.RestrictKeyword or SyntaxKind.ExtensionKeyword: break;
                        case SyntaxKind.ConstKeyword: qualifiers |= TypeQualifiers.Const; break;
                        case SyntaxKind.VolatileKeyword: qualifiers |= TypeQualifiers.Volatile; break;
                        case SyntaxKind.ShortKeyword: hasError |= isShort; isShort = true; break;
                        case SyntaxKind.LongKeyword: longCount++; break;
                        case SyntaxKind.SignedKeyword: isSigned = true; break;
                        case SyntaxKind.UnsignedKeyword: isUnsigned = true; break;
                        case SyntaxKind.AutoKeyword: SetType(BindPlaceholder(keyword)); break;

                        default:
                            if (GetBuiltinTypeKind(keyword.Keyword.Kind) is BuiltinTypeKind kind)
                            {
                                hasError |= builtin is not null;
                                builtin = kind;
                                break;
                            }

                            ReportUnsupported(keyword, $"'{keyword.Keyword.Text}' is");
                            SetType(TypeCatalog.Error);
                            break;
                    }

                    break;

                case ExplicitSpecifierSyntax @explicit:
                    info.IsExplicit = @explicit.Condition is null || BindConstantCondition(@explicit.Condition).ConstantValue?.IsZero == false;
                    break;

                case AttributeSpecifierSyntax attribute:
                    BindAttribute(attribute, ref info);
                    break;

                case NamedTypeSpecifierSyntax named:
                    SetType(BindTypeName(named.Name));
                    break;

                case DecltypeSpecifierSyntax decltype:
                    SetType(BindDecltype(decltype));
                    break;

                case TypeOperatorSpecifierSyntax @operator:
                    SetType(BindTypeOperator(@operator));
                    break;

                case ElaboratedTypeSpecifierSyntax elaborated:
                    info.DeclaredType = BindElaboratedType(elaborated, isAlone, info.IsFriend);
                    SetType(new QualifiedType(info.DeclaredType ?? ErrorTypeSymbol.Instance));
                    break;

                case ClassSpecifierSyntax @class:
                    info.DeclaredType = BindClass(@class);
                    SetType(new QualifiedType(info.DeclaredType ?? ErrorTypeSymbol.Instance));
                    break;

                case EnumSpecifierSyntax enumeration:
                    info.DeclaredType = BindEnum(enumeration);
                    SetType(new QualifiedType(info.DeclaredType ?? ErrorTypeSymbol.Instance));
                    break;

                case ConstrainedAutoSpecifierSyntax constrained:
                    SetType(BindPlaceholder(constrained));
                    break;

                default:
                    throw new InvalidOperationException($"Unknown specifier '{specifier.GetType().Name}'.");
            }
        }

        bool hasModifiers = isShort || longCount != 0 || isSigned || isUnsigned;
        if (builtin is not null || hasModifiers)
        {
            hasError |= type is not null;
            BuiltinTypeKind? combined = CombineBuiltinType(builtin, longCount, isShort, isSigned, isUnsigned);
            hasError |= combined is null;
            type = TypeCatalog.Builtin(combined ?? BuiltinTypeKind.Int);
        }

        if (hasError)
        {
            Report(syntax[0], "These type specifiers do not go together.");
            type = TypeCatalog.Error;
        }

        info.HasType = type is not null;
        info.Type = type is QualifiedType known ? _types.Qualify(known, qualifiers) : TypeCatalog.Error;
        return info;

        void SetType(QualifiedType value)
        {
            hasError |= type is not null;
            type = value;
        }
    }

    // 'auto' in a parameter stands for a template parameter
    private QualifiedType BindPlaceholder(SpecifierSyntax syntax)
        => FindPlaceholder(syntax) is Symbol symbol
            ? GetNamedType(symbol)
            : new QualifiedType((syntax as ConstrainedAutoSpecifierSyntax)?.Placeholder is DecltypeSpecifierSyntax ? PlaceholderTypeSymbol.DecltypeAuto : PlaceholderTypeSymbol.Auto);

    private static BuiltinTypeKind? GetBuiltinTypeKind(SyntaxKind kind) => kind switch
    {
        SyntaxKind.VoidKeyword => BuiltinTypeKind.Void,
        SyntaxKind.BoolKeyword => BuiltinTypeKind.Bool,
        SyntaxKind.CharKeyword => BuiltinTypeKind.Char,
        SyntaxKind.Char8Keyword => BuiltinTypeKind.Char8,
        SyntaxKind.Char16Keyword => BuiltinTypeKind.Char16,
        SyntaxKind.Char32Keyword => BuiltinTypeKind.Char32,
        SyntaxKind.WcharKeyword => BuiltinTypeKind.WideChar,
        SyntaxKind.IntKeyword => BuiltinTypeKind.Int,
        SyntaxKind.Int128Keyword => BuiltinTypeKind.Int128,
        SyntaxKind.FloatKeyword => BuiltinTypeKind.Float,
        SyntaxKind.DoubleKeyword => BuiltinTypeKind.Double,
        _ => null,
    };

    private static BuiltinTypeKind? CombineBuiltinType(BuiltinTypeKind? type, int longCount, bool isShort, bool isSigned, bool isUnsigned)
        => (type ?? BuiltinTypeKind.Int, longCount, isShort, isSigned, isUnsigned) switch
        {
            (_, _, _, true, true) => null,
            (BuiltinTypeKind.Int, 0, false, _, false) => BuiltinTypeKind.Int,
            (BuiltinTypeKind.Int, 0, false, _, true) => BuiltinTypeKind.UnsignedInt,
            (BuiltinTypeKind.Int, 0, true, _, false) => BuiltinTypeKind.Short,
            (BuiltinTypeKind.Int, 0, true, _, true) => BuiltinTypeKind.UnsignedShort,
            (BuiltinTypeKind.Int, 1, false, _, false) => BuiltinTypeKind.Long,
            (BuiltinTypeKind.Int, 1, false, _, true) => BuiltinTypeKind.UnsignedLong,
            (BuiltinTypeKind.Int, 2, false, _, false) => BuiltinTypeKind.LongLong,
            (BuiltinTypeKind.Int, 2, false, _, true) => BuiltinTypeKind.UnsignedLongLong,
            (BuiltinTypeKind.Int128, 0, false, _, false) => BuiltinTypeKind.Int128,
            (BuiltinTypeKind.Int128, 0, false, _, true) => BuiltinTypeKind.UnsignedInt128,
            (BuiltinTypeKind.Char, 0, false, true, false) => BuiltinTypeKind.SignedChar,
            (BuiltinTypeKind.Char, 0, false, false, true) => BuiltinTypeKind.UnsignedChar,
            (BuiltinTypeKind.Double, 1, false, false, false) => BuiltinTypeKind.LongDouble,
            (BuiltinTypeKind plain, 0, false, false, false) => plain,
            _ => null,
        };

    private void BindAttribute(AttributeSpecifierSyntax syntax, ref SpecifierInfo info)
    {
        switch (syntax)
        {
            case AlignasSpecifierSyntax alignas:
                info.Alignment = Math.Max(info.Alignment, BindAlignment(alignas));
                break;

            case AttributeListSyntax list:
                BindAttributes(list.Attributes, ref info);
                break;

            case VendorAttributeSyntax vendor:
                BindAttributes(vendor.Attributes, ref info);
                break;
        }
    }

    private void BindAttributes(ImmutableArray<AttributeSyntax> attributes, ref SpecifierInfo info)
    {
        foreach (AttributeSyntax attribute in attributes)
        {
            switch (attribute.NameToken.Text.Trim('_'))
            {
                case "noreturn":
                    info.IsNoReturn = true;
                    break;

                case "no_unique_address":
                    info.HasNoUniqueAddress = true;
                    break;

                case "aligned" or "align":
                    ulong[] values = [.. attribute.ArgumentTokens.Where(static token => token.Kind == SyntaxKind.IntegerLiteralToken).Select(static token => (ulong)token.Value!)];
                    if (values is [ulong value] && value is > 0 and <= 1 << 16 && ulong.IsPow2(value))
                        info.Alignment = Math.Max(info.Alignment, (int)value);
                    else
                        Report(attribute, "Expected an alignment that is a power of two.");
                    break;

                // Ignoring these would change the meaning of the program
                case "packed" or "vector_size" or "mode" or "constructor" or "destructor":
                    ReportUnsupported(attribute, $"The attribute '{attribute.NameToken.Text}' is");
                    break;
            }
        }
    }

    private void BindAttributes(ImmutableArray<AttributeSpecifierSyntax> attributes, ref SpecifierInfo info)
    {
        foreach (AttributeSpecifierSyntax attribute in attributes)
            BindAttribute(attribute, ref info);
    }

    private int BindAlignment(AlignasSpecifierSyntax syntax)
    {
        if (TryBindTypeOperand(syntax.Operand) is QualifiedType type)
            return _facts.AlignOf(type.Type);

        if (BindIntegerConstant(syntax.Operand) is not Int128 value)
            return 0;
        if (value == 0 || (value > 0 && value <= 1 << 16 && Int128.IsPow2(value)))
            return (int)value;

        Report(syntax, "Expected an alignment that is a power of two.");
        return 0;
    }

    private QualifiedType BindDecltype(DecltypeSpecifierSyntax syntax)
    {
        if (syntax.Expression is null)
            return new QualifiedType(PlaceholderTypeSymbol.DecltypeAuto);

        if (_isPattern)
        {
            QualifiedType known = Try(() => BindDecltypeOperand(syntax.Expression), out bool hasErrors);
            return hasErrors || known.Type.IsError ? new QualifiedType(GetDependentMember(null, "decltype")) : known;
        }

        return BindDecltypeOperand(syntax.Expression);
    }

    private QualifiedType BindDecltypeOperand(ExpressionSyntax syntax)
    {
        bool wasUnevaluated = _isUnevaluated;
        _isUnevaluated = true;
        BoundExpression expression = ResolveGroup(BindExpression(syntax));
        _isUnevaluated = wasUnevaluated;
        return GetDeclaredType(syntax, expression);
    }

    /// <summary>Gets the type decltype gives: that of the declaration for a plain name, and one with a reference for other glvalues</summary>
    private QualifiedType GetDeclaredType(ExpressionSyntax syntax, BoundExpression expression)
    {
        if (syntax is IdentifierNameSyntax identifier && NameLookup.Lookup(_scope, identifier.IdentifierToken.Text) is [StructuredBindingSymbol binding])
            return binding.Type;

        if (syntax is NameSyntax or MemberAccessExpressionSyntax)
        {
            switch (expression)
            {
                case BoundSymbolExpression name: return name.Symbol.Type;
                case BoundFieldAccess access: return access.Field.Type;
            }
        }

        return GetReferenceType(expression);
    }

    private QualifiedType GetReferenceType(BoundExpression expression) => expression.Category switch
    {
        ValueCategory.LValue => _types.ReferenceTo(expression.Type, isRValue: false),
        ValueCategory.XValue => _types.ReferenceTo(expression.Type, isRValue: true),
        _ => expression.Type,
    };

    private QualifiedType BindTypeOperator(TypeOperatorSpecifierSyntax syntax)
    {
        if (syntax.Keyword.Kind == SyntaxKind.TypeofKeyword)
        {
            if (TryBindTypeOperand(syntax.Operand) is QualifiedType type)
                return type;

            bool wasUnevaluated = _isUnevaluated;
            _isUnevaluated = true;
            BoundExpression operand = ResolveGroup(BindExpression(syntax.Operand));
            _isUnevaluated = wasUnevaluated;
            return operand.Type;
        }

        if (TryBindTypeOperand(syntax.Operand) is not QualifiedType operandType)
        {
            Report(syntax, "Expected a type.");
            return TypeCatalog.Error;
        }

        if (operandType.Type.IsError)
            return operandType;
        if (operandType.Type.IsDependent)
            return new QualifiedType(GetDependentMember(null, syntax.Keyword.Text));

        QualifiedType referred = (operandType.Type as ReferenceTypeSymbol)?.ReferredType ?? operandType;
        bool isReferable = !operandType.Type.IsVoid && (operandType.Type is not FunctionTypeSymbol function || (function.Qualifiers == TypeQualifiers.None && function.ReferenceQualifier == ReferenceQualifier.None));
        switch (syntax.Keyword.Text)
        {
            case "__add_lvalue_reference": return isReferable ? _types.ReferenceTo(operandType, isRValue: false) : operandType;
            case "__add_rvalue_reference": return isReferable ? _types.ReferenceTo(operandType, isRValue: true) : operandType;
            case "__add_pointer": return isReferable || operandType.Type.IsVoid ? _types.PointerTo(referred) : operandType;
            case "__decay": return _types.Unqualify(_types.Decay(referred));
            case "__remove_cv": return _types.Unqualify(operandType);
            case "__remove_cvref": return _types.Unqualify(referred);
            case "__remove_reference": return referred;
            case "__remove_pointer": return (operandType.Type as PointerTypeSymbol)?.PointeeType ?? operandType;
            case "__remove_extent": return (operandType.Type as ArrayTypeSymbol)?.ElementType ?? operandType;

            case "__remove_all_extents":
                while (operandType.Type is ArrayTypeSymbol array)
                    operandType = array.ElementType;
                return operandType;

            case "__underlying_type" when operandType.Type is EnumSymbol enumeration:
                return new QualifiedType(enumeration.UnderlyingType);

            case "__underlying_type":
                Report(syntax, $"'{operandType}' is not an enumeration.");
                return TypeCatalog.Error;

            default:
                ReportUnsupported(syntax, $"'{syntax.Keyword.Text}' is");
                return TypeCatalog.Error;
        }
    }

    /// <summary>Binds an operand that can be a type or an expression, and gives null for an expression</summary>
    private QualifiedType? TryBindTypeOperand(ExpressionSyntax syntax) => syntax switch
    {
        TypeIdSyntax type => BindTypeId(type),
        NameSyntax name => TryBindTypeName(name),
        ParenthesizedExpressionSyntax parenthesized => TryBindTypeOperand(parenthesized.Expression),
        _ => null,
    };

    private QualifiedType BindTypeId(TypeIdSyntax syntax)
    {
        SpecifierInfo specifiers = BindSpecifiers(syntax.Specifiers);
        QualifiedType type = BindDeclarator(syntax.Declarator, specifiers).Type;
        _data.Types[syntax] = type;
        return type;
    }

    // Enumerations and class names

    private TypeSymbol? BindElaboratedType(ElaboratedTypeSpecifierSyntax syntax, bool isAlone, bool isFriend)
    {
        bool isEnum = syntax.Keyword.Kind == SyntaxKind.EnumKeyword;
        TypeSymbol? type;
        if (syntax.Name is IdentifierNameSyntax identifier)
        {
            string name = identifier.IdentifierToken.Text;
            Symbol? existing = isAlone && !isFriend
                ? _scope.Declaring.LookupLocal(name).FirstOrDefault(IsTypeName)
                : NameLookup.Lookup(_scope, name, IsTypeName).FirstOrDefault();
            if (existing is ErrorSymbol)
                return null;

            if (existing is not null)
            {
                type = GetNamedType(existing).Type;
            }
            else if (isEnum)
            {
                Report(syntax, $"'{name}' has not been declared.");
                return null;
            }
            else
            {
                // A class first named inside another declaration belongs to the innermost namespace or block
                Scope scope = _scope.Declaring;
                while (!(isAlone && !isFriend) && (scope.Kind is ScopeKind.Class or ScopeKind.Parameters or ScopeKind.Template || (isFriend && scope.Kind != ScopeKind.Namespace)))
                    scope = scope.Parent!;

                var created = new ClassSymbol(name, GetClassKind(syntax.Keyword.Kind), scope.Owner ?? _function!.Function, scope);
                Declare(syntax, created, scope);
                return created;
            }
        }
        else
        {
            type = BindTypeName(syntax.Name, IsTypeName).Type;
        }

        if (type.IsError)
            return null;

        bool isMatch = type switch
        {
            EnumSymbol => isEnum,
            ClassSymbol @class => !isEnum && @class.IsUnion == (syntax.Keyword.Kind == SyntaxKind.UnionKeyword),
            _ => false,
        };
        if (!isMatch)
        {
            Report(syntax, $"'{type}' is not {(isEnum ? "an enumeration" : $"a {syntax.Keyword.Text}")}.");
            return null;
        }

        _data.References[syntax.Name] = type;
        return type;
    }

    private static ClassKind GetClassKind(SyntaxKind keyword) => keyword switch
    {
        SyntaxKind.UnionKeyword => ClassKind.Union,
        SyntaxKind.StructKeyword => ClassKind.Struct,
        _ => ClassKind.Class,
    };

    private EnumSymbol? BindEnum(EnumSpecifierSyntax syntax)
    {
        (Scope scope, string name)? target = GetTypeTarget(syntax, syntax.Name);
        if (target is not (Scope scope, string name))
            return null;

        QualifiedType? underlying = null;
        if (syntax.UnderlyingType is not null)
        {
            underlying = BindTypeId(syntax.UnderlyingType);
            if (!underlying.Value.Type.IsInteger)
            {
                if (!underlying.Value.Type.IsError)
                    Report(syntax.UnderlyingType, "The underlying type of an enumeration has to be an integer type.");
                underlying = TypeCatalog.Int;
            }
        }

        bool isScoped = syntax.ClassKeyword is not null;
        Symbol? existing = name.Length == 0 ? null : scope.LookupLocal(name).FirstOrDefault(IsTypeName);
        if (existing is not EnumSymbol enumeration || (syntax.OpenBraceToken is not null && enumeration.IsDefined))
        {
            enumeration = new EnumSymbol(name, isScoped, scope.Owner ?? _function!.Function, scope);
            Declare(syntax, enumeration, scope);
        }
        else if (enumeration.IsScoped != isScoped || (underlying is not null && !ReferenceEquals(underlying.Value.Type, enumeration.UnderlyingType)))
        {
            Report(syntax, $"'{name}' was declared with another underlying type.");
        }

        _data.Declarations[syntax] = enumeration;
        if (underlying is not null || isScoped)
        {
            enumeration.UnderlyingType = underlying?.Type ?? TypeCatalog.Int.Type;
            enumeration.HasFixedUnderlyingType = true;
        }

        if (syntax.OpenBraceToken is null)
        {
            if (!enumeration.HasFixedUnderlyingType)
                Report(syntax, "An enumeration declared without its enumerators needs an underlying type.");
            return enumeration;
        }

        BindEnumerators(syntax, enumeration, scope);
        return enumeration;
    }

    private void BindEnumerators(EnumSpecifierSyntax syntax, EnumSymbol enumeration, Scope scope)
    {
        State state = SaveState();
        _scope = enumeration.Scope;
        _data.Scopes[syntax] = _scope;

        // Until the closing brace an enumerator has the type of its value
        var values = new List<(EnumeratorSyntax Syntax, Int128 Value)>();
        TypeSymbol type = enumeration.HasFixedUnderlyingType ? enumeration.UnderlyingType : TypeCatalog.Int.Type;
        Int128 next = 0;
        foreach (EnumeratorSyntax enumerator in syntax.Enumerators)
        {
            if (enumerator.Value is not null)
            {
                BoundExpression value = EvaluateConstant(BindConstantOperand(enumerator.Value));
                if (enumeration.HasFixedUnderlyingType && !value.HasErrors)
                    value = ConvertNarrowing(value, new QualifiedType(enumeration.UnderlyingType), enumerator.Value);

                if (value.ConstantValue is ConstantValue constant && !constant.IsFloating && value.Type.Type.IsIntegerOrUnscopedEnum)
                {
                    next = constant.Integer;
                    type = value.Type.Type;
                }
                else if (!value.HasErrors)
                {
                    Report(enumerator.Value, "Expected a constant integer.");
                }
            }
            else if (values.Count != 0 && !_facts.CanRepresent(type, next))
            {
                TypeSymbol? wider = enumeration.HasFixedUnderlyingType ? null : FindIntegerType(BuiltinTypeKind.Int, next, next);
                if (wider is null)
                    Report(enumerator, "The value does not fit into the enumeration.");
                type = wider ?? type;
            }

            values.Add((enumerator, next));
            Symbol temporary = new EnumConstantSymbol(enumerator.IdentifierToken.Text, new QualifiedType(type), next);
            if (_scope.LookupLocal(temporary.Name).IsEmpty)
                _scope.Declare(temporary);
            next++;
        }

        RestoreState(state);
        if (!enumeration.HasFixedUnderlyingType && values.Count != 0)
        {
            Int128 lowest = values.Min(static item => item.Value);
            Int128 highest = values.Max(static item => item.Value);
            TypeSymbol? promoted = FindIntegerType(BuiltinTypeKind.Int, lowest, highest);
            if (promoted is null)
                Report(syntax, "No integer type holds all values of the enumeration.");
            enumeration.PromotedType = promoted ?? TypeCatalog.Int.Type;
            enumeration.UnderlyingType = lowest < 0 ? enumeration.PromotedType : FindIntegerType(BuiltinTypeKind.UnsignedInt, lowest, highest) ?? enumeration.PromotedType;
        }
        else if (!enumeration.HasFixedUnderlyingType)
        {
            enumeration.UnderlyingType = TypeCatalog.Builtin(BuiltinTypeKind.UnsignedInt).Type;
        }

        enumeration.Scope.Clear();
        var constants = ImmutableArray.CreateBuilder<EnumConstantSymbol>(values.Count);
        foreach ((EnumeratorSyntax enumerator, Int128 value) in values)
        {
            var constant = new EnumConstantSymbol(enumerator.IdentifierToken.Text, new QualifiedType(enumeration), value);
            constants.Add(constant);
            Declare(enumerator, constant, enumeration.Scope);
            if (enumeration.IsScoped || constant.Name.Length == 0)
                continue;

            if (scope.LookupLocal(constant.Name).Any(other => IsConflict(other, constant)))
                Report(enumerator, $"'{constant.Name}' is already declared in this scope.");
            else
                scope.Declare(constant);
            constant.ContainingSymbol = scope.Owner;
            if (_class is not null)
                constant.Accessibility = _class.Accessibility;
        }

        enumeration.Complete(constants.MoveToImmutable());
    }

    private TypeSymbol? FindIntegerType(BuiltinTypeKind first, Int128 lowest, Int128 highest)
    {
        for (BuiltinTypeKind kind = first; kind <= BuiltinTypeKind.UnsignedInt128; kind++)
        {
            TypeSymbol type = TypeCatalog.Builtin(kind).Type;
            if (_facts.CanRepresent(type, lowest) && _facts.CanRepresent(type, highest))
                return type;
        }

        return null;
    }

    /// <summary>Finds the scope that a class or enumeration with an optionally qualified name is defined in</summary>
    private (Scope Scope, string Name)? GetTypeTarget(SyntaxNode syntax, NameSyntax? name)
    {
        if (_scope.Kind == ScopeKind.Parameters)
        {
            Report(syntax, "A type cannot be defined within a parameter list or return type.");
            return null;
        }

        switch (name)
        {
            case null:
                return (_scope.Declaring, string.Empty);

            case IdentifierNameSyntax identifier:
                return (_scope.Declaring, identifier.IdentifierToken.Text);

            case QualifiedNameSyntax qualified when qualified.Right is IdentifierNameSyntax right:
                Symbol? qualifier = qualified.Left is null ? _global : BindQualifier(qualified.Left);
                Scope? scope = GetMemberScope(qualifier);
                return scope is null ? null : (scope, right.IdentifierToken.Text);

            default:
                Report(name, "A specialization needs 'template<>' in front of it.");
                return null;
        }
    }

    // The parameters of a template stay visible in the class or namespace the name of a declaration leads to
    private void EnterScope(Scope scope)
    {
        if (_scope.Kind != ScopeKind.Template)
        {
            _scope = scope;
            return;
        }

        Scope outermost = _scope;
        while (outermost.Parent is Scope parent && parent.Kind == ScopeKind.Template)
            outermost = parent;
        outermost.Parent = scope;
    }

    private static Scope? GetMemberScope(Symbol? symbol) => symbol switch
    {
        NamespaceSymbol @namespace => @namespace.Scope,
        ClassSymbol @class => @class.Scope,
        EnumSymbol enumeration => enumeration.Scope,
        _ => null,
    };

    // Declarators

    private static NameSyntax? FindName(DeclaratorSyntax? declarator)
    {
        while (true)
        {
            switch (declarator)
            {
                case NameDeclaratorSyntax name: return name.Name;
                case PointerDeclaratorSyntax pointer: declarator = pointer.Declarator; break;
                case PackDeclaratorSyntax pack: declarator = pack.Declarator; break;
                case ParenthesizedDeclaratorSyntax parenthesized: declarator = parenthesized.Declarator; break;
                case ArrayDeclaratorSyntax array: declarator = array.Declarator; break;
                case FunctionDeclaratorSyntax function: declarator = function.Declarator; break;
                default: return null;
            }
        }
    }

    private DeclaratorInfo BindDeclarator(DeclaratorSyntax? syntax, in SpecifierInfo specifiers)
    {
        var info = new DeclaratorInfo { Name = FindName(syntax) };
        State state = SaveState();
        NameSyntax? name = info.Name;
        if (name is QualifiedNameSyntax qualified)
        {
            info.Qualifier = qualified.Left is null ? _global : BindQualifier(qualified.Left);
            if (GetMemberScope(info.Qualifier) is not Scope scope)
            {
                info.Type = TypeCatalog.Error;
                info.HasErrors = true;
                return info;
            }

            // The rest of the declarator sees the members of the class or namespace
            EnterScope(scope);
            name = qualified.Right;
        }

        QualifiedType type = specifiers.Type;
        switch (name)
        {
            case DestructorNameSyntax:
                info.FunctionKind = FunctionKind.Destructor;
                type = TypeCatalog.Void;
                break;

            case ConversionFunctionNameSyntax conversion:
                info.FunctionKind = FunctionKind.Conversion;
                type = BindTypeId(conversion.Type);
                break;

            case OperatorNameSyntax:
                info.FunctionKind = FunctionKind.Operator;
                break;

            case IdentifierNameSyntax identifier when !specifiers.HasType && _scope.Declaring.Owner is ClassSymbol @class && identifier.IdentifierToken.Text == @class.Name:
                info.FunctionKind = FunctionKind.Constructor;
                type = TypeCatalog.Void;
                break;

            default:
                if (!specifiers.HasType)
                {
                    Report(syntax, "The declaration has no type.");
                    info.HasErrors = true;
                }

                break;
        }

        info.Type = ApplyDeclarator(syntax, type, info, specifiers);
        info.HasErrors |= info.Type.Type.IsError;
        RestoreState(state);
        return info;
    }

    private QualifiedType ApplyDeclarator(DeclaratorSyntax? syntax, QualifiedType type, DeclaratorInfo info, in SpecifierInfo specifiers)
    {
        while (true)
        {
            switch (syntax)
            {
                case null or NameDeclaratorSyntax or StructuredBindingDeclaratorSyntax:
                    return type;

                case ParenthesizedDeclaratorSyntax parenthesized:
                    syntax = parenthesized.Declarator;
                    break;

                case PointerDeclaratorSyntax pointer:
                    type = ApplyPointer(pointer, type);
                    syntax = pointer.Declarator;
                    break;

                case ArrayDeclaratorSyntax array when ReferenceEquals(array, _allocatedArray):
                    return type;

                case ArrayDeclaratorSyntax array:
                    type = ApplyArray(array, type);
                    syntax = array.Declarator;
                    break;

                case FunctionDeclaratorSyntax function:
                    type = ApplyFunction(function, type, info, specifiers);
                    syntax = function.Declarator;
                    break;

                case PackDeclaratorSyntax pack:
                    if (_isPattern && _expansion?.Count is null && !type.Type.IsError)
                        type = GetPackType(type);
                    syntax = pack.Declarator;
                    break;

                default:
                    Report(syntax, "This declarator is not allowed here.");
                    return TypeCatalog.Error;
            }
        }
    }

    private QualifiedType ApplyPointer(PointerDeclaratorSyntax syntax, QualifiedType type)
    {
        if (syntax.ClassName is not null)
        {
            TypeSymbol @class = BindTypeName(syntax.ClassName, IsTypeName).Type;
            if (@class.IsError)
                return TypeCatalog.Error;
            if (@class is ClassSymbol || @class.IsDependent)
            {
                if (!type.Type.IsReference && !type.Type.IsVoid)
                    return _types.Qualify(_types.MemberPointerTo(@class, type), GetQualifiers(syntax.Qualifiers));
                Report(syntax, $"There are no pointers to members of type '{type}'.");
            }
            else
            {
                Report(syntax.ClassName, $"'{@class}' is not a class.");
            }

            return TypeCatalog.Error;
        }

        if (syntax.OperatorToken.Kind == SyntaxKind.StarToken)
        {
            if (type.Type.IsReference)
            {
                Report(syntax, "There are no pointers to references.");
                return TypeCatalog.Error;
            }

            return _types.Qualify(_types.PointerTo(type), GetQualifiers(syntax.Qualifiers));
        }

        if (type.Type.IsVoid)
        {
            Report(syntax, "There are no references to void.");
            return TypeCatalog.Error;
        }

        return _types.ReferenceTo(type, isRValue: syntax.OperatorToken.Kind == SyntaxKind.AmpersandAmpersandToken);
    }

    private static TypeQualifiers GetQualifiers(ImmutableArray<SyntaxToken> tokens)
    {
        var qualifiers = TypeQualifiers.None;
        foreach (SyntaxToken token in tokens)
        {
            qualifiers |= token.Kind switch
            {
                SyntaxKind.ConstKeyword => TypeQualifiers.Const,
                SyntaxKind.VolatileKeyword => TypeQualifiers.Volatile,
                _ => TypeQualifiers.None,
            };
        }

        return qualifiers;
    }

    private QualifiedType ApplyArray(ArrayDeclaratorSyntax syntax, QualifiedType type)
    {
        if (type.Type.IsError)
            return type;

        if (type.Type.IsReference || type.Type.IsFunction || type.Type.IsVoid || type.Type is PlaceholderTypeSymbol || type.Type.IsUnboundedArray)
        {
            Report(syntax, $"There are no arrays of '{type}'.");
            return TypeCatalog.Error;
        }

        if (syntax.Size is null)
            return _types.ArrayOf(type, null);

        if (_isPattern)
        {
            TemplateArgument? length = BindTemplateArgument(syntax.Size);
            return length?.Kind == TemplateArgumentKind.Value && length.Value is ConstantValue known
                ? _types.ArrayOf(type, (long)known.Integer)
                : GetDependentArray(type, length?.Type.Type as TemplateParameterTypeSymbol);
        }

        BoundExpression size = BindConstantOperand(syntax.Size);
        if (size.HasErrors)
            return TypeCatalog.Error;

        size = EvaluateConstant(ToRValue(ConvertClassOperand(size, static type => type.IsIntegerOrUnscopedEnum)));
        if (!size.Type.Type.IsIntegerOrUnscopedEnum)
        {
            Report(syntax.Size, "The size of an array has to be an integer.");
            return TypeCatalog.Error;
        }

        if (size.ConstantValue is not ConstantValue value)
        {
            Report(syntax.Size, "The size of an array has to be a constant expression.");
            return TypeCatalog.Error;
        }

        // The byte size has to stay within what a pointer difference can express
        Int128 limit = (Int128)1 << (_facts.Target.PointerSize * 8 - 1);
        if (value.Integer < 0 || value.Integer * Math.Max(1, _facts.SizeOf(type.Type)) >= limit)
        {
            Report(syntax.Size, value.Integer < 0 ? "The size of an array is negative." : "The array is too large.");
            return TypeCatalog.Error;
        }

        return _types.ArrayOf(type, (long)value.Integer);
    }

    private const string NoExplicitObject = "Only a member function that is neither static nor virtual and has no qualifiers can have an explicit object parameter.";

    private QualifiedType ApplyFunction(FunctionDeclaratorSyntax syntax, QualifiedType type, DeclaratorInfo info, in SpecifierInfo specifiers)
    {
        // Only the innermost function declarator describes the declared function itself
        DeclaratorSyntax? inner = syntax.Declarator;
        while (inner is ParenthesizedDeclaratorSyntax parenthesized)
            inner = parenthesized.Declarator;
        bool isDeclared = inner is NameDeclaratorSyntax;

        State state = SaveState();
        _scope = new Scope(ScopeKind.Parameters, _scope);
        TypeQualifiers qualifiers = GetQualifiers(syntax.Qualifiers);
        ImmutableArray<ParameterSymbol> parameters = BindParameters(syntax.ParameterList, out bool hasErrors);
        bool hasExplicitObject = parameters is [ParameterSymbol first, ..] && first.IsExplicitObject;
        if (hasExplicitObject && !isDeclared)
            Report(syntax, NoExplicitObject);
        if (isDeclared)
        {
            info.Parameters = parameters;
            info.ParameterScope = _scope;
            _data.Scopes[syntax] = _scope;
            if (state.Scope.Declaring.Owner is ClassSymbol @class && specifiers.StorageClass != StorageClass.Static && !specifiers.IsFriend && !hasExplicitObject)
                _thisType = new QualifiedType(@class, qualifiers);
        }

        if (syntax.ReturnType is not null)
        {
            if (type.Type is not PlaceholderTypeSymbol)
                Report(syntax.ReturnType, "A trailing return type needs 'auto' in front of the name.");
            type = BindTypeId(syntax.ReturnType);
        }

        bool isNoexcept = BindExceptionSpecifier(syntax.ExceptionSpecifier)
            || (isDeclared && info.FunctionKind == FunctionKind.Destructor && syntax.ExceptionSpecifier is null);
        RestoreState(state);
        if (hasErrors || type.Type.IsError)
            return TypeCatalog.Error;

        if (type.Type is ArrayTypeSymbol or FunctionTypeSymbol)
        {
            Report(syntax, $"A function cannot return '{type}'.");
            return TypeCatalog.Error;
        }

        ReferenceQualifier referenceQualifier = syntax.Qualifiers.Select(static token => token.Kind switch
        {
            SyntaxKind.AmpersandToken => ReferenceQualifier.LValue,
            SyntaxKind.AmpersandAmpersandToken => ReferenceQualifier.RValue,
            _ => ReferenceQualifier.None,
        }).FirstOrDefault(static qualifier => qualifier != ReferenceQualifier.None);

        // Qualifiers mean nothing on a returned value that is not an object of a class
        if (type.Type.IsScalar)
            type = type.Unqualified;
        return new QualifiedType(_types.Function(
            type,
            [.. parameters.Select(parameter => _types.Unqualify(parameter.Type))],
            syntax.ParameterList.EllipsisToken is not null,
            qualifiers,
            referenceQualifier,
            isNoexcept));
    }

    private bool BindExceptionSpecifier(ExceptionSpecifierSyntax? syntax)
    {
        if (syntax is null)
            return false;

        if (syntax.Keyword.Kind == SyntaxKind.ThrowKeyword)
            return syntax.Operands.IsEmpty;

        if (syntax.Operands.IsEmpty)
            return true;
        return !_isPattern && BindConstantCondition(syntax.Operands[0]).ConstantValue?.IsZero == false;
    }

    private ImmutableArray<ParameterSymbol> BindParameters(ParameterListSyntax syntax, out bool hasErrors)
    {
        hasErrors = false;
        var parameters = ImmutableArray.CreateBuilder<ParameterSymbol>(syntax.Parameters.Length);
        foreach (ParameterSyntax parameter in syntax.Parameters)
        {
            if (FindPack(parameter.Declarator) is not null)
            {
                int start = parameters.Count;
                ImmutableArray<ParameterSymbol?> elements = ExpandPack(parameter, () => BindParameter(parameter, start + _expansion!.Index, out _), out bool isPattern);
                hasErrors |= elements.Contains(null);
                parameters.AddRange(elements.OfType<ParameterSymbol>());
                if (isPattern && elements is [ParameterSymbol element])
                    Declare(parameter, element);
                else if (FindName(parameter.Declarator) is IdentifierNameSyntax pack && !elements.Contains(null))
                    _scope.Declare(new ParameterPackSymbol(pack.IdentifierToken.Text, [.. elements.OfType<ParameterSymbol>()]));
                continue;
            }

            ParameterSymbol? symbol = BindParameter(parameter, parameters.Count, out bool isVoid);
            if (isVoid)
            {
                if (syntax.Parameters.Length == 1 && syntax.EllipsisToken is null && parameter.Declarator is null)
                    return [];
                Report(parameter, "A parameter cannot have the type void.");
            }

            if (symbol is null)
            {
                DeclareError(FindName(parameter.Declarator));
                hasErrors = true;
                continue;
            }

            Declare(parameter, symbol);
            parameters.Add(symbol);
            if (parameter.Default is null)
                continue;
            if (_isLazy)
                symbol.PendingDefault = Capture(() => BindDefaultArgument(parameter.Default, symbol));
            else if (!_isPattern)
                Defer(isBody: false, () => symbol.Default = BindDefaultArgument(parameter.Default, symbol));
        }

        return parameters.ToImmutable();
    }

    private ParameterSymbol? BindParameter(ParameterSyntax syntax, int ordinal, out bool isVoid)
    {
        SpecifierInfo specifiers = BindSpecifiers(syntax.Specifiers);
        DeclaratorInfo info = BindDeclarator(syntax.Declarator, specifiers);
        QualifiedType type = info.Type;
        isVoid = type.Type.IsVoid;
        if (info.HasErrors || isVoid)
            return null;

        if (syntax.ThisKeyword is not null && (ordinal != 0 || syntax.Default is not null || FindPack(syntax.Declarator) is not null))
        {
            Report(syntax, "An explicit object parameter has to be the first one, without a default argument.");
            return null;
        }

        if (ContainsPlaceholder(type))
        {
            Report(syntax, $"A parameter cannot have the type '{type}' here.");
            return null;
        }

        string name = (info.Name as IdentifierNameSyntax)?.IdentifierToken.Text ?? string.Empty;
        return new ParameterSymbol(name, _types.Decay(type), ordinal) { HasDefault = syntax.Default is not null, IsExplicitObject = syntax.ThisKeyword is not null, DeclaringSyntax = syntax };
    }

    /// <summary>Binds a default argument that waited until a call needs it</summary>
    private void DefineDefault(ParameterSymbol parameter)
    {
        if (parameter.PendingDefault is not Func<BoundExpression> pending)
            return;

        parameter.PendingDefault = null;
        List<C.SemanticDiagnostic> diagnostics = _diagnostics;
        _diagnostics = _allDiagnostics;
        parameter.Default = pending();
        _diagnostics = diagnostics;
    }

    private BoundExpression BindDefaultArgument(EqualsInitializerSyntax syntax, ParameterSymbol parameter)
        => Initialize(parameter.Type, BindInitializerValue(syntax.Value), syntax.Value);

    private static bool ContainsPlaceholder(QualifiedType type) => type.Type switch
    {
        PlaceholderTypeSymbol or DeducedClassTypeSymbol => true,
        PointerTypeSymbol pointer => ContainsPlaceholder(pointer.PointeeType),
        MemberPointerTypeSymbol member => ContainsPlaceholder(member.MemberType),
        ReferenceTypeSymbol reference => ContainsPlaceholder(reference.ReferredType),
        ArrayTypeSymbol array => ContainsPlaceholder(array.ElementType),
        FunctionTypeSymbol function => ContainsPlaceholder(function.ReturnType),
        _ => false,
    };

    // Functions

    /// <summary>Declares a function in the scope its name selects, or finds the one it declares again</summary>
    private FunctionSymbol? DeclareFunction(InitDeclaratorSyntax syntax, in SpecifierInfo specifiers, DeclaratorInfo info, bool isDefinition, FunctionTemplate? template = null)
    {
        Scope scope = _scope.Declaring;
        if (info.Qualifier is not null)
        {
            scope = GetMemberScope(info.Qualifier)!;
        }
        else if (specifiers.IsFriend || scope.Kind != ScopeKind.Class)
        {
            while (scope.Kind != ScopeKind.Namespace)
                scope = scope.Parent!;
        }

        if (CreateFunction(syntax, specifiers, info, isDefinition, scope) is not FunctionSymbol function)
            return null;

        if (template is not null)
        {
            function.Template = template;
            function.SpecialMember = SpecialMember.None;
        }
        else if (syntax.RequiresClause is RequiresClauseSyntax clause)
        {
            // The arguments of the class are known, so a function that does not fit them is as good as missing
            function.Constraint = clause.Constraint;
            if (!BindConstraint(info.ParameterScope!, () => IsConstraintSatisfied(clause.Constraint)))
                return null;
        }

        FunctionSymbol? existing = GetDeclaredFunctions(scope, function).FirstOrDefault(other => IsSameFunction(other, function));
        if (existing is null)
        {
            CheckDefaultArguments(syntax, function);
            if (info.Qualifier is not null)
            {
                Report(syntax, $"'{info.Qualifier.QualifiedName}' declares no function '{function.Name}{TypeFormatter.FormatParameters(function.FunctionType)}'.");
                return null;
            }

            if (_class is ClassContext context && ReferenceEquals(scope, context.Symbol.Scope))
            {
                function.Accessibility = context.Accessibility;
                AddMemberFunction(syntax, context, function);
            }
            else
            {
                ReportFunctionConflict(syntax, scope, function);
                scope.Declare(function);
            }

            _data.Declarations[syntax] = function;
            if (_scope.Kind == ScopeKind.Block)
                _scope.Declare(function);
            return function;
        }

        _data.Declarations[syntax] = existing;
        if (_scope.Kind == ScopeKind.Block && !_scope.LookupLocal(function.Name).Contains(existing))
            _scope.Declare(existing);
        return MergeFunction(syntax, existing, function, info, isDefinition) ? existing : null;
    }

    private FunctionSymbol? CreateFunction(InitDeclaratorSyntax syntax, in SpecifierInfo specifiers, DeclaratorInfo info, bool isDefinition, Scope scope)
    {
        var type = (FunctionTypeSymbol)info.Type.Type;
        if (info.Parameters.IsDefault || info.ParameterScope is null)
        {
            // A typedef can declare a function, though not define it
            info.Parameters = [.. type.ParameterTypes.Select(static (parameter, index) => new ParameterSymbol(string.Empty, parameter, index))];
        }

        NameSyntax simpleName = info.Name is QualifiedNameSyntax qualified ? qualified.Right : info.Name!;
        string? name = info.FunctionKind == FunctionKind.Destructor ? GetDestructorName(simpleName) : GetSimpleName(simpleName);
        if (name is null)
            return null;

        SpecifierInfo attributes = default;
        BindAttributes(syntax.Attributes, ref attributes);
        if (scope.Owner is not ClassSymbol && info.FunctionKind is FunctionKind.Constructor or FunctionKind.Destructor or FunctionKind.Conversion)
        {
            Report(syntax, "Constructors, destructors and conversion functions have to be members of a class.");
            return null;
        }

        var function = new FunctionSymbol(name, type, info.Parameters, info.FunctionKind)
        {
            DeclaringSyntax = syntax,
            ContainingSymbol = scope.Owner,
            IsInline = specifiers.IsInline || specifiers.IsConstexpr || specifiers.IsConsteval || (isDefinition && _class is not null),
            IsConstexpr = specifiers.IsConstexpr,
            IsConsteval = specifiers.IsConsteval,
            IsNoReturn = specifiers.IsNoReturn || attributes.IsNoReturn,
            IsExplicit = specifiers.IsExplicit,
            IsVirtual = specifiers.IsVirtual,
            IsHiddenFriend = specifiers.IsFriend && info.Qualifier is null,
        };

        if (info.FunctionKind == FunctionKind.Operator)
        {
            _ = GetOperatorName((OperatorNameSyntax)simpleName, out SyntaxKind kind);
            function.OperatorKind = kind;
        }

        if (scope.Owner is ClassSymbol @class)
        {
            // These two are static without saying so
            function.IsStatic = specifiers.StorageClass == StorageClass.Static || function.OperatorKind is SyntaxKind.NewKeyword or SyntaxKind.DeleteKeyword;
            function.SpecialMember = GetSpecialMember(function, @class);
            if (function.IsStatic && (type.Qualifiers != TypeQualifiers.None || type.ReferenceQualifier != ReferenceQualifier.None))
                Report(syntax, "A static member function cannot have qualifiers.");
        }
        else
        {
            function.Linkage = _linkage;
            function.HasInternalLinkage = specifiers.StorageClass == StorageClass.Static || IsInUnnamedNamespace(scope);
            if (type.Qualifiers != TypeQualifiers.None || type.ReferenceQualifier != ReferenceQualifier.None)
                Report(syntax, "Only member functions can have qualifiers.");
        }

        if (function.Parameters is [ParameterSymbol first, ..] && first.IsExplicitObject
            && (!function.HasExplicitObject || function.IsVirtual || function.IsConstructor || function.IsDestructor || type.Qualifiers != TypeQualifiers.None || type.ReferenceQualifier != ReferenceQualifier.None))
        {
            Report(syntax, NoExplicitObject);
            return null;
        }

        if (function.FunctionKind == FunctionKind.Operator && !CheckOperator(syntax, function))
            return null;
        return function;
    }

    private string? GetDestructorName(NameSyntax name)
    {
        NameSyntax? type = (name as DestructorNameSyntax)?.TypeName;
        if ((type is TemplateNameSyntax template ? template.Name : type) is IdentifierNameSyntax identifier)
            return "~" + identifier.IdentifierToken.Text;

        Report(name, "Expected the name of the class.");
        return null;
    }

    private static bool IsInUnnamedNamespace(Scope scope)
    {
        for (Scope? current = scope; current is not null; current = current.Parent)
        {
            if (current.Owner is NamespaceSymbol @namespace && @namespace.IsUnnamed)
                return true;
        }

        return false;
    }

    private static IEnumerable<FunctionSymbol> GetDeclaredFunctions(Scope scope, FunctionSymbol function)
        => (scope.Owner as ClassSymbol, function.FunctionKind) switch
        {
            (ClassSymbol @class, FunctionKind.Constructor) => @class.Constructors,
            (ClassSymbol @class, FunctionKind.Destructor) => @class.Destructor is null ? [] : [@class.Destructor],
            (ClassSymbol @class, FunctionKind.Conversion) => @class.Conversions,
            _ => scope.LookupLocal(function.Name).OfType<FunctionSymbol>().Where(other => ReferenceEquals(other.ContainingSymbol, scope.Owner)),
        };

    internal static bool IsSameFunction(FunctionSymbol first, FunctionSymbol second)
        => first.FunctionType.HasSameParameters(second.FunctionType)
            && AreSameTemplates(first, second)
            && first.Constraint is null == second.Constraint is null
            && (first.FunctionKind != FunctionKind.Conversion || first.FunctionType.ReturnType == second.FunctionType.ReturnType);

    private void ReportFunctionConflict(InitDeclaratorSyntax syntax, Scope scope, FunctionSymbol function)
    {
        foreach (Symbol other in scope.LookupLocal(function.Name))
        {
            if (IsConflict(other, function))
                Report(syntax, $"'{function.Name}' is already declared as something else.");
            else if (function.Linkage == LanguageLinkage.C && (other as FunctionSymbol)?.Linkage == LanguageLinkage.C)
                Report(syntax, $"Two functions with C linkage cannot share the name '{function.Name}'.");
        }
    }

    /// <summary>Adds what another declaration says about a function</summary>
    private bool MergeFunction(InitDeclaratorSyntax syntax, FunctionSymbol existing, FunctionSymbol function, DeclaratorInfo info, bool isDefinition)
    {
        if (existing.FunctionType.ReturnType != function.FunctionType.ReturnType && !existing.IsImplicit)
        {
            Report(syntax, $"'{function.Name}' was declared with the return type '{existing.FunctionType.ReturnType}'.");
            return false;
        }

        if (isDefinition && (existing.IsDefined || existing.IsDeleted || existing.IsDefaulted || existing.Template?.Body is not null))
        {
            Report(syntax, $"'{existing.ToDisplayString()}' is already defined.");
            return false;
        }

        if (_class is not null && existing.IsMember && info.Qualifier is null)
        {
            Report(syntax, $"'{existing.ToDisplayString()}' is already declared.");
            return false;
        }

        // A program can declare or replace the allocation functions every unit starts out with
        existing.IsImplicit = false;
        existing.IsInline |= function.IsInline;
        existing.IsConstexpr |= function.IsConstexpr;
        existing.IsNoReturn |= function.IsNoReturn;
        existing.IsHiddenFriend &= function.IsHiddenFriend;
        for (int i = 0; i < existing.Parameters.Length; i++)
        {
            ParameterSymbol previous = existing.Parameters[i];
            ParameterSymbol current = info.Parameters[i];
            if (previous.HasDefault && current.HasDefault)
                Report(syntax, $"Parameter {i + 1} already has a default argument.");
            else if (current.HasDefault && !isDefinition)
                (previous.HasDefault, previous.Default, previous.PendingDefault) = (true, current.Default, current.PendingDefault);
            else if (previous.HasDefault && isDefinition)
                (current.HasDefault, current.Default, current.PendingDefault) = (true, previous.Default, previous.PendingDefault);
        }

        if (existing.Template is FunctionTemplate template)
        {
            MergeDefaults(template.Definition.Parameters, function.Template!.Definition.Parameters);
            template.Body ??= function.Template.Body;
        }

        if (isDefinition)
        {
            existing.Parameters = info.Parameters;
            existing.DeclaringSyntax = syntax;
        }

        CheckDefaultArguments(syntax, existing);
        return true;
    }

    private void CheckDefaultArguments(SyntaxNode syntax, FunctionSymbol function)
    {
        if (function.Parameters.SkipWhile(static parameter => !parameter.HasDefault).FirstOrDefault(static parameter => !parameter.HasDefault && parameter.Type.Type is not PackExpansionTypeSymbol) is ParameterSymbol missing)
            Report(syntax, $"Parameter {missing.Ordinal + 1} needs a default argument, as one in front of it has one.");
    }

    private void BindFunctionDefinition(FunctionDefinitionSyntax syntax)
    {
        if (TryDeclareAbbreviatedTemplate(syntax, syntax.Declarator))
            return;

        SpecifierInfo specifiers = BindSpecifiers(syntax.Specifiers);
        CheckOutsideClass(syntax, specifiers);
        DeclaratorInfo info = BindDeclarator(syntax.Declarator.Declarator, specifiers);
        if (info.HasErrors)
        {
            DeclareError(info.Name);
            return;
        }

        if (!info.Type.Type.IsFunction || info.ParameterScope is null || specifiers.IsTypedef)
        {
            Report(syntax, "Expected a function in front of the body.");
            return;
        }

        FunctionSymbol? function = DeclareFunction(syntax.Declarator, specifiers, info, isDefinition: true);
        if (function is not null)
        {
            _data.Declarations[syntax] = function;
            DefineFunction(syntax, function, info.ParameterScope);
        }
    }

    /// <summary>Attaches a body to a declared function</summary>
    private void DefineFunction(FunctionDefinitionSyntax syntax, FunctionSymbol function, Scope parameterScope)
    {
        if (syntax.Body is SpecialFunctionBodySyntax special)
        {
            if (special.Keyword.Kind == SyntaxKind.DeleteKeyword)
            {
                function.IsDeleted = true;
                return;
            }

            if (function.SpecialMember == SpecialMember.None)
            {
                if (IsComparison(function.OperatorKind))
                    DefaultComparison(special, function);
                else
                    Report(special, "Only special member functions can be defaulted.");
                return;
            }

            // Outside of its class the function counts as written by the user, but the body is the same
            if (_class is not null)
                function.IsDefaulted = true;
            else if (!_isUnevaluated)
                QueueSpecialMember(function);
            return;
        }

        function.IsDefined = true;
        if (!_isLazy)
        {
            Defer(isBody: true, Bind);
            return;
        }

        function.IsInline = true;
        Func<bool> pending = Capture(() => { Bind(); return true; });
        function.PendingBody = () => pending();
        if (function.IsUsed)
            _pendingFunctions.Enqueue(function);

        void Bind() => BindFunctionBody((BlockFunctionBodySyntax)syntax.Body, syntax, function, parameterScope);
    }

    private void BindFunctionBody(BlockFunctionBodySyntax syntax, SyntaxNode definition, FunctionSymbol function, Scope parameterScope)
    {
        State state = SaveState();
        bool canThrow = _canThrow;
        LambdaContext? lambda = FindLambda(function);
        _scope = parameterScope;
        _expansion = lambda?.State.Expansion;
        _function = new FunctionContext(function) { Lambda = lambda };
        _isUnevaluated = false;
        _class = null;
        _queue = null;
        if (lambda is not null)
            _thisType = lambda.State.ThisType;
        else
            _thisType = function.HasThis && function.ContainingClass is ClassSymbol @class ? new QualifiedType(@class, function.FunctionType.Qualifiers) : null;

        foreach (ParameterSymbol parameter in function.Parameters)
            RequireComplete(parameter.DeclaringSyntax, parameter.Type);
        if (!function.FunctionType.ReturnType.Type.IsVoid && !ContainsPlaceholder(function.FunctionType.ReturnType))
            RequireComplete(definition, function.FunctionType.ReturnType);

        ImmutableArray<BoundMemberInitializer> initializers = [];
        if (function.IsConstructor)
            initializers = BindConstructorInitializers(syntax.Initializer, function);
        else if (syntax.Initializer is not null)
            Report(definition, "Only constructors have member initializers.");
        if (function.IsConstructor || function.IsDestructor)
            UseSubobjectDestructors(definition, function.ContainingClass!);
        foreach (ParameterSymbol parameter in function.Parameters)
            UseDestructor(parameter.DeclaringSyntax, parameter.Type);

        BoundCompoundStatement body = syntax.TryKeyword is null ? BindCompoundStatement(syntax.Statement) : BindTryBlock(syntax.Statement);
        ImmutableArray<BoundCatchClause> handlers = BindHandlers(syntax.Handlers);
        foreach ((LabelSymbol label, SyntaxNode use, ProtectedRegion? region) in _function.Gotos)
        {
            if (!label.IsDefined)
                Report(use, $"The label '{label.Name}' is not defined in this function.");
            else if (EntersRegion(region, _function.LabelRegions[label]))
                Report(use, JumpIntoRegion);
        }

        if (ContainsPlaceholder(function.FunctionType.ReturnType))
            function.Type = new QualifiedType(_types.WithReturnType(function.FunctionType, _function.DeducedReturnType ?? TypeCatalog.Void));

        AddFunction(new BoundFunctionDefinition(definition, function, initializers, body) { Handlers = handlers });
        RestoreState(state);
        _canThrow = canThrow;
    }

    private void AddFunction(BoundFunctionDefinition definition)
    {
        _functions.Add(definition);
        _bodies[definition.Function] = definition;
    }

    // Variables

    private BoundVariableDeclaration? BindVariable(InitDeclaratorSyntax syntax, SpecifierInfo specifiers, DeclaratorInfo info)
    {
        if (info.Name is null)
        {
            Report(syntax, "Expected a name.");
            return null;
        }

        BindAttributes(syntax.Attributes, ref specifiers);
        if (syntax.AsmLabel is not null)
            ReportUnsupported(syntax, "Assembly names are");

        QualifiedType type = specifiers.IsConstexpr ? _types.Qualify(info.Type, TypeQualifiers.Const) : info.Type;
        if (type.Type.IsVoid)
        {
            Report(syntax, "A variable cannot have the type void.");
            DeclareError(info.Name);
            return null;
        }

        VariableSymbol? variable = info.Name switch
        {
            IdentifierNameSyntax identifier => DeclareVariable(syntax, identifier.IdentifierToken.Text, type, specifiers),
            QualifiedNameSyntax => FindDeclaredVariable(syntax, info, type),
            _ => null,
        };
        if (variable is null)
            return null;

        bool isInClass = _class is not null;
        variable.IsInline |= specifiers.IsInline || (isInClass ? specifiers.IsConstexpr : _isLazy && variable.ContainingClass is not null);
        variable.IsConstexpr |= specifiers.IsConstexpr;
        variable.IsThreadLocal |= specifiers.IsThreadLocal;
        variable.Alignment = Math.Max(variable.Alignment, specifiers.Alignment);

        bool isDefinition = isInClass
            ? variable.IsInline
            : specifiers.StorageClass != StorageClass.Extern || syntax.Initializer is not null;
        if (!isDefinition && syntax.Initializer is null)
            return null;

        if (isDefinition && variable.IsDefined && !(variable.IsInline && variable.ContainingClass is not null && syntax.Initializer is null))
        {
            Report(syntax, $"'{variable}' is already defined.");
            return null;
        }

        // The initializer of a static data member sees the names of its class
        State state = SaveState();
        if (GetMemberScope(info.Qualifier) is Scope scope)
            EnterScope(scope);
        bool isDefinedAlready = variable.IsDefined;
        variable.IsDefined |= isDefinition;
        BoundExpression? initializer = BindVariableInitializer(syntax, variable);
        RestoreState(state);

        return isDefinition && !isDefinedAlready ? new BoundVariableDeclaration(syntax, variable, initializer) : null;
    }

    private VariableSymbol DeclareVariable(InitDeclaratorSyntax syntax, string name, QualifiedType type, in SpecifierInfo specifiers)
    {
        // A block can only refer to a variable that is defined elsewhere
        Scope scope = _scope.Declaring;
        bool isExternInBlock = scope.Kind == ScopeKind.Block && specifiers.StorageClass == StorageClass.Extern;
        if (isExternInBlock)
            scope = scope.Namespace.Scope;

        if (scope.Kind == ScopeKind.Namespace && scope.LookupLocal(name).OfType<VariableSymbol>().FirstOrDefault() is VariableSymbol existing)
        {
            MergeVariable(syntax, existing, type);
            _data.Declarations[syntax] = existing;
            if (isExternInBlock && _scope.LookupLocal(name).IsEmpty)
                _scope.Declare(existing);
            return existing;
        }

        var variable = new VariableSymbol(name, type)
        {
            StorageClass = specifiers.StorageClass,
            Linkage = scope.Kind == ScopeKind.Namespace ? _linkage : LanguageLinkage.Cpp,
        };
        if (scope.Kind == ScopeKind.Namespace)
        {
            variable.HasInternalLinkage = specifiers.StorageClass == StorageClass.Static
                || IsInUnnamedNamespace(scope)
                || (specifiers.StorageClass == StorageClass.None && !specifiers.IsInline && type.IsConst && !type.IsVolatile);
        }

        Declare(syntax, variable, scope);
        if (isExternInBlock)
            _scope.Declare(variable);
        return variable;
    }

    private VariableSymbol? FindDeclaredVariable(InitDeclaratorSyntax syntax, DeclaratorInfo info, QualifiedType type)
    {
        var name = (QualifiedNameSyntax)info.Name!;
        if (name.Right is not IdentifierNameSyntax identifier
            || GetMemberScope(info.Qualifier)!.LookupLocal(identifier.IdentifierToken.Text).OfType<VariableSymbol>().FirstOrDefault() is not VariableSymbol variable)
        {
            Report(syntax, $"'{info.Qualifier!.QualifiedName}' declares no such variable.");
            return null;
        }

        MergeVariable(syntax, variable, type);
        _data.Declarations[syntax] = variable;
        return variable;
    }

    private void MergeVariable(InitDeclaratorSyntax syntax, VariableSymbol variable, QualifiedType type)
    {
        if (variable.Type == type || ContainsPlaceholder(type))
            return;

        // Either declaration can leave the bound of an array open
        if (variable.Type.Type is ArrayTypeSymbol first && type.Type is ArrayTypeSymbol second && first.ElementType == second.ElementType && (first.Length is null || second.Length is null))
        {
            if (first.Length is null)
                variable.Type = type;
            return;
        }

        Report(syntax, $"'{variable}' was declared with the type '{variable.Type}'.");
    }

    /// <summary>Binds the initializer of a variable, completing a type that depends on it</summary>
    private BoundExpression? BindVariableInitializer(InitDeclaratorSyntax syntax, VariableSymbol variable)
    {
        QualifiedType type = variable.Type;
        if (ContainsPlaceholder(type))
        {
            ImmutableArray<BoundExpression> values = BindInitializerValues(syntax.Initializer);
            if (DeduceVariableType(syntax, syntax.Initializer, type, ref values) is not QualifiedType deduced)
            {
                variable.Type = TypeCatalog.Error;
                return null;
            }

            variable.Type = deduced;
            return FinishVariable(syntax, variable, type.Type is DeducedClassTypeSymbol
                ? ApplyInitializer(syntax.Initializer, values, deduced, syntax)
                : Initialize(deduced, values[0], syntax.Initializer));
        }

        if (!type.Type.IsUnboundedArray && !type.Type.IsReference && !RequireComplete(syntax, type))
            return null;

        BoundExpression? initializer = BindInitializer(syntax.Initializer, type, syntax);
        if (initializer is not null && type.Type.IsUnboundedArray)
            variable.Type = initializer.Type.Type is ArrayTypeSymbol && !initializer.Type.Type.IsUnboundedArray ? _types.Qualify(initializer.Type, type.ObjectQualifiers) : type;
        if (variable.Type.Type.IsUnboundedArray && initializer?.HasErrors != true)
            Report(syntax, "The array has no size.");
        return FinishVariable(syntax, variable, initializer);
    }

    private BoundExpression? FinishVariable(SyntaxNode syntax, VariableSymbol variable, BoundExpression? initializer)
    {
        QualifiedType type = variable.Type;
        if (type.Type.IsReference)
        {
            if (initializer is not null)
                ExtendLifetime(initializer, variable);
            if (variable.IsConstexpr && initializer?.HasErrors == false)
                variable.ConstantObject = Evaluator.TryEvaluate(variable, initializer);
            return initializer;
        }

        if (initializer is not null)
            ExtendListLifetime(initializer, variable);
        UseDestructor(syntax, type);
        if (initializer is not null && !initializer.HasErrors && !_isPattern)
            initializer = EvaluateInitializer(syntax, variable, initializer);

        if (initializer is null && type.IsConst && !(type.Type is ClassSymbol))
            Report(syntax, "A constant needs an initializer.");

        // Constant expressions can use constants of integer and enumeration types, and any that are constexpr
        if (type.IsConst && !type.IsVolatile && (variable.IsConstexpr || type.Type.IsInteger || type.Type is EnumSymbol))
            variable.ConstantValue = initializer?.ConstantValue;
        return initializer;
    }

    private BoundExpression EvaluateInitializer(SyntaxNode syntax, VariableSymbol variable, BoundExpression initializer)
    {
        QualifiedType type = variable.Type;
        if (!variable.IsConstexpr && type.Type.IsScalar)
            return type.IsConst && !type.IsVolatile ? EvaluateConstant(initializer) : initializer;

        // An object that exists from the start of the program does not wait for its constructor if that can run now
        bool isConstructed = !variable.IsAutomatic && initializer is BoundConstruction construction && construction.Constructor.IsConstexpr;
        if (!variable.IsConstexpr && !isConstructed)
            return initializer;

        if (Evaluator.TryEvaluate(variable, initializer) is not Cell value)
        {
            if (variable.IsConstexpr)
                Report(syntax, "The initializer is not a constant expression.");
            return initializer;
        }

        if (variable.IsConstexpr)
            variable.ConstantObject = value;
        return Evaluator.MakeInitializer(value, initializer.Type) ?? initializer;
    }

    private QualifiedType? DeduceVariableType(SyntaxNode syntax, InitializerSyntax? initializer, QualifiedType type, ref ImmutableArray<BoundExpression> values)
    {
        if (type.Type is DeducedClassTypeSymbol deduced)
        {
            var list = values is [BoundList single] ? single : null;
            return DeduceClass(syntax, deduced.Template, list?.Items ?? values, list) is QualifiedType @class ? _types.Qualify(@class, type.Qualifiers) : null;
        }

        if (initializer is BracedInitializerSyntax && values is [BoundList braced] && !braced.HasDesignators)
            values = braced.Items;
        if (values is not [BoundExpression value])
        {
            Report(syntax, "'auto' needs an initializer with a single value.");
            return null;
        }

        if (value is BoundList items)
            return initializer is EqualsInitializerSyntax ? DeduceInitializerList(syntax, type, items) : null;

        value = ResolveGroup(value);
        values = [value];
        return value.HasErrors ? null : DeducePlaceholder(syntax, type, value, (initializer as EqualsInitializerSyntax)?.Value);
    }

    /// <summary>Gets the std::initializer_list 'auto' stands for in front of a braced list</summary>
    private QualifiedType? DeduceInitializerList(SyntaxNode syntax, QualifiedType type, BoundList list)
    {
        QualifiedType? element = null;
        foreach (BoundExpression item in list.Items)
        {
            BoundExpression value = ResolveGroup(item);
            if (value.HasErrors)
                return null;

            QualifiedType current = _types.Unqualify(_types.Decay(value.Type));
            if (value is BoundList || (element is not null && element != current))
            {
                Report(syntax, "The items of the list differ in type.");
                return null;
            }

            element = current;
        }

        if (element is null || FindStdTemplate("initializer_list") is not ClassTemplateSymbol template)
        {
            Report(syntax, element is null ? "'auto' needs a list with items." : "The header <initializer_list> is missing.");
            return null;
        }

        return Specialize(syntax, template, [TemplateArgument.FromType(element.Value)]) is not TypeSymbol @class ? null : type.Type switch
        {
            PlaceholderTypeSymbol => new QualifiedType(@class, type.Qualifiers),
            ReferenceTypeSymbol reference when reference.IsRValue || reference.ReferredType.IsConst => _types.ReferenceTo(new QualifiedType(@class, reference.ReferredType.Qualifiers), reference.IsRValue),
            _ => null,
        };
    }

    private ImmutableArray<Symbol> FindStdMembers(string name)
        => _global.Scope.LookupLocal("std").OfType<NamespaceSymbol>().FirstOrDefault() is NamespaceSymbol std ? NameLookup.LookupQualified(std, name) : [];

    private Symbol? FindStdTemplate(string name) => FindStdMembers(name).FirstOrDefault();

    /// <summary>Replaces 'auto' in a type by what makes it fit a value</summary>
    private QualifiedType? DeducePlaceholder(SyntaxNode syntax, QualifiedType type, BoundExpression value, ExpressionSyntax? valueSyntax)
    {
        if (ReferenceEquals(type.Type, PlaceholderTypeSymbol.DecltypeAuto))
            return valueSyntax is null ? value.Type : GetDeclaredType(valueSyntax, value);

        QualifiedType? result = type.Type switch
        {
            // An rvalue reference to plain auto binds to anything
            ReferenceTypeSymbol reference when reference.IsRValue && reference.ReferredType.Type is PlaceholderTypeSymbol && reference.ReferredType.Qualifiers == TypeQualifiers.None
                => _types.ReferenceTo(value.Type, isRValue: !value.IsLValue),
            ReferenceTypeSymbol reference => Match(reference.ReferredType, value.Type) is QualifiedType referred ? _types.ReferenceTo(referred, reference.IsRValue) : null,
            _ => Match(type, _types.Unqualify(_types.Decay(value.Type))),
        };
        if (result is null || result.Value.Type.IsVoid)
        {
            Report(syntax, $"'{type}' does not match a value of type '{value.Type}'.");
            return null;
        }

        return result;

        QualifiedType? Match(QualifiedType pattern, QualifiedType actual)
        {
            switch (pattern.Type)
            {
                case PlaceholderTypeSymbol:
                    return _types.Qualify(actual, pattern.Qualifiers);

                case PointerTypeSymbol pointer when actual.Type is PointerTypeSymbol other:
                    return Match(pointer.PointeeType, other.PointeeType) is QualifiedType pointee ? _types.Qualify(_types.PointerTo(pointee), pattern.Qualifiers) : null;

                case MemberPointerTypeSymbol member when actual.Type is MemberPointerTypeSymbol other && ReferenceEquals(member.ClassType, other.ClassType):
                    return Match(member.MemberType, other.MemberType) is QualifiedType type ? _types.Qualify(_types.MemberPointerTo(member.ClassType, type), pattern.Qualifiers) : null;

                case FunctionTypeSymbol function when actual.Type is FunctionTypeSymbol other && _types.WithReturnType(function, other.ReturnType) == actual.Type:
                    return Match(function.ReturnType, other.ReturnType) is null ? null : actual;

                default:
                    return null;
            }
        }
    }

    private bool RequireComplete(SyntaxNode? syntax, QualifiedType type)
    {
        if (type.Type.IsError)
            return false;
        if (type.Type.IsReference)
            return true;

        TypeSymbol element = GetElementType(type.Type);
        if (!RequireDefined(syntax, new QualifiedType(element)))
            return false;

        if (element is ClassSymbol @class && @class.IsAbstract)
        {
            Report(syntax, $"The class '{element}' is abstract.");
            return false;
        }

        return true;
    }

    private bool RequireDefined(SyntaxNode? syntax, QualifiedType type)
    {
        EnsureComplete(type.Type, syntax);
        if (type.Type.IsComplete)
            return true;

        if (!type.Type.IsError)
            Report(syntax, $"The type '{type.Unqualified}' is incomplete.");
        return false;
    }

    // The array behind a braced list lives as long as the object that points to it
    private static void ExtendListLifetime(BoundExpression expression, VariableSymbol variable)
    {
        if (IsInitializerList(expression.Type) && expression is BoundConstruction construction && construction.Arguments is [BoundConversion conversion, _] && conversion.Operand is BoundTemporary list)
            list.ExtendingVariable = variable;
    }

    // A temporary that a reference is bound to directly, or through a member or base of it, lives as long as the reference
    private static void ExtendLifetime(BoundExpression expression, VariableSymbol variable)
    {
        while (true)
        {
            switch (expression)
            {
                case BoundTemporary temporary:
                    temporary.ExtendingVariable = variable;
                    return;

                case BoundFieldAccess access:
                    expression = access.Receiver;
                    break;

                case BoundMemberPointerAccess access:
                    expression = access.Receiver;
                    break;

                case BoundConversion conversion when conversion.Conversion is ConversionKind.DerivedToBase or ConversionKind.Reinterpret:
                    expression = conversion.Operand;
                    break;

                case BoundConditionalExpression conditional:
                    ExtendLifetime(conditional.WhenTrue, variable);
                    expression = conditional.WhenFalse;
                    break;

                default:
                    return;
            }
        }
    }
}
