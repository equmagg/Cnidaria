using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using Cnidaria.Cs;

namespace Cnidaria.Java;

///<summary>Creates the symbols of all declarations and checks them</summary>
internal sealed partial class DeclarationsBinder(Compilation compilation, List<SemanticDiagnostic> diagnostics)
{
    private readonly List<FileScope> _files = [];
    private readonly List<SourceTypeSymbol> _types = [];
    private readonly Dictionary<SourceTypeSymbol, FileScope> _fileByType = new(ReferenceEqualityComparer.Instance);
    private readonly List<(FileScope File, ImportDeclarationSyntax Syntax, NamedTypeSymbol Type)> _staticImports = [];

    ///<summary>The types from other Java modules by their erased forms</summary>
    public Dictionary<NamedTypeSymbol, SourceTypeSymbol> ImportedTypes { get; } = new(ReferenceEqualityComparer.Instance);

    // Types and packages

    ///<summary>Declares the types by name, the rest needs the names of all of them</summary>
    public ImmutableArray<SourceTypeSymbol> DeclareTypes()
    {
        foreach (SyntaxTree tree in compilation.SyntaxTrees)
        {
            SourceNamespaceSymbol package = compilation.SourceNamespace;
            if (tree.Root.Package is PackageDeclarationSyntax declaration)
                package = DeclarePackage(package, declaration.Name);

            var file = new FileScope(compilation, tree, package);
            _files.Add(file);
            if (tree.Root.Module is not null)
                ReportUnsupported(file, "Module declarations", tree.Root.Module.Name.Span);

            if (tree.Root.Members.Any(static m => m is not (TypeDeclarationSyntax or EmptyMemberDeclarationSyntax)))
                DeclareImplicitClass(file);
            else
                DeclareTypes(file, package, tree.Root.Members);
        }

        return [.. _types];
    }

    private static SourceNamespaceSymbol DeclarePackage(SourceNamespaceSymbol parent, NameSyntax name) => name switch
    {
        QualifiedNameSyntax qualified => DeclarePackage(parent, qualified.Left).GetOrAddNamespace(qualified.Right.Identifier.ValueText ?? ""),
        SimpleNameSyntax simple => parent.GetOrAddNamespace(simple.Identifier.ValueText ?? ""),
        _ => parent,
    };

    // The top level methods and fields of a file without a class around them belong to a class with the name of the file
    private void DeclareImplicitClass(FileScope file)
    {
        CompilationUnitSyntax root = file.SyntaxTree.Root;
        if (root.Package is not null)
            Report(file, "CNJ_TYPE010", "A file with methods or fields outside of a class cannot have a package declaration.", root.Package.Span);

        string name = Path.GetFileNameWithoutExtension(file.SyntaxTree.FilePath);
        var type = new SourceTypeSymbol(name.Length == 0 ? "Main" : name, file.Package, TypeKind.Class, DeclarationModifiers.Final, file.SyntaxTree, root);
        AddType(file, type);
        if (!file.Package.TryAddType(type))
            Report(file, "CNJ_TYPE011", $"The class '{type.Name}' is already declared.", type.NameSpan);

        DeclareTypes(file, type, root.Members);
    }

    private void DeclareTypes(FileScope file, Symbol containing, SyntaxList<MemberDeclarationSyntax> members)
    {
        foreach (MemberDeclarationSyntax member in members)
        {
            if (member is TypeDeclarationSyntax declaration)
            {
                NamedTypeSymbol? outer = (containing as SourceTypeSymbol)?.MetadataType;
                DeclareType(file, containing, declaration, metadataType: outer is null ? null : FindNestedMetadataType(outer, declaration.Identifier.ValueText ?? ""));
            }
        }
    }

    ///<param name="scope">Present for a local class</param>
    ///<param name="metadataType">Present for a type from another module</param>
    private void DeclareType(FileScope file, Symbol containing, TypeDeclarationSyntax syntax, LocalScope? scope = null, NamedTypeSymbol? metadataType = null)
    {
        string name = syntax.Identifier.ValueText ?? "";
        // The parser has already reported a missing name
        if (name.Length == 0)
            return;

        bool isInterface = syntax is InterfaceDeclarationSyntax;
        var containingType = containing as SourceTypeSymbol;
        DeclarationModifiers allowed = DeclarationModifiers.Public | DeclarationModifiers.Abstract | DeclarationModifiers.StrictFp |
            DeclarationModifiers.Sealed | DeclarationModifiers.NonSealed;
        if (syntax is ClassDeclarationSyntax)
            allowed |= DeclarationModifiers.Final | DeclarationModifiers.Value;
        else if (syntax is RecordDeclarationSyntax)
            allowed = DeclarationModifiers.Public | DeclarationModifiers.Final | DeclarationModifiers.StrictFp | DeclarationModifiers.Value;
        else if (syntax is EnumDeclarationSyntax)
            allowed = DeclarationModifiers.Public | DeclarationModifiers.StrictFp;
        if (scope is not null)
            allowed &= ~(DeclarationModifiers.Public | DeclarationModifiers.Sealed | DeclarationModifiers.NonSealed);
        else if (containingType is not null)
            allowed |= DeclarationModifiers.AccessModifiers | DeclarationModifiers.Static;

        DeclarationModifiers modifiers = BindModifiers(file, syntax.Modifiers, allowed);
        CheckCombination(file, syntax.Modifiers, modifiers, DeclarationModifiers.Abstract, DeclarationModifiers.Final);
        CheckCombination(file, syntax.Modifiers, modifiers, DeclarationModifiers.Sealed, DeclarationModifiers.Final | DeclarationModifiers.NonSealed);
        CheckCombination(file, syntax.Modifiers, modifiers, DeclarationModifiers.NonSealed, DeclarationModifiers.Final);
        if ((modifiers & DeclarationModifiers.Abstract) == 0)
            CheckCombination(file, syntax.Modifiers, modifiers, DeclarationModifiers.Value, DeclarationModifiers.Sealed | DeclarationModifiers.NonSealed);
        if (isInterface)
            modifiers |= DeclarationModifiers.Abstract;
        else if (syntax is RecordDeclarationSyntax || (modifiers & (DeclarationModifiers.Value | DeclarationModifiers.Abstract)) == DeclarationModifiers.Value)
            modifiers |= DeclarationModifiers.Final;
        else if (syntax is EnumDeclarationSyntax enumDeclaration)
            modifiers |= enumDeclaration.Constants.Any(static c => c.Body is not null) ? DeclarationModifiers.Sealed : DeclarationModifiers.Final;
        if (scope is null && containingType is not null && TypeFacts.IsInterface(containingType))
            modifiers |= DeclarationModifiers.Public | DeclarationModifiers.Static;
        if (containingType is not null && (isInterface || syntax is RecordDeclarationSyntax or EnumDeclarationSyntax))
            modifiers |= DeclarationModifiers.Static;

        string? unsupported = syntax switch
        {
            AnnotationTypeDeclarationSyntax => "Annotation declarations",
            _ => null,
        };

        var type = new SourceTypeSymbol(name, containing, isInterface ? TypeKind.Interface : TypeKind.Class, modifiers, file.SyntaxTree, syntax)
        {
            IsUnsupported = unsupported is not null,
            EnclosingScope = scope,
            MetadataType = metadataType,
        };
        if (metadataType is not null)
            ImportedTypes.Add(metadataType, type);
        if (scope is not null)
            scope.DeclaredType = type;
        if (unsupported is not null)
            ReportUnsupported(file, unsupported, type.NameSpan);

        ImmutableArray<TypeParameterSymbol> outerParameters = type.IsInner ? scope?.TypeParameters ?? containingType!.TypeParameters : [];
        var parameterBinder = new Binder(file, containingType, [], isStatic: true, diagnostics, compilation.Declarations);
        type.SetTypeParameters(outerParameters, parameterBinder.DeclareTypeParameters(syntax.TypeParameterList, type, outerParameters.Length));
        AddType(file, type);
        for (SourceTypeSymbol? outer = containingType; outer is not null; outer = outer.ContainingSymbol as SourceTypeSymbol)
        {
            if (outer.Name == name)
                Report(file, "CNJ_TYPE011", $"The class '{name}' is already declared.", type.NameSpan);
        }

        if (scope is null && !(containingType is null ? file.Package.TryAddType(type) : containingType.TryAddNestedType(type)))
            Report(file, "CNJ_TYPE011", $"The class '{name}' is already declared.", type.NameSpan);
        if (containingType is null && (modifiers & DeclarationModifiers.Public) != 0 &&
            file.SyntaxTree.FilePath.EndsWith(".java", StringComparison.Ordinal) && Path.GetFileNameWithoutExtension(file.SyntaxTree.FilePath) != name)
        {
            Report(file, "CNJ_TYPE012", $"The public class '{name}' must be declared in a file named '{name}.java'.", type.NameSpan);
        }

        if (unsupported is not null)
            return;

        DeclareTypes(file, type, syntax.Members);
        if (syntax is EnumDeclarationSyntax enumSyntax)
            DeclareConstantBodies(file, type, enumSyntax);
    }

    private void AddType(FileScope file, SourceTypeSymbol type)
    {
        _types.Add(type);
        _fileByType.Add(type, file);
        compilation.Declarations.DeclaredSymbols[type.Syntax] = type;
    }

    // Declarations

    public void BindDeclarations()
    {
        foreach (FileScope file in _files)
            BindImports(file);

        foreach (SourceTypeSymbol type in _types)
            compilation.SetBinder(type, new Binder(_fileByType[type], type, [], isStatic: false, diagnostics, compilation.Declarations));

        // Names in an extends clause can refer to member types that the outer types inherit
        foreach (SourceTypeSymbol type in _types.OrderBy(GetNestingDepth))
        {
            if (!type.IsUnsupported)
                BindSupertypes(type);
        }

        foreach (SourceTypeSymbol type in _types)
        {
            if (type.IsUnsupported)
                continue;

            CreateHeaderBinder(type).BindTypeParameterBounds((type.Syntax as TypeDeclarationSyntax)?.TypeParameterList);
        }

        // The containing types come first
        foreach (SourceTypeSymbol type in _types)
        {
            for (int i = 0; i < type.OuterTypeParameters.Length; i++)
            {
                foreach (TypeSymbol bound in type.OuterTypeParameters[i].ConstraintTypes)
                    type.TypeParameters[i].AddConstraintType(compilation.Relations.Substitute(bound, type.OuterTypeMap));
            }
        }

        compilation.RunDeferredChecks(isLast: false);
        foreach (SourceTypeSymbol type in _types)
        {
            if (!type.IsUnsupported)
                BindPermittedSubtypes(type);
        }

        foreach (SourceTypeSymbol type in _types)
        {
            if (type.IsUnsupported)
                continue;

            CheckGenericSupertypes(type);
            CheckSealedSupertypes(type);
            BindMembers(type);
        }

        // The type parameters of methods have their bounds now as well
        compilation.RunDeferredChecks(isLast: true);
        CheckStaticImports();
        foreach (SourceTypeSymbol type in _types)
        {
            if (type.IsUnsupported)
                continue;

            foreach (Symbol member in type.GetMembers())
            {
                if (member is SourceMethodSymbol method && !method.IsConstructor)
                    CheckOverrides(type, method);
            }

            if (!type.IsAbstract && type.MetadataType is null)
                CheckImplementations(type);
        }
    }

    private NamedTypeSymbol? _anonymousSupertype;
    private ImmutableArray<TypeSymbol> _anonymousParameters = [];

    ///<summary>Declares a class inside of a method together with its member types</summary>
    ///<returns>The class comes first</returns>
    public static ImmutableArray<SourceTypeSymbol> DeclareLocalType(
        FileScope file, SourceTypeSymbol containing, LocalScope scope, TypeDeclarationSyntax syntax, List<SemanticDiagnostic> diagnostics)
    {
        var binder = new DeclarationsBinder(file.Compilation, diagnostics);
        binder.DeclareType(file, containing, syntax, scope);
        containing.HasLocalTypes = true;
        binder.BindDeclarations();
        return [.. binder._types];
    }

    ///<param name="supertype">The class or the interface in front of the body</param>
    ///<param name="parameters">The parameters of the constructor</param>
    ///<returns>The class comes first</returns>
    public static ImmutableArray<SourceTypeSymbol> DeclareAnonymousType(
        FileScope file, SourceTypeSymbol containing, LocalScope scope, ClassBodySyntax syntax, NamedTypeSymbol supertype, ImmutableArray<TypeSymbol> parameters,
        List<SemanticDiagnostic> diagnostics)
    {
        var binder = new DeclarationsBinder(file.Compilation, diagnostics) { _anonymousSupertype = supertype, _anonymousParameters = parameters };
        var type = new SourceTypeSymbol("", containing, TypeKind.Class, DeclarationModifiers.None, file.SyntaxTree, syntax) { EnclosingScope = scope };
        type.SetTypeParameters(scope.TypeParameters, []);
        binder.AddType(file, type);
        binder.DeclareTypes(file, type, syntax.Members);
        containing.HasLocalTypes = true;
        binder.BindDeclarations();
        return [.. binder._types];
    }

    private static int GetNestingDepth(SourceTypeSymbol type)
    {
        int depth = 0;
        for (Symbol? current = type.ContainingSymbol; current is NamedTypeSymbol; current = current.ContainingSymbol)
            depth++;

        return depth;
    }

    // Imports

    private void BindImports(FileScope file)
    {
        string packageName = TypeFacts.GetFullName(file.Package);
        file.AllOfPackage = packageName.Length == 0 ? compilation.GlobalNamespace : compilation.FindNamespace(packageName);
        if (compilation.FindNamespace("java.lang") is NamespaceSymbol javaLang)
            file.OnDemandImports.Add(javaLang);

        foreach (ImportDeclarationSyntax import in file.SyntaxTree.Root.Imports)
        {
            bool isOnDemand = import.AsteriskToken.Kind != SyntaxKind.None;
            bool isStatic = import.ModifierKeyword.Kind == SyntaxKind.StaticKeyword;
            if (import.ModifierKeyword.Kind != SyntaxKind.None && !isStatic)
            {
                ReportUnsupported(file, "Module imports", import.Name.Span);
                continue;
            }

            NameSyntax name = import.Name;
            string memberName = "";
            if (isStatic && !isOnDemand)
            {
                if (name is not QualifiedNameSyntax qualified)
                {
                    Report(file, "CNJ_IMPORT001", "A static import must name a member of a class.", name.Span);
                    continue;
                }

                name = qualified.Left;
                memberName = qualified.Right.Identifier.ValueText ?? "";
            }

            Symbol? target = ResolveFullName(name);
            if (target is null || target is NamespaceSymbol && (isStatic || !isOnDemand))
            {
                Report(file, "CNJ_IMPORT002", isOnDemand && !isStatic ? $"The package '{GetText(name)}' does not exist." : $"Cannot find class '{GetText(name)}'.", name.Span);
                continue;
            }

            if (target is NamespaceSymbol package)
            {
                file.OnDemandImports.Add(package);
                continue;
            }

            var type = (NamedTypeSymbol)target;
            if (isStatic && isOnDemand)
            {
                file.OnDemandStaticImports.Add(type);
                file.OnDemandImports.Add(type);
            }
            else if (isStatic)
            {
                file.StaticImports.Add((memberName, type));
                _staticImports.Add((file, import, type));
                if ((type.GetTypeMembers(memberName, 0).FirstOrDefault() ?? type.GetTypeMembers(memberName, -1).FirstOrDefault()) is NamedTypeSymbol member)
                    file.ImportedTypes.TryAdd(memberName, member);
            }
            else if (isOnDemand)
                file.OnDemandImports.Add(type);
            else if (!file.ImportedTypes.TryAdd(type.Name, type) && file.ImportedTypes[type.Name] != type)
                Report(file, "CNJ_IMPORT003", $"Another class named '{type.Name}' is already imported.", name.Span);
            else if (file.Package.GetTypeMembers(type.Name, 0).FirstOrDefault() is SourceTypeSymbol declared && declared != type && declared.SyntaxTree == file.SyntaxTree)
                Report(file, "CNJ_IMPORT003", $"The class '{type.Name}' is already declared in this file.", name.Span);
        }
    }

    // An import needs the full name, neither the scope of the file nor supertypes matter
    private Symbol? ResolveFullName(NameSyntax syntax)
    {
        if (syntax is not QualifiedNameSyntax qualified)
        {
            string first = (syntax as SimpleNameSyntax)?.Identifier.ValueText ?? "";
            return compilation.FindNamespace(compilation.GlobalNamespace, first);
        }

        string name = qualified.Right.Identifier.ValueText ?? "";
        return ResolveFullName(qualified.Left) switch
        {
            NamespaceSymbol package => FindType(package.GetTypeMembers(name, 0), package.GetTypeMembers(name, -1)) ?? (Symbol?)compilation.FindNamespace(package, name),
            NamedTypeSymbol type => FindType(type.GetTypeMembers(name, 0), type.GetTypeMembers(name, -1)),
            _ => null,
        };

        static NamedTypeSymbol? FindType(ImmutableArray<NamedTypeSymbol> exact, ImmutableArray<NamedTypeSymbol> generic)
            => exact.FirstOrDefault() ?? generic.FirstOrDefault();
    }

    private static string GetText(NameSyntax syntax) => syntax switch
    {
        QualifiedNameSyntax qualified => GetText(qualified.Left) + "." + qualified.Right.Identifier.ValueText,
        SimpleNameSyntax simple => simple.Identifier.ValueText ?? "",
        _ => "",
    };

    private void CheckStaticImports()
    {
        foreach ((FileScope file, ImportDeclarationSyntax syntax, NamedTypeSymbol type) in _staticImports)
        {
            string name = ((QualifiedNameSyntax)syntax.Name).Right.Identifier.ValueText ?? "";
            TypeSymbol unmapped = compilation.KnownTypes.Unmap(type);
            bool exists = compilation.MemberLookup.FindFields(unmapped, name).Any(static f => f.IsStatic) ||
                compilation.MemberLookup.FindProperty(unmapped, name)?.Property.IsStatic == true ||
                compilation.MemberLookup.FindMethods(unmapped, name).Any(m => !compilation.KnownTypes.IsInstanceMethod(m)) ||
                type.GetTypeMembers(name, 0).Length != 0 || type.GetTypeMembers(name, -1).Length != 0;
            if (!exists)
                Report(file, "CNJ_IMPORT004", $"Cannot find a static member '{name}' in class '{type.Name}'.", syntax.Name.Span);
        }
    }

    // Supertypes

    // The members of the type itself are not in scope in its header
    private Binder CreateHeaderBinder(SourceTypeSymbol type)
        => Binder.CreateHeaderScope(_fileByType[type], type, diagnostics, compilation.Declarations);

    private void BindSupertypes(SourceTypeSymbol type)
    {
        FileScope file = _fileByType[type];
        Binder binder = CreateHeaderBinder(type);
        bool isInterface = TypeFacts.IsInterface(type);
        if (!isInterface)
        {
            type.SetBaseType(type.IsEnumConstantBody ? (NamedTypeSymbol)type.ContainingSymbol!
                : type.IsEnum ? compilation.Relations.Construct(compilation.KnownTypes.Enum, [type])
                : type.IsRecord ? compilation.KnownTypes.Record
                : compilation.KnownTypes.Object);
        }

        if (type.IsAnonymous && _anonymousSupertype is not null)
        {
            var supertype = (NamedTypeSymbol)compilation.Relations.Substitute(_anonymousSupertype, type.OuterTypeMap);
            if (TypeFacts.IsInterface(supertype))
                type.SetInterfaces([supertype]);
            else
                type.SetBaseType(supertype);
        }

        if (type.Syntax is not TypeDeclarationSyntax syntax)
            return;

        binder.BindAnnotations(syntax.Annotations);
        TypeClauseSyntax? interfaces = syntax switch
        {
            InterfaceDeclarationSyntax interfaceSyntax => interfaceSyntax.ExtendsClause,
            EnumDeclarationSyntax enumSyntax => enumSyntax.ImplementsClause,
            RecordDeclarationSyntax recordSyntax => recordSyntax.ImplementsClause,
            _ => ((ClassDeclarationSyntax)syntax).ImplementsClause,
        };
        if (syntax is ClassDeclarationSyntax declaration && declaration.ExtendsClause is not null && declaration.ExtendsClause.Types.Count != 0)
        {
            TypeSyntax baseSyntax = declaration.ExtendsClause.Types[0];
            TypeSymbol baseType = binder.BindType(baseSyntax);
            if (TypeFacts.IsError(baseType))
                type.HasUnknownSupertype = true;
            else if (TypeFacts.IsInterface(baseType))
                Report(file, "CNJ_TYPE020", $"A class cannot extend the interface '{TypeFacts.Display(baseType)}', it can only implement it.", baseSyntax.Span);
            else if (baseType is TypeParameterSymbol || TypeRelations.HasWildcard(baseType))
                Report(file, "CNJ_TYPE032", $"'{TypeFacts.Display(baseType)}' cannot be a supertype, only a class without wildcards can.", baseSyntax.Span);
            else if (TypeRelations.GetDefinition(baseType) is NamedTypeSymbol definition && (definition == compilation.KnownTypes.Enum || definition == compilation.KnownTypes.Record))
                Report(file, "CNJ_TYPE025", $"'{TypeFacts.Display(baseType)}' cannot be extended directly.", baseSyntax.Span);
            else if (baseType is not NamedTypeSymbol baseClass || baseClass.TypeKind != TypeKind.Class || baseClass.IsSealed ||
                baseClass.SpecialType is SpecialType.System_ValueType or SpecialType.System_Enum or SpecialType.System_Array)
                Report(file, "CNJ_TYPE021", $"'{TypeFacts.Display(baseType)}' is final and cannot be extended.", baseSyntax.Span);
            else if (DependsOn(baseClass, type))
                Report(file, "CNJ_TYPE022", $"The inheritance of '{type.Name}' is cyclic.", baseSyntax.Span);
            else if (type.IsValueClass && baseClass != compilation.KnownTypes.Object && !(baseClass.OriginalDefinition is SourceTypeSymbol source && source.IsValueClass))
                Report(file, "CNJ_TYPE035", $"The value class '{type.Name}' cannot extend '{TypeFacts.Display(baseType)}', whose objects have an identity.", baseSyntax.Span);
            else
                type.SetBaseType(baseClass);
        }

        if (interfaces is null)
            return;

        List<TypeSymbol> bound = [];
        foreach (TypeSyntax interfaceSyntax in interfaces.Types)
        {
            TypeSymbol @interface = binder.BindType(interfaceSyntax);
            if (TypeFacts.IsError(@interface))
                type.HasUnknownSupertype = true;
            else if (@interface is TypeParameterSymbol || TypeRelations.HasWildcard(@interface))
                Report(file, "CNJ_TYPE032", $"'{TypeFacts.Display(@interface)}' cannot be a supertype, only an interface without wildcards can.", interfaceSyntax.Span);
            else if (!TypeFacts.IsInterface(@interface))
                Report(file, "CNJ_TYPE023", $"'{TypeFacts.Display(@interface)}' is not an interface.", interfaceSyntax.Span);
            else if (bound.Exists(b => TypeRelations.GetDefinition(b) == TypeRelations.GetDefinition(@interface)))
                Report(file, "CNJ_TYPE024", $"The interface '{TypeFacts.Display(@interface)}' is repeated.", interfaceSyntax.Span);
            else if (DependsOn((NamedTypeSymbol)@interface, type))
                Report(file, "CNJ_TYPE022", $"The inheritance of '{type.Name}' is cyclic.", interfaceSyntax.Span);
            else
                bound.Add(@interface);
        }

        type.SetInterfaces([.. bound]);
    }

    private static bool DependsOn(TypeSymbol type, SourceTypeSymbol other)
    {
        TypeSymbol definition = TypeRelations.GetDefinition(type) ?? type;
        return definition == other || definition.BaseType is not null && DependsOn(definition.BaseType, other) || definition.Interfaces.Any(i => DependsOn(i, other));
    }

    private void CheckGenericSupertypes(SourceTypeSymbol type)
    {
        // The type parameters of a method around the class do not count
        if ((type.EnclosingScope is null ? type.Arity : type.OwnArity) != 0 && compilation.Conversions.IsSubtype(type, compilation.KnownTypes.Throwable))
            Report(_fileByType[type], "CNJ_TYPE033", $"'{type.Name}' cannot have type parameters, because a handler could not tell its instances apart.", type.NameSpan);

        foreach (IGrouping<NamedTypeSymbol?, TypeSymbol> supertypes in compilation.Relations.GetSupertypes(compilation.Relations.GetThisType(type)).GroupBy(TypeRelations.GetDefinition))
        {
            if (supertypes.Take(2).ToArray() is not [TypeSymbol first, TypeSymbol second])
                continue;

            Report(_fileByType[type], "CNJ_TYPE034", $"'{type.Name}' cannot inherit from both '{TypeFacts.Display(first)}' and '{TypeFacts.Display(second)}'.", type.NameSpan);
            type.HasUnknownSupertype = true;
        }
    }

    // Members

    private void BindMembers(SourceTypeSymbol type)
    {
        Binder binder = compilation.GetBinder(type);
        if (type.Syntax is EnumDeclarationSyntax enumSyntax)
            BindEnumConstants(type, binder, enumSyntax);
        ImmutableArray<SourceFieldSymbol> componentFields = type.Syntax is RecordDeclarationSyntax recordSyntax ? BindRecordFields(type, binder, recordSyntax) : [];

        foreach (MemberDeclarationSyntax member in type.MemberDeclarations)
        {
            switch (member)
            {
                case FieldDeclarationSyntax field:
                    BindField(type, binder, field);
                    break;
                case MethodDeclarationSyntax method:
                    BindMethod(type, binder, method);
                    break;
                case ConstructorDeclarationSyntax constructor:
                    BindConstructor(type, binder, constructor);
                    break;
                case CompactConstructorDeclarationSyntax compact:
                    if (type.IsRecord)
                        BindCompactConstructor(type, binder, compact, componentFields);
                    else
                        binder.Report("CNJ_MEMBER001", "Only a record can have a compact constructor.", compact.Identifier.Span);
                    break;
                case InitializerDeclarationSyntax initializer:
                    if (TypeFacts.IsInterface(type))
                        binder.Report("CNJ_MEMBER002", "An interface cannot have initializers.", new TextSpan(initializer.Span.Start, 1));
                    if ((BindModifiers(_fileByType[type], initializer.Modifiers, DeclarationModifiers.Static) & DeclarationModifiers.Static) == 0 && type.IsRecord)
                        binder.Report("CNJ_MEMBER011", "A record cannot have instance initializers.", new TextSpan(initializer.Span.Start, 1));
                    break;
            }
        }

        if (type.IsAnonymous)
        {
            type.AddMember(CreateMethod(
                type, ".ctor", DeclarationModifiers.None, compilation.KnownTypes.Void, [.. _anonymousParameters.Select((p, i) => ($"p{i}", compilation.Relations.Substitute(p, type.OuterTypeMap), false))]));
        }
        else if (type.IsRecord)
            AddRecordMembers(type, binder, componentFields);
        else if (!TypeFacts.IsInterface(type) && type.Syntax is not ClassBodySyntax && !type.GetMembers().Any(static m => m is SourceMethodSymbol method && method.IsConstructor))
        {
            DeclarationModifiers access = type.IsEnum ? DeclarationModifiers.Private : type.Modifiers & DeclarationModifiers.AccessModifiers;
            type.AddMember(CreateMethod(type, ".ctor", access, compilation.KnownTypes.Void, []));
        }
    }

    private void BindField(SourceTypeSymbol type, Binder binder, FieldDeclarationSyntax syntax)
    {
        FileScope file = _fileByType[type];
        bool isInterface = TypeFacts.IsInterface(type);
        DeclarationModifiers modifiers = BindModifiers(file, syntax.Modifiers, isInterface
            ? DeclarationModifiers.Public | DeclarationModifiers.Static | DeclarationModifiers.Final
            : DeclarationModifiers.AccessModifiers | DeclarationModifiers.Static | DeclarationModifiers.Final | DeclarationModifiers.Transient | DeclarationModifiers.Volatile);
        if (type.IsValueClass && (modifiers & DeclarationModifiers.Static) == 0)
            modifiers |= DeclarationModifiers.Final;
        CheckCombination(file, syntax.Modifiers, modifiers, DeclarationModifiers.Final, DeclarationModifiers.Volatile);
        if ((modifiers & DeclarationModifiers.Volatile) != 0)
            ReportUnsupported(file, "Volatile fields", syntax.Declaration.Span);
        if (isInterface)
            modifiers |= DeclarationModifiers.Public | DeclarationModifiers.Static | DeclarationModifiers.Final;
        if (type.IsRecord && (modifiers & DeclarationModifiers.Static) == 0)
            binder.Report("CNJ_MEMBER010", "A record cannot have instance fields besides its components.", syntax.Declaration.Span);

        binder = binder.CreateMemberScope([], (modifiers & DeclarationModifiers.Static) != 0);
        binder.BindAnnotations(syntax.Annotations);
        TypeSymbol fieldType = binder.BindType(syntax.Declaration.Type);
        foreach (VariableDeclaratorSyntax variable in syntax.Declaration.Variables)
        {
            var field = new SourceFieldSymbol(
                type, modifiers, binder.CreateArrayType(fieldType, variable.RankSpecifiers.Count), variable, variable.Identifier, compilation);
            AddField(type, binder, field);
            if (isInterface && variable.Initializer is null && field.Name.Length != 0 && !file.IsImported)
                binder.Report("CNJ_MEMBER004", $"The field '{field.Name}' of an interface must have an initializer.", variable.Identifier.Span);
        }
    }

    private void AddField(SourceTypeSymbol type, Binder binder, SourceFieldSymbol field)
    {
        compilation.Declarations.DeclaredSymbols[field.Syntax] = field;
        // The parser has already reported a missing name
        if (field.Name.Length == 0)
            return;
        if (type.GetMembers().Any(m => m is FieldSymbol && m.Name == field.Name))
            binder.Report("CNJ_MEMBER003", $"The field '{field.Name}' is already declared in '{TypeFacts.Display(type)}'.", field.Identifier.Span);

        type.AddMember(field);
    }

    private void BindMethod(SourceTypeSymbol type, Binder binder, MethodDeclarationSyntax syntax)
    {
        FileScope file = _fileByType[type];
        bool isInterface = TypeFacts.IsInterface(type);
        TextSpan position = syntax.Identifier.Span;
        DeclarationModifiers modifiers = BindModifiers(file, syntax.Modifiers, isInterface
            ? DeclarationModifiers.Public | DeclarationModifiers.Private | DeclarationModifiers.Abstract | DeclarationModifiers.Default |
                DeclarationModifiers.Static | DeclarationModifiers.StrictFp
            : DeclarationModifiers.AccessModifiers | DeclarationModifiers.Abstract | DeclarationModifiers.Static | DeclarationModifiers.Final |
                DeclarationModifiers.Synchronized | DeclarationModifiers.Native | DeclarationModifiers.StrictFp);
        CheckCombination(file, syntax.Modifiers, modifiers, DeclarationModifiers.Abstract, DeclarationModifiers.Private | DeclarationModifiers.Static |
            DeclarationModifiers.Final | DeclarationModifiers.Native | DeclarationModifiers.Synchronized | DeclarationModifiers.StrictFp | DeclarationModifiers.Default);
        CheckCombination(file, syntax.Modifiers, modifiers, DeclarationModifiers.Default, DeclarationModifiers.Private | DeclarationModifiers.Static);

        if (isInterface)
        {
            if ((modifiers & DeclarationModifiers.Private) == 0)
                modifiers |= DeclarationModifiers.Public;
            if ((modifiers & (DeclarationModifiers.Default | DeclarationModifiers.Static | DeclarationModifiers.Private)) == 0)
                modifiers |= DeclarationModifiers.Abstract;
        }

        if ((modifiers & DeclarationModifiers.Synchronized) != 0)
            ReportUnsupported(file, "Synchronized methods", position);
        if ((modifiers & DeclarationModifiers.Native) != 0)
            ReportUnsupported(file, "Native methods", position);
        if (syntax.DefaultValue is not null)
            binder.Report("CNJ_MEMBER005", "Only a member of an annotation type can have a default value.", syntax.DefaultValue.Span);

        var method = new SourceMethodSymbol(syntax.Identifier.ValueText ?? "", type, modifiers, compilation.KnownTypes.Void, isConstructor: false, syntax);
        binder = DeclareTypeParameters(binder, method, syntax.TypeParameterList);
        method.SetReturnType(binder.CreateArrayType(binder.BindType(syntax.ReturnType), syntax.RankSpecifiers.Count));
        BindSignature(binder, method, syntax.ParameterList, syntax.ThrowsClause);

        if (syntax.Body is not null && method.IsAbstract)
            binder.Report("CNJ_MEMBER006", "An abstract method cannot have a body.", position);
        else if (syntax.Body is null && !method.IsAbstract && (modifiers & DeclarationModifiers.Native) == 0 && !file.IsImported)
            binder.Report("CNJ_MEMBER007", $"The method '{method.Name}' must have a body or be abstract.", position);

        AddMethod(type, binder, method);
    }

    private void BindConstructor(SourceTypeSymbol type, Binder binder, ConstructorDeclarationSyntax syntax)
    {
        FileScope file = _fileByType[type];
        DeclarationModifiers modifiers = BindModifiers(file, syntax.Modifiers, type.IsEnum ? DeclarationModifiers.Private : DeclarationModifiers.AccessModifiers);
        if (type.IsEnum)
            modifiers |= DeclarationModifiers.Private;
        if (syntax.Identifier.ValueText != type.Name || type.IsImplicitlyDeclared || type.IsEnumConstantBody || TypeFacts.IsInterface(type))
        {
            binder.Report("CNJ_MEMBER008", "A method must have a return type.", syntax.Identifier.Span);
            return;
        }

        binder.BindAnnotations(syntax.Annotations);
        var constructor = new SourceMethodSymbol(".ctor", type, modifiers, compilation.KnownTypes.Void, isConstructor: true, syntax);
        binder = DeclareTypeParameters(binder, constructor, syntax.TypeParameterList);
        BindSignature(binder, constructor, syntax.ParameterList, syntax.ThrowsClause);
        AddMethod(type, binder, constructor);
    }

    ///<returns>The binder for the signature</returns>
    private static Binder DeclareTypeParameters(Binder binder, SourceMethodSymbol method, TypeParameterListSyntax? syntax)
    {
        method.SetTypeParameters(binder.DeclareTypeParameters(syntax, method));
        Binder scope = binder.CreateMemberScope(method.TypeParameters, method.IsStatic);
        scope.BindTypeParameterBounds(syntax);
        return scope;
    }

    private void BindSignature(Binder binder, SourceMethodSymbol method, ParameterListSyntax syntax, TypeClauseSyntax? throwsClause)
    {
        ImmutableArray<ParameterSymbol>.Builder parameters = ImmutableArray.CreateBuilder<ParameterSymbol>(syntax.Parameters.Count);
        foreach (ParameterSyntax parameterSyntax in syntax.Parameters)
        {
            BindModifiers(binder.File, parameterSyntax.Modifiers, DeclarationModifiers.Final);
            binder.BindAnnotations(parameterSyntax.Annotations);
            bool isVarargs = parameterSyntax.EllipsisToken.Kind != SyntaxKind.None;
            TypeSymbol type = parameterSyntax.Type is null
                ? BoundBadExpression.ErrorType
                : binder.CreateArrayType(binder.BindType(parameterSyntax.Type), parameterSyntax.RankSpecifiers.Count + (isVarargs ? 1 : 0));

            string name = parameterSyntax.Identifier.ValueText ?? "";
            if (name.Length != 0 && parameters.Any(p => p.Name == name))
                binder.Report("CNJ_LOCAL001", $"The variable '{name}' is already declared in this method.", parameterSyntax.Identifier.Span);

            var parameter = new ParameterSymbol(name, method, type, [], isParams: isVarargs);
            compilation.Declarations.DeclaredSymbols[parameterSyntax] = parameter;
            parameters.Add(parameter);
        }

        method.SetParameters(parameters.ToImmutable());
        if (throwsClause is null)
            return;

        List<TypeSymbol> thrownTypes = [];
        foreach (TypeSyntax thrownSyntax in throwsClause.Types)
        {
            TypeSymbol thrown = binder.BindType(thrownSyntax);
            if (TypeFacts.IsError(thrown))
                continue;
            if (!compilation.Conversions.IsSubtype(thrown, compilation.KnownTypes.Throwable))
                binder.Report("CNJ_CONV001", $"'{TypeFacts.Display(thrown)}' cannot be converted to 'Throwable'.", thrownSyntax.Span);
            else
                thrownTypes.Add(thrown);
        }

        method.SetThrownTypes([.. thrownTypes]);
    }

    ///<summary>Creates a member that is not written in source</summary>
    private static SourceMethodSymbol CreateMethod(
        SourceTypeSymbol type, string name, DeclarationModifiers modifiers, TypeSymbol returnType, ImmutableArray<(string Name, TypeSymbol Type, bool IsVarargs)> parameters)
    {
        var method = new SourceMethodSymbol(name, type, modifiers, returnType, isConstructor: name == ".ctor", syntax: null);
        method.SetParameters([.. parameters.Select(p => new ParameterSymbol(p.Name, method, p.Type, [], isParams: p.IsVarargs))]);
        return method;
    }

    private void AddMethod(SourceTypeSymbol type, Binder binder, SourceMethodSymbol method)
    {
        if (method.Syntax is not null)
            compilation.Declarations.DeclaredSymbols[method.Syntax] = method;
        // The parser has already reported a missing name
        if (method.Name.Length == 0)
            return;

        bool hasErrors = method.Parameters.Any(static p => TypeFacts.IsError(p.Type));
        if (!hasErrors && type.GetMembers().OfType<MethodSymbol>().FirstOrDefault(m => m.Name == method.Name && compilation.MemberLookup.HasSameErasure(m, method)) is MethodSymbol clashing)
        {
            string kind = method.IsConstructor ? "constructor" : "method";
            if (compilation.MemberLookup.HasSameSignature(clashing, method))
                binder.Report("CNJ_MEMBER009", $"The {kind} '{Describe(method)}' is already declared in '{TypeFacts.Display(type)}'.", method.NameSpan);
            else
                binder.Report("CNJ_MEMBER015", $"The {kind}s '{Describe(method)}' and '{Describe(clashing)}' are the same after the erasure of their types.", method.NameSpan);
        }

        type.AddMember(method);
    }

    private string Describe(MethodSymbol method)
        => OverloadResolution.Describe(method, compilation.KnownTypes);

    // Inheritance

    private void CheckOverrides(SourceTypeSymbol type, SourceMethodSymbol method)
    {
        Binder binder = compilation.GetBinder(type);
        bool hasOverrideAnnotation = method.Syntax is not null && binder.BindAnnotations(method.Syntax.Annotations);
        bool overrides = type.RecordComponents.Any(c => c.Accessor == method);
        string? unsupported = null;

        if ((method.Modifiers & DeclarationModifiers.Private) == 0)
        {
            foreach (NamedTypeSymbol container in compilation.MemberLookup.GetContainers(compilation.Relations.GetThisType(type)))
            {
                if (container.OriginalDefinition == type)
                    continue;

                foreach (Symbol member in compilation.MemberLookup.GetMembers(container, method.Name))
                {
                    if (member is not MethodSymbol other || !CanOverride(method, other))
                        continue;
                    if (compilation.MemberLookup.IsSubsignature(method, other))
                        CheckOverride(other);
                    else if (compilation.MemberLookup.HasSameErasure(method, other.OriginalDefinition) && !(other.IsStatic && TypeFacts.IsInterface(container)))
                    {
                        binder.Report("CNJ_OVERRIDE007",
                            $"'{Describe(method)}' and '{Describe(other)}' of '{TypeFacts.Display(container)}' are the same after the erasure of their types, but do not override each other.", method.NameSpan);
                    }
                }
            }
        }

        if (method.OverriddenMethod is null && unsupported is not null)
            ReportUnsupported(binder.File, unsupported, method.NameSpan);
        else if (hasOverrideAnnotation && !overrides && !type.HasUnknownSupertype)
            binder.Report("CNJ_OVERRIDE001", $"The method '{Describe(method)}' does not override a method of a supertype.", method.NameSpan);

        void CheckOverride(MethodSymbol other)
        {
            bool isInstance = compilation.KnownTypes.IsInstanceMethod(other);
            string owner = TypeFacts.Display(compilation.KnownTypes.GetDeclaringType(other));
            if (!isInstance && TypeFacts.IsInterface((NamedTypeSymbol)other.ContainingSymbol!))
                return;
            if (method.IsStatic != !isInstance)
            {
                binder.Report("CNJ_OVERRIDE002", method.IsStatic
                    ? $"The static method '{Describe(method)}' cannot override the instance method of '{owner}'."
                    : $"The instance method '{Describe(method)}' cannot override the static method of '{owner}'.", method.NameSpan);
                return;
            }

            MethodSymbol? target = other;
            if (compilation.KnownTypes.IsCompanionInstanceMethod(other))
            {
                target = compilation.KnownTypes.GetVirtualSystemMethod(other);
                if (target is null)
                {
                    unsupported = $"Overrides of '{owner}.{other.Name}'";
                    return;
                }
            }

            overrides |= !method.IsStatic;
            if (target.IsSealed || IsFinalInEnum(type, target) || !method.IsStatic && !target.IsVirtual && !target.IsAbstract && !target.IsOverride)
                binder.Report("CNJ_OVERRIDE003", $"The method '{Describe(method)}' cannot override the final method of '{owner}'.", method.NameSpan);
            else if (GetAccessRank(method.DeclaredAccessibility) < GetAccessRank(target.DeclaredAccessibility))
                binder.Report("CNJ_OVERRIDE004", $"The method '{Describe(method)}' cannot have weaker access than the method of '{owner}'.", method.NameSpan);
            else if (!IsReturnTypeCompatible(method, target))
            {
                binder.Report("CNJ_OVERRIDE005",
                    $"The return type of '{Describe(method)}' is not compatible with '{TypeFacts.Display(target.ReturnType)}' of the method of '{owner}'.", method.NameSpan);
            }
            else if (method.IsStatic || TypeFacts.IsInterface((NamedTypeSymbol)target.ContainingSymbol!))
                return;
            else if (TypeFacts.IsInterface(type))
                method.SetRepeatedObjectMethod(other);
            else
                method.AddOverriddenMethod(target);
        }
    }

    // A package-private method can only be overridden inside of its package
    private static bool CanOverride(SourceMethodSymbol method, MethodSymbol other) => !other.IsConstructor && other.DeclaredAccessibility switch
    {
        Accessibility.Private => false,
        Accessibility.Internal or Accessibility.ProtectedAndInternal => !other.IsFromMetadata && MemberLookup.GetSourcePackage(method) == MemberLookup.GetSourcePackage(other),
        _ => true,
    };

    private static int GetAccessRank(Accessibility accessibility) => accessibility switch
    {
        Accessibility.Private => 0,
        Accessibility.Internal => 1,
        Accessibility.Protected or Accessibility.ProtectedOrInternal or Accessibility.ProtectedAndInternal => 2,
        _ => 3,
    };

    private bool IsReturnTypeCompatible(MethodSymbol method, MethodSymbol overridden)
    {
        TypeRelations relations = compilation.Relations;
        TypeSymbol type = method.ReturnType;
        TypeSymbol overriddenType = overridden.ReturnType;
        if (method.TypeParameters.Length == overridden.TypeParameters.Length)
            overriddenType = relations.Substitute(overriddenType, overridden.TypeParameters, method.TypeParameters);
        if (type == overriddenType || TypeFacts.IsError(type) || TypeFacts.IsError(overriddenType))
            return true;

        return relations.IsSubtype(type, overriddenType) || relations.IsUncheckedSubtype(type, overriddenType) ||
            !compilation.MemberLookup.HasSameSignature(method, overridden) && relations.IsSubtype(type, relations.Erase(overriddenType));
    }

    private void CheckImplementations(SourceTypeSymbol type)
    {
        if (type.HasUnknownSupertype)
            return;

        ImmutableArray<NamedTypeSymbol> containers = compilation.MemberLookup.GetContainers(compilation.Relations.GetThisType(type));
        foreach (NamedTypeSymbol container in containers)
        {
            // A class of a library implements its interfaces itself, also in ways that Java cannot express
            if (TypeFacts.IsInterface(container) && containers.Any(c => c.OriginalDefinition is not SourceTypeSymbol && !TypeFacts.IsInterface(c) && compilation.Relations.IsSubtype(c, container)))
                continue;

            foreach (MethodSymbol method in compilation.MemberLookup.GetMethods(container))
            {
                if (!method.IsAbstract || method.IsStatic || FindImplementation(containers, method) is MethodSymbol implementation && IsValidImplementation(implementation, method))
                    continue;

                if (type.IsEnum && type.GetNestedTypes().Count(static t => t is SourceTypeSymbol nested && nested.IsEnumConstantBody) is int bodies && bodies != 0 && bodies == type.EnumConstants.Length)
                {
                    type.MakeAbstract();
                    return;
                }

                compilation.GetBinder(type).Report("CNJ_OVERRIDE006",
                    $"'{TypeFacts.Display(type)}' is not abstract and does not implement '{Describe(method)}' of '{TypeFacts.Display(container)}'.", type.NameSpan);
                return;
            }
        }

        // A method of the type itself was checked together with its other overridden methods
        bool IsValidImplementation(MethodSymbol implementation, MethodSymbol method)
            => implementation.ContainingSymbol == type ||
                GetAccessRank(implementation.DeclaredAccessibility) >= GetAccessRank(method.DeclaredAccessibility) && IsReturnTypeCompatible(implementation, method);
    }

    private MethodSymbol? FindImplementation(ImmutableArray<NamedTypeSymbol> containers, MethodSymbol method)
    {
        foreach (NamedTypeSymbol container in containers)
        {
            foreach (Symbol member in compilation.MemberLookup.GetMembers(container, method.Name))
            {
                if (member is not MethodSymbol candidate || !compilation.KnownTypes.IsInstanceMethod(candidate) || !compilation.MemberLookup.IsSubsignature(candidate, method))
                    continue;
                if (!TypeFacts.IsInterface(container))
                    return candidate.IsAbstract ? null : candidate;
                if (!candidate.IsAbstract && compilation.Conversions.IsSubtype(container, (NamedTypeSymbol)method.ContainingSymbol!))
                    return candidate;
            }
        }

        return null;
    }

    // Modifiers

    private DeclarationModifiers BindModifiers(FileScope file, SyntaxTokenList tokens, DeclarationModifiers allowed)
    {
        DeclarationModifiers modifiers = DeclarationModifiers.None;
        foreach (SyntaxToken token in tokens)
        {
            DeclarationModifiers modifier = GetModifier(token);
            if ((modifier & allowed) == 0)
                Report(file, "CNJ_MODIFIER001", $"The modifier '{token.GetText(file.SyntaxTree.Text)}' is not allowed here.", token.Span);
            else if ((modifiers & modifier) != 0)
                Report(file, "CNJ_MODIFIER002", $"The modifier '{token.GetText(file.SyntaxTree.Text)}' is repeated.", token.Span);
            else if ((modifier & DeclarationModifiers.AccessModifiers) != 0 && (modifiers & DeclarationModifiers.AccessModifiers) != 0)
                Report(file, "CNJ_MODIFIER003", "Only one access modifier is allowed.", token.Span);
            else
                modifiers |= modifier;
        }

        return modifiers;
    }

    private void CheckCombination(FileScope file, SyntaxTokenList tokens, DeclarationModifiers modifiers, DeclarationModifiers first, DeclarationModifiers others)
    {
        if ((modifiers & first) == 0 || (modifiers & others) == 0)
            return;

        SyntaxToken token = tokens.First(t => (GetModifier(t) & others) != 0);
        Report(file, "CNJ_MODIFIER004", $"The modifier '{token.GetText(file.SyntaxTree.Text)}' cannot be combined with '{(first == DeclarationModifiers.NonSealed ? "non-sealed" : first.ToString().ToLowerInvariant())}'.", token.Span);
    }

    internal static DeclarationModifiers GetModifier(SyntaxToken token) => (token.Kind == SyntaxKind.IdentifierToken ? token.ContextualKind : token.Kind) switch
    {
        SyntaxKind.PublicKeyword => DeclarationModifiers.Public,
        SyntaxKind.ProtectedKeyword => DeclarationModifiers.Protected,
        SyntaxKind.PrivateKeyword => DeclarationModifiers.Private,
        SyntaxKind.AbstractKeyword => DeclarationModifiers.Abstract,
        SyntaxKind.StaticKeyword => DeclarationModifiers.Static,
        SyntaxKind.FinalKeyword => DeclarationModifiers.Final,
        SyntaxKind.TransientKeyword => DeclarationModifiers.Transient,
        SyntaxKind.VolatileKeyword => DeclarationModifiers.Volatile,
        SyntaxKind.SynchronizedKeyword => DeclarationModifiers.Synchronized,
        SyntaxKind.NativeKeyword => DeclarationModifiers.Native,
        SyntaxKind.StrictFpKeyword => DeclarationModifiers.StrictFp,
        SyntaxKind.DefaultKeyword => DeclarationModifiers.Default,
        SyntaxKind.SealedKeyword => DeclarationModifiers.Sealed,
        SyntaxKind.NonSealedKeyword => DeclarationModifiers.NonSealed,
        SyntaxKind.ValueKeyword => DeclarationModifiers.Value,
        _ => DeclarationModifiers.None,
    };

    // Entry point

    ///<summary>Finds the main method like the launcher does, one with an argument array goes first in a class</summary>
    public (SourceTypeSymbol? Type, MethodSymbol? Method) FindEntryPoint()
    {
        foreach (SourceTypeSymbol type in _types)
        {
            if (type.IsUnsupported || type.MetadataType is not null)
                continue;

            MethodSymbol? main = FindMain(type);
            if (main is not null)
                return (type, main);
            if (type.IsImplicitlyDeclared)
                Report(_fileByType[type], "CNJ_TYPE013", "A file with methods or fields outside of a class must declare 'void main()' or 'void main(String[])'.", type.NameSpan);
        }

        return (null, null);
    }

    private MethodSymbol? FindMain(SourceTypeSymbol type)
    {
        MethodSymbol? withoutParameters = null;
        foreach (MethodSymbol method in compilation.MemberLookup.FindMethods(type, "main"))
        {
            if (method.IsFromMetadata || method.IsAbstract || method.DeclaredAccessibility == Accessibility.Private || !TypeFacts.IsVoid(method.ReturnType))
                continue;
            if (!method.IsStatic && (type.IsAbstract || type.HasOuterInstance || !HasLaunchConstructor(type)))
                continue;
            if (method.Parameters.Length == 0)
                withoutParameters = method;
            else if (method.Parameters.Length == 1 && method.Parameters[0].Type is ArrayTypeSymbol array && TypeFacts.IsString(array.ElementType))
                return method;
        }

        return withoutParameters;
    }

    private static bool HasLaunchConstructor(SourceTypeSymbol type) => type.GetMembers().Any(static m =>
        m is SourceMethodSymbol method && method.IsConstructor && method.Parameters.IsEmpty && method.DeclaredAccessibility != Accessibility.Private);

    // Diagnostics

    private void Report(FileScope file, string id, string message, TextSpan position)
        => diagnostics.Add(new SemanticDiagnostic(id, message, file.SyntaxTree, position));

    private void ReportUnsupported(FileScope file, string feature, TextSpan position)
        => Report(file, "CNJ_UNSUPPORTED", $"{feature} are not supported yet.", position);
}
