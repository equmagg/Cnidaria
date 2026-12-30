using System;
using System.Collections.Generic;
using System.Linq;
using Cnidaria.Cs;

namespace Cnidaria.Java;

internal sealed partial class DeclarationsBinder
{
    ///<summary>Declares the types of the Java modules among the references, a type of the source hides one with the same name</summary>
    public void DeclareImportedTypes()
    {
        foreach (EcmaMetadata module in compilation.Options.References)
        {
            for (int row = 1; row <= module.GetRowCount(MetadataTableKind.TypeDef); row++)
            {
                if (FindDeclaration(module, row) is not string text)
                    continue;

                SyntaxTree tree = SyntaxTree.ParseText(text, module.ModuleName);
                if (!tree.Diagnostics.IsEmpty)
                    throw new BadImageFormatException($"The Java declarations of the module '{module.ModuleName}' cannot be read.");

                TypeDefRow type = module.GetTypeDef(row);
                NamedTypeSymbol metadataType = FindMetadataType(module.GetString(type.Namespace), module.GetString(type.Name));
                SourceNamespaceSymbol package = tree.Root.Package is PackageDeclarationSyntax declaration ? DeclarePackage(compilation.SourceNamespace, declaration.Name) : compilation.SourceNamespace;
                if (package.GetTypeMembers(metadataType.Name, 0).Length != 0)
                    continue;

                var file = new FileScope(compilation, tree, package) { IsImported = true };
                _files.Add(file);
                DeclareType(file, package, (TypeDeclarationSyntax)tree.Root.Members[0], metadataType: metadataType);
            }
        }
    }

    private static string? FindDeclaration(EcmaMetadata module, int typeRow)
    {
        (int start, int end) = module.GetCustomAttributeRange(MetadataToken.Make(MetadataToken.TypeDef, typeRow));
        for (int row = start; row < end; row++)
        {
            CustomAttributeRow attribute = module.GetCustomAttribute(row);
            if (module.IsAttribute(attribute.ConstructorToken, "Cnidaria.Java.Runtime", "DeclarationAttribute"))
                return new CustomAttributeBlobReader(module.GetBlob(attribute.Value)).ReadSerString();
        }

        return null;
    }

    private NamedTypeSymbol FindMetadataType(string @namespace, string name)
    {
        NamespaceSymbol current = compilation.TypeManager.CoreGlobalNamespace;
        foreach (string part in @namespace.Split('.', StringSplitOptions.RemoveEmptyEntries))
            current = current.GetNamespaceMembers().First(n => n.Name == part);

        return FindMetadataType(current, name.Split('`')[0]) ?? throw new BadImageFormatException($"The type '{name}' is missing.");
    }

    private static NamedTypeSymbol? FindMetadataType(NamespaceSymbol @namespace, string name) => @namespace.GetTypeMembers(name, -1).FirstOrDefault(static t => t.IsFromMetadata);

    // A type inside of a generic one is next to it in metadata
    private static NamedTypeSymbol FindNestedMetadataType(NamedTypeSymbol outer, string name)
        => outer.GetTypeMembers(name, -1).FirstOrDefault() ?? outer.ContainingSymbol switch
        {
            NamedTypeSymbol container => container.GetTypeMembers($"{outer.Name}${name}", -1).FirstOrDefault(),
            NamespaceSymbol @namespace => FindMetadataType(@namespace, $"{outer.Name}${name}"),
            _ => null,
        } ?? throw new BadImageFormatException($"The type '{outer.Name}.{name}' is missing.");
}
