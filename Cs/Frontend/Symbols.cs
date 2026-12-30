using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using System.Text;

namespace Cnidaria.Cs
{
    /// <summary>Specifies the calling convention of a function pointer type</summary>
    public enum FunctionPointerCallingConvention : byte
    {
        Managed,
        Unmanaged,
        Cdecl,
        Stdcall,
        Thiscall,
        Fastcall
    }

    /// <summary>Specifies by-reference behavior for a function pointer parameter or return</summary>
    public enum FunctionPointerRefKind : byte
    {
        None,
        Ref,
        Out,
        In,
        RefReadOnly
    }

    /// <summary>Describes one parameter in a function pointer signature</summary>
    public readonly struct FunctionPointerParameter
    {
        public TypeSymbol Type { get; }
        public FunctionPointerRefKind RefKind { get; }

        public FunctionPointerParameter(TypeSymbol type, FunctionPointerRefKind refKind)
        {
            Type = type;
            RefKind = refKind;
        }
    }
    /// <summary>Identifies the declaration targeted by an attribute</summary>
    public enum AttributeApplicationTarget : byte
    {
        Default = 0,
        Assembly,
        Module,
        Class,
        Struct,
        Enum,
        Constructor,
        Method,
        Property,
        Field,
        Event,
        Interface,
        Parameter,
        Delegate,
        ReturnValue,
        GenericParameter,
        Unknown
    }
    /// <summary>Describes the declared accessibility of a symbol</summary>
    public enum Accessibility : byte
    {
        NotApplicable = 0,
        Private,
        Protected,
        Internal,
        ProtectedOrInternal,   // protected internal
        ProtectedAndInternal,  // private protected
        Public
    }
    /// <summary>Pairs a compile-time value with its resolved type</summary>
    public readonly struct TypedConstant
    {
        public TypeSymbol Type { get; }
        public object? Value { get; }

        public TypedConstant(TypeSymbol type, object? value)
        {
            Type = type;
            Value = value;
        }
    }
    /// <summary>Describes one named argument in an attribute application</summary>
    public readonly struct AttributeNamedArgumentData
    {
        public string Name { get; }
        /// <summary>Target field or property</summary>
        public Symbol Member { get; }
        public TypedConstant Value { get; }

        public AttributeNamedArgumentData(string name, Symbol member, TypedConstant value)
        {
            Name = name;
            Member = member;
            Value = value;
        }
    }
    /// <summary>Represents a bound attribute application</summary>
    public sealed class AttributeData
    {
        public NamedTypeSymbol AttributeClass { get; }
        public MethodSymbol Constructor { get; }
        public ImmutableArray<TypedConstant> ConstructorArguments { get; }
        public ImmutableArray<AttributeNamedArgumentData> NamedArguments { get; }
        public AttributeApplicationTarget Target { get; }

        public AttributeData(
            NamedTypeSymbol attributeClass,
            MethodSymbol constructor,
            ImmutableArray<TypedConstant> constructorArguments,
            ImmutableArray<AttributeNamedArgumentData> namedArguments,
            AttributeApplicationTarget target)
        {
            AttributeClass = attributeClass;
            Constructor = constructor;
            ConstructorArguments = constructorArguments.IsDefault ? ImmutableArray<TypedConstant>.Empty : constructorArguments;
            NamedArguments = namedArguments.IsDefault ? ImmutableArray<AttributeNamedArgumentData>.Empty : namedArguments;
            Target = target;
        }
    }
    /// <summary>Stores native import metadata for a method</summary>
    public sealed class DllImportData
    {
        public string ModuleName { get; }
        public string EntryPointName { get; }
        public System.Runtime.InteropServices.CharSet CharacterSet { get; }
        public System.Runtime.InteropServices.CallingConvention CallingConvention { get; }
        public bool ExactSpelling { get; }
        public bool SetLastError { get; }
        public bool BestFitMapping { get; }
        public bool PreserveSig { get; }
        public bool ThrowOnUnmappableCharacter { get; }
        // The native callee neither blocks nor calls back, so the GC cannot run while it does
        public bool SuppressGCTransition { get; }
        // [return: MarshalAs(UnmanagedType.Bool)]: the native callee returns 32 bits, any non-zero value of which is true
        public bool ReturnsNativeBool { get; }

        public DllImportData(
            string moduleName,
            string entryPointName,
            System.Runtime.InteropServices.CharSet characterSet,
            System.Runtime.InteropServices.CallingConvention callingConvention,
            bool exactSpelling,
            bool setLastError,
            bool bestFitMapping,
            bool preserveSig,
            bool throwOnUnmappableCharacter,
            bool suppressGCTransition,
            bool returnsNativeBool)
        {
            ModuleName = moduleName ?? string.Empty;
            EntryPointName = entryPointName ?? string.Empty;
            CharacterSet = characterSet;
            CallingConvention = callingConvention;
            ExactSpelling = exactSpelling;
            SetLastError = setLastError;
            BestFitMapping = bestFitMapping;
            PreserveSig = preserveSig;
            ThrowOnUnmappableCharacter = throwOnUnmappableCharacter;
            SuppressGCTransition = suppressGCTransition;
            ReturnsNativeBool = returnsNativeBool;
        }
    }
    /// <summary>Encodes native import metadata as ECMA-335 PInvokeAttributes</summary>
    internal static class PInvokeMetadataFlags
    {
        private const ushort NoMangle = 0x0001;
        private const ushort CharSetMask = 0x0006;
        private const ushort BestFitEnabled = 0x0010;
        private const ushort BestFitDisabled = 0x0020;
        private const ushort SupportsLastError = 0x0040;
        private const ushort CallConvMask = 0x0700;
        private const ushort ThrowOnUnmappableEnabled = 0x1000;
        private const ushort ThrowOnUnmappableDisabled = 0x2000;

        public static ushort Encode(DllImportData data)
        {
            int flags = data.CharacterSet switch
            {
                System.Runtime.InteropServices.CharSet.Ansi => 0x0002,
                System.Runtime.InteropServices.CharSet.Unicode => 0x0004,
                System.Runtime.InteropServices.CharSet.Auto => 0x0006,
                _ => 0,
            };
            flags |= ((int)data.CallingConvention << 8) & CallConvMask;
            if (data.ExactSpelling) flags |= NoMangle;
            if (data.SetLastError) flags |= SupportsLastError;
            flags |= data.BestFitMapping ? BestFitEnabled : BestFitDisabled;
            flags |= data.ThrowOnUnmappableCharacter ? ThrowOnUnmappableEnabled : ThrowOnUnmappableDisabled;
            return (ushort)flags;
        }

        public static DllImportData Decode(string moduleName, string entryPointName, ushort flags, bool preserveSig, bool suppressGCTransition, bool returnsNativeBool)
        {
            var charSet = (flags & CharSetMask) switch
            {
                0x0002 => System.Runtime.InteropServices.CharSet.Ansi,
                0x0004 => System.Runtime.InteropServices.CharSet.Unicode,
                0x0006 => System.Runtime.InteropServices.CharSet.Auto,
                _ => System.Runtime.InteropServices.CharSet.None,
            };
            int callingConvention = (flags & CallConvMask) >> 8;
            return new DllImportData(
                moduleName,
                entryPointName,
                charSet,
                callingConvention == 0 ? System.Runtime.InteropServices.CallingConvention.Winapi : (System.Runtime.InteropServices.CallingConvention)callingConvention,
                (flags & NoMangle) != 0,
                (flags & SupportsLastError) != 0,
                (flags & BestFitDisabled) == 0,
                preserveSig,
                (flags & ThrowOnUnmappableEnabled) != 0,
                suppressGCTransition,
                returnsNativeBool);
        }
    }
    /// <summary>Defines serialized metadata bits shared by symbol readers and writers</summary>
    internal static class MetadataFlagBits
    {
        public const ushort NoInlining = 0x0008;
        public const ushort AggressiveInlining = 0x0100;
        public const ushort InternalCall = 0x1000;
        public const ushort Async = 0x2000;
        public const ushort PreserveSig = 0x0080;
        public const ushort Extern = 0x0010;
    }
    /// <summary>Reads method behavior encoded by recognized attributes</summary>
    internal static class MethodAttributeFacts
    {
        public static ushort GetMethodImplFlags(MethodSymbol method)
        {
            if (method is null)
                return 0;

            var attrs = method.OriginalDefinition.GetAttributes();
            for (int i = 0; i < attrs.Length; i++)
            {
                var attr = attrs[i];
                if (!IsAttribute(attr, "System.Runtime.CompilerServices", "MethodImplAttribute"))
                    continue;

                if (TryGetUInt16(attr, out var flags))
                    return method.IsAsync ? (ushort)(flags | MetadataFlagBits.Async) : flags;
            }

            return method.IsAsync ? MetadataFlagBits.Async : (ushort)0;
        }
        public static bool HasInternalCall(MethodSymbol method)
            => (GetMethodImplFlags(method) & MetadataFlagBits.InternalCall) != 0;
        public static bool HasNoInlining(MethodSymbol method)
            => (GetMethodImplFlags(method) & MetadataFlagBits.NoInlining) != 0;
        public static bool HasAggressiveInlining(MethodSymbol method)
            => (GetMethodImplFlags(method) & MetadataFlagBits.AggressiveInlining) != 0;
        public static DllImportData? GetDllImportData(MethodSymbol method)
        {
            if (method is null)
                return null;

            var definition = method.OriginalDefinition;
            var attrs = definition.GetAttributes();
            for (int i = 0; i < attrs.Length; i++)
            {
                var attr = attrs[i];
                // LibraryImport shares the fields that matter once there is nothing to marshal
                if (!IsAttribute(attr, "System.Runtime.InteropServices", "DllImportAttribute") &&
                    !IsAttribute(attr, "System.Runtime.InteropServices", "LibraryImportAttribute"))
                {
                    continue;
                }

                string moduleName = string.Empty;
                if (!attr.ConstructorArguments.IsDefaultOrEmpty && attr.ConstructorArguments[0].Value is string module)
                    moduleName = module;

                string entryPointName = definition.Name;
                var characterSet = System.Runtime.InteropServices.CharSet.None;
                var callingConvention = System.Runtime.InteropServices.CallingConvention.Winapi;
                bool exactSpelling = false;
                bool setLastError = false;
                bool bestFitMapping = false;
                bool preserveSig = true;
                bool throwOnUnmappableCharacter = false;

                var named = attr.NamedArguments;
                for (int j = 0; j < named.Length; j++)
                {
                    var argument = named[j];
                    switch (argument.Name)
                    {
                        case "EntryPoint":
                            if (argument.Value.Value is string entryPoint && entryPoint.Length != 0)
                                entryPointName = entryPoint;
                            break;
                        case "CharSet":
                            if (TryConvertToInt32(argument.Value.Value, out int charSetValue))
                                characterSet = (System.Runtime.InteropServices.CharSet)charSetValue;
                            break;
                        case "CallingConvention":
                            if (TryConvertToInt32(argument.Value.Value, out int callingConventionValue))
                                callingConvention = (System.Runtime.InteropServices.CallingConvention)callingConventionValue;
                            break;
                        case "ExactSpelling":
                            if (argument.Value.Value is bool exact)
                                exactSpelling = exact;
                            break;
                        case "SetLastError":
                            if (argument.Value.Value is bool lastError)
                                setLastError = lastError;
                            break;
                        case "BestFitMapping":
                            if (argument.Value.Value is bool bestFit)
                                bestFitMapping = bestFit;
                            break;
                        case "PreserveSig":
                            if (argument.Value.Value is bool preserve)
                                preserveSig = preserve;
                            break;
                        case "ThrowOnUnmappableChar":
                            if (argument.Value.Value is bool throwOnUnmappable)
                                throwOnUnmappableCharacter = throwOnUnmappable;
                            break;
                    }
                }

                return new DllImportData(
                    moduleName,
                    entryPointName,
                    characterSet,
                    callingConvention,
                    exactSpelling,
                    setLastError,
                    bestFitMapping,
                    preserveSig,
                    throwOnUnmappableCharacter,
                    HasAttribute(definition, "System.Runtime.InteropServices", "SuppressGCTransitionAttribute"),
                    HasBoolReturnMarshalling(definition));
            }

            return null;
        }

        private static bool HasBoolReturnMarshalling(MethodSymbol definition)
        {
            foreach (AttributeData attribute in definition.GetAttributes())
            {
                if (attribute.Target == AttributeApplicationTarget.ReturnValue && TryGetMarshalAsType(attribute, out int unmanagedType))
                    return unmanagedType == (int)System.Runtime.InteropServices.UnmanagedType.Bool;
            }

            return false;
        }

        internal static bool TryGetMarshalAsType(AttributeData attribute, out int unmanagedType)
        {
            unmanagedType = 0;
            return IsAttribute(attribute, "System.Runtime.InteropServices", "MarshalAsAttribute") &&
                !attribute.ConstructorArguments.IsDefaultOrEmpty &&
                TryConvertToInt32(attribute.ConstructorArguments[0].Value, out unmanagedType);
        }

        internal static bool TryGetStructLayout(ImmutableArray<AttributeData> attributes, out int layoutKind, out int pack, out int size)
        {
            pack = 0;
            size = 0;
            foreach (AttributeData attribute in attributes)
            {
                if (!IsAttribute(attribute, "System.Runtime.InteropServices", "StructLayoutAttribute") ||
                    attribute.ConstructorArguments.IsDefaultOrEmpty ||
                    !TryConvertToInt32(attribute.ConstructorArguments[0].Value, out layoutKind))
                {
                    continue;
                }

                foreach (AttributeNamedArgumentData argument in attribute.NamedArguments)
                {
                    if (argument.Name == "Pack")
                        TryConvertToInt32(argument.Value.Value, out pack);
                    else if (argument.Name == "Size")
                        TryConvertToInt32(argument.Value.Value, out size);
                }
                return true;
            }

            layoutKind = 0;
            return false;
        }

        internal static bool TryGetFieldOffset(ImmutableArray<AttributeData> attributes, out int offset)
        {
            foreach (AttributeData attribute in attributes)
            {
                if (IsAttribute(attribute, "System.Runtime.InteropServices", "FieldOffsetAttribute") &&
                    !attribute.ConstructorArguments.IsDefaultOrEmpty &&
                    TryConvertToInt32(attribute.ConstructorArguments[0].Value, out offset))
                {
                    return true;
                }
            }

            offset = 0;
            return false;
        }

        internal static bool IsLayoutPseudoAttribute(AttributeData attribute)
            => IsAttribute(attribute, "System.Runtime.InteropServices", "StructLayoutAttribute") ||
               IsAttribute(attribute, "System.Runtime.InteropServices", "FieldOffsetAttribute");

        // The attribute also covers what is nested in the member or type it is on
        public static bool SkipsLocalsInit(MethodSymbol method)
        {
            for (Symbol? symbol = method; symbol is MethodSymbol or NamedTypeSymbol; symbol = symbol.ContainingSymbol)
            {
                foreach (AttributeData attribute in symbol.GetAttributes())
                {
                    if (IsAttribute(attribute, "System.Runtime.CompilerServices", "SkipLocalsInitAttribute"))
                        return true;
                }
            }

            return false;
        }

        public static bool HasIntrinsic(MethodSymbol method)
            => HasAttribute(method, "System.Runtime.CompilerServices", "IntrinsicAttribute");
        public static bool HasAttribute(MethodSymbol method, string @namespace, string name)
        {
            if (method is null)
                return false;

            var attrs = method.OriginalDefinition.GetAttributes();
            for (int i = 0; i < attrs.Length; i++)
            {
                if (IsAttribute(attrs[i], @namespace, name))
                    return true;
            }

            return false;
        }

        internal static bool IsAttribute(AttributeData attr, string @namespace, string name)
        {
            var attrClass = attr.AttributeClass;
            if (attrClass.Name != name)
                return false;

            if (attrClass.ContainingSymbol is not NamespaceSymbol ns)
                return false;

            return GetNamespaceFullName(ns) == @namespace;
        }

        private static string GetNamespaceFullName(NamespaceSymbol ns)
        {
            if (ns.IsGlobalNamespace)
                return string.Empty;

            var parts = new Stack<string>();
            Symbol? cur = ns;
            while (cur is NamespaceSymbol curNs && !curNs.IsGlobalNamespace)
            {
                parts.Push(curNs.Name);
                cur = curNs.ContainingSymbol;
            }

            return string.Join(".", parts);
        }

        private static bool TryGetUInt16(AttributeData attr, out ushort value)
        {
            value = 0;
            var args = attr.ConstructorArguments;
            if (args.IsDefaultOrEmpty)
                return true;

            return TryConvertToUInt16(args[0].Value, out value);
        }

        private static bool TryConvertToInt32(object? value, out int result)
        {
            switch (value)
            {
                case byte v: result = v; return true;
                case sbyte v: result = v; return true;
                case short v: result = v; return true;
                case ushort v: result = v; return true;
                case int v: result = v; return true;
                case uint v: result = unchecked((int)v); return true;
                case long v: result = unchecked((int)v); return true;
                case ulong v: result = unchecked((int)v); return true;
                case Enum e: result = Convert.ToInt32(e); return true;
                default: result = 0; return false;
            }
        }

        private static bool TryConvertToUInt16(object? value, out ushort result)
        {
            switch (value)
            {
                case null:
                    result = 0;
                    return false;
                case byte v:
                    result = v;
                    return true;
                case sbyte v:
                    result = unchecked((ushort)v);
                    return true;
                case short v:
                    result = unchecked((ushort)v);
                    return true;
                case ushort v:
                    result = v;
                    return true;
                case int v:
                    result = unchecked((ushort)v);
                    return true;
                case uint v:
                    result = unchecked((ushort)v);
                    return true;
                case long v:
                    result = unchecked((ushort)v);
                    return true;
                case ulong v:
                    result = unchecked((ushort)v);
                    return true;
                case Enum e:
                    result = Convert.ToUInt16(e);
                    return true;
                default:
                    result = 0;
                    return false;
            }
        }
    }


    /// <summary>Recognizes inline-array types and extracts their element layout</summary>
    internal static class InlineArrayFacts
    {
        /// <summary>Describes the resolved layout of an inline-array type</summary>
        internal readonly struct InlineArrayInfo
        {
            public NamedTypeSymbol Type { get; }
            public int Length { get; }
            public FieldSymbol ElementField { get; }
            public TypeSymbol ElementType => ElementField.Type;

            public InlineArrayInfo(NamedTypeSymbol type, int length, FieldSymbol elementField)
            {
                Type = type;
                Length = length;
                ElementField = elementField;
            }
        }
        public static bool TryGetInfo(TypeSymbol type, out InlineArrayInfo info)
        {
            info = default;
            if (type is not NamedTypeSymbol nt)
                return false;

            if (!TryGetLength(nt, out int length))
                return false;

            if (!TryGetElementField(nt, out var field))
                return false;

            info = new InlineArrayInfo(nt, length, field);
            return true;
        }

        public static bool TryGetLength(NamedTypeSymbol type, out int length)
        {
            length = 0;
            var attrs = type.OriginalDefinition.GetAttributes();
            for (int i = 0; i < attrs.Length; i++)
            {
                var attr = attrs[i];
                if (!IsInlineArrayAttribute(attr))
                    continue;

                var args = attr.ConstructorArguments;
                if (args.Length == 1 && args[0].Value is int value)
                {
                    length = value;
                    return true;
                }

                return false;
            }

            return false;
        }

        public static bool TryGetElementField(NamedTypeSymbol type, out FieldSymbol field)
        {
            field = null!;
            var members = type.GetMembers();
            for (int i = 0; i < members.Length; i++)
            {
                if (members[i] is not FieldSymbol f || f.IsStatic || f.IsConst)
                    continue;

                if (field is not null)
                {
                    field = null!;
                    return false;
                }

                field = f;
            }

            return field is not null;
        }

        public static bool IsInlineArrayAttribute(AttributeData attr)
        {
            var attrClass = attr.AttributeClass;
            if (attrClass.Name != "InlineArrayAttribute")
                return false;

            if (attrClass.ContainingSymbol is not NamespaceSymbol ns)
                return false;

            return GetNamespaceFullName(ns) == "System.Runtime.CompilerServices";
        }

        private static string GetNamespaceFullName(NamespaceSymbol ns)
        {
            if (ns.IsGlobalNamespace)
                return string.Empty;

            var parts = new Stack<string>();
            Symbol? cur = ns;
            while (cur is NamespaceSymbol curNs && !curNs.IsGlobalNamespace)
            {
                parts.Push(curNs.Name);
                cur = curNs.ContainingSymbol;
            }

            return string.Join(".", parts);
        }
    }

    /// <summary>Base abstraction for a named semantic entity</summary>
    public abstract class Symbol
    {
        public abstract SymbolKind Kind { get; }
        public abstract string Name { get; }
        public abstract Symbol? ContainingSymbol { get; }
        public abstract ImmutableArray<Location> Locations { get; }
        public virtual Accessibility DeclaredAccessibility => Accessibility.NotApplicable;
        /// <summary>Accessibility written to metadata, wider where a language permits more access than the runtime does</summary>
        internal virtual Accessibility MetadataAccessibility => DeclaredAccessibility;
        public virtual ImmutableArray<SyntaxReference> DeclaringSyntaxReferences => ImmutableArray<SyntaxReference>.Empty;
        public virtual ImmutableArray<AttributeData> GetAttributes() => ImmutableArray<AttributeData>.Empty;
        public virtual bool IsFromMetadata => false;
        public override string ToString() => $"{Kind} {Name}";
    }
    /// <summary>Represents a namespace and its nested namespaces and types</summary>
    public abstract class NamespaceSymbol : Symbol
    {
        public sealed override SymbolKind Kind => SymbolKind.Namespace;

        public abstract bool IsGlobalNamespace { get; }
        public abstract ImmutableArray<NamespaceSymbol> GetNamespaceMembers();
        public abstract ImmutableArray<NamedTypeSymbol> GetTypeMembers(string name, int arity);
        public abstract ImmutableArray<NamedTypeSymbol> GetTypeMembers();
        public ImmutableArray<NamedTypeSymbol> GetTypeMembers(string name)
            => GetTypeMembers(name, arity: -1);

        private ImmutableArray<NamedTypeSymbol> _extensionContainerTypes;
        private ImmutableArray<NamedTypeSymbol> _extensionBlockContainerTypes;

        // Extension lookup runs for most calls and operators, a namespace holds few types that may declare extensions
        internal virtual ImmutableArray<NamedTypeSymbol> GetExtensionContainerTypes(bool blocksOnly)
        {
            ref ImmutableArray<NamedTypeSymbol> cached = ref blocksOnly ? ref _extensionBlockContainerTypes : ref _extensionContainerTypes;
            if (cached.IsDefault)
            {
                var builder = ImmutableArray.CreateBuilder<NamedTypeSymbol>();
                foreach (NamedTypeSymbol type in GetTypeMembers())
                {
                    if (blocksOnly ? type.MayContainExtensionBlocks : type.MayContainExtensionMembers)
                        builder.Add(type);
                }
                cached = builder.ToImmutable();
            }
            return cached;
        }

        private protected void InvalidateExtensionContainerTypes()
        {
            _extensionContainerTypes = default;
            _extensionBlockContainerTypes = default;
        }
    }

    /// <summary>Base abstraction for a resolved type</summary>
    public abstract class TypeSymbol : Symbol
    {
        public override SymbolKind Kind => SymbolKind.NamedType;
        public virtual bool IsReferenceType => false;
        public virtual bool IsValueType => false;
        public virtual bool IsRefLikeType => false;
        public virtual SpecialType SpecialType => SpecialType.None;
        public virtual TypeSymbol? BaseType => null;
        public virtual ImmutableArray<TypeSymbol> Interfaces => ImmutableArray<TypeSymbol>.Empty;
        /// <summary>Replaces the type parameters inside a type that has no counterpart in metadata</summary>
        internal virtual TypeSymbol SubstituteTypeParameters(TypeManager types, ImmutableDictionary<TypeParameterSymbol, TypeSymbol> map) => this;
    }
    /// <summary>Represents the typeless null literal during binding</summary>
    internal sealed class NullTypeSymbol : TypeSymbol
    {
        public static readonly NullTypeSymbol Instance = new();

        public override SymbolKind Kind => SymbolKind.Error;
        public override string Name => "<null>";
        public override Symbol? ContainingSymbol => null;
        public override ImmutableArray<Location> Locations => ImmutableArray<Location>.Empty;

        public override bool IsReferenceType => false;
        public override bool IsValueType => false;

        private NullTypeSymbol() { }
    }
    /// <summary>Represents a default literal before target typing</summary>
    internal sealed class DefaultLiteralTypeSymbol : TypeSymbol
    {
        public static readonly DefaultLiteralTypeSymbol Instance = new();

        public override SymbolKind Kind => SymbolKind.Error;
        public override string Name => "<default>";
        public override Symbol? ContainingSymbol => null;
        public override ImmutableArray<Location> Locations => ImmutableArray<Location>.Empty;

        public override bool IsReferenceType => false;
        public override bool IsValueType => false;

        private DefaultLiteralTypeSymbol() { }
    }
    /// <summary>Represents a lambda before target typing</summary>
    internal sealed class UnboundLambdaTypeSymbol : TypeSymbol
    {
        public static readonly UnboundLambdaTypeSymbol Instance = new();

        public override SymbolKind Kind => SymbolKind.Error;
        public override string Name => "<lambda>";
        public override Symbol? ContainingSymbol => null;
        public override ImmutableArray<Location> Locations => ImmutableArray<Location>.Empty;

        public override bool IsReferenceType => false;
        public override bool IsValueType => false;

        private UnboundLambdaTypeSymbol() { }
    }
    /// <summary>Represents a method group before overload resolution completes</summary>
    internal sealed class UnboundMethodGroupTypeSymbol : TypeSymbol
    {
        public static readonly UnboundMethodGroupTypeSymbol Instance = new();

        public override SymbolKind Kind => SymbolKind.Error;
        public override string Name => "<method group>";
        public override Symbol? ContainingSymbol => null;
        public override ImmutableArray<Location> Locations => ImmutableArray<Location>.Empty;

        public override bool IsReferenceType => false;
        public override bool IsValueType => false;

        private UnboundMethodGroupTypeSymbol() { }
    }
    /// <summary>Represents a throw expression before its target type is applied</summary>
    internal sealed class ThrowTypeSymbol : TypeSymbol
    {
        public static readonly ThrowTypeSymbol Instance = new();
        public override SymbolKind Kind => SymbolKind.Error;
        public override string Name => "<throw>";
        public override Symbol? ContainingSymbol => null;
        public override ImmutableArray<Location> Locations => ImmutableArray<Location>.Empty;
        public override bool IsReferenceType => false;
        public override bool IsValueType => false;
        private ThrowTypeSymbol() { }
    }
    /// <summary>Represents a declared type with members and optional type parameters</summary>
    public abstract class NamedTypeSymbol : TypeSymbol
    {
        public abstract TypeKind TypeKind { get; }
        public virtual bool IsRecord => TypeKind == TypeKind.Class && GetMembers().OfType<MethodSymbol>().Any(m => m.Name == "<Clone>$");
        internal virtual bool MayContainExtensionMembers => true;
        internal virtual bool MayContainExtensionBlocks => true;
        internal virtual void MarkMayContainExtensionMembers(bool inBlock)
        {
        }
        internal virtual IEnumerable<NamedTypeSymbol> GetNestedTypes() => GetMembers().OfType<NamedTypeSymbol>();
        /// <summary>The type initializer runs at the first access to a member and never earlier</summary>
        internal virtual bool HasPreciseInitializer => GetMembers().Any(static m => m is MethodSymbol method && method.IsStatic &&
            method.Parameters.Length == 0 && method.Name == ".cctor" && !method.DeclaringSyntaxReferences.IsDefaultOrEmpty);
        public abstract int Arity { get; }
        public virtual bool IsSealed => false;
        public virtual bool IsAbstract => false;
        public virtual bool IsReadOnlyStruct => false;
        public abstract ImmutableArray<TypeParameterSymbol> TypeParameters { get; }
        public virtual ImmutableArray<TypeSymbol> TypeArguments
        {
            get
            {
                var tps = TypeParameters;
                if (tps.IsDefaultOrEmpty)
                    return ImmutableArray<TypeSymbol>.Empty;

                var b = ImmutableArray.CreateBuilder<TypeSymbol>(tps.Length);
                for (int i = 0; i < tps.Length; i++)
                    b.Add(tps[i]);
                return b.ToImmutable();
            }
        }
        /// <summary>Definition before type or containing-type substitution</summary>
        public virtual NamedTypeSymbol OriginalDefinition => this;
        public virtual TypeSymbol? EnumUnderlyingType => null;

        public abstract ImmutableArray<Symbol> GetMembers();
        public abstract ImmutableArray<NamedTypeSymbol> GetTypeMembers(string name, int arity);
        public ImmutableArray<NamedTypeSymbol> GetTypeMembers(string name)
            => GetTypeMembers(name, arity: -1);
    }
    /// <summary>Describes special constraints applied to a type parameter</summary>
    [Flags]
    public enum GenericConstraintsFlags : byte
    {
        None = 0,
        UnmanagedConstraint = 1 << 0,
        NotNullConstraint = 1 << 1,
        StructConstraint = 1 << 2,
        AllowsRefStruct = 1 << 3,
        ClassConstraint = 1 << 4,
        ConstructorConstraint = 1 << 5,
    }

    // The values of GenericParameterAttributes.VarianceMask
    public enum VarianceKind : byte
    {
        None = 0,
        Out = 1,
        In = 2,
    }

    /// <summary>Represents a type parameter declared by a type or method</summary>
    public sealed class TypeParameterSymbol : TypeSymbol
    {
        public override SymbolKind Kind => SymbolKind.TypeParameter;
        public override string Name { get; }
        public override Symbol? ContainingSymbol { get; }
        public override ImmutableArray<Location> Locations { get; }
        public int Ordinal { get; }
        public VarianceKind Variance { get; internal set; }
        public GenericConstraintsFlags GenericConstraint { get; private set; }
        private ImmutableArray<TypeSymbol> _constraintTypes;
        private List<AttributeData>? _attributes;
        public ImmutableArray<TypeSymbol> ConstraintTypes
            => _constraintTypes.IsDefault ? ImmutableArray<TypeSymbol>.Empty : _constraintTypes;
        public override bool IsReferenceType
        {
            get
            {
                if ((GenericConstraint & GenericConstraintsFlags.ClassConstraint) != 0)
                    return true;

                return IsReferenceTypeFromConstraintTypes(this, new HashSet<TypeParameterSymbol>());
            }
        }

        private static bool IsReferenceTypeFromConstraintTypes(
            TypeParameterSymbol typeParameter,
            HashSet<TypeParameterSymbol> visited)
        {
            if (!visited.Add(typeParameter))
                return false;

            var constraints = typeParameter.ConstraintTypes;
            for (int i = 0; i < constraints.Length; i++)
            {
                var constraint = constraints[i];
                if (constraint is TypeParameterSymbol constrainedTypeParameter)
                {
                    if (IsReferenceTypeFromConstraintTypes(constrainedTypeParameter, visited))
                    {
                        visited.Remove(typeParameter);
                        return true;
                    }
                    continue;
                }

                if (!constraint.IsReferenceType || constraint.Kind == SymbolKind.Error)
                    continue;

                if (constraint is NamedTypeSymbol named && named.TypeKind == TypeKind.Interface)
                    continue;

                if (constraint.SpecialType is
                    SpecialType.System_Object or
                    SpecialType.System_ValueType or
                    SpecialType.System_Enum)
                {
                    continue;
                }

                visited.Remove(typeParameter);
                return true;
            }

            visited.Remove(typeParameter);
            return false;
        }

        public override bool IsValueType
        {
            get
            {
                if ((GenericConstraint & GenericConstraintsFlags.StructConstraint) != 0)
                    return true;

                return IsValueTypeFromConstraintTypes(this, new HashSet<TypeParameterSymbol>());
            }
        }

        private static bool IsValueTypeFromConstraintTypes(
            TypeParameterSymbol typeParameter,
            HashSet<TypeParameterSymbol> visited)
        {
            if (!visited.Add(typeParameter))
                return false;

            var constraints = typeParameter.ConstraintTypes;
            for (int i = 0; i < constraints.Length; i++)
            {
                if (constraints[i] is TypeParameterSymbol constrainedTypeParameter)
                {
                    if ((constrainedTypeParameter.GenericConstraint & GenericConstraintsFlags.StructConstraint) != 0 ||
                        IsValueTypeFromConstraintTypes(constrainedTypeParameter, visited))
                    {
                        visited.Remove(typeParameter);
                        return true;
                    }
                    continue;
                }

                if (constraints[i].IsValueType)
                {
                    visited.Remove(typeParameter);
                    return true;
                }
            }

            visited.Remove(typeParameter);
            return false;
        }
        public TypeParameterSymbol(string name, Symbol? containing, int ordinal, ImmutableArray<Location> locations)
        {
            Name = name;
            ContainingSymbol = containing;
            Ordinal = ordinal;
            Locations = locations;
        }
        public override ImmutableArray<AttributeData> GetAttributes()
            => _attributes is null ? ImmutableArray<AttributeData>.Empty : _attributes.ToImmutableArray();
        internal void AddAttribute(AttributeData a)
        {
            (_attributes ??= new List<AttributeData>()).Add(a);
        }
        internal bool TrySetConstraint(GenericConstraintsFlags constraint)
        {
            if ((GenericConstraint & constraint) != 0)
                return false;
            GenericConstraint |= constraint;
            return true;
        }
        internal void AddConstraintType(TypeSymbol type)
        {
            var current = ConstraintTypes;
            for (int i = 0; i < current.Length; i++)
            {
                if (ReferenceEquals(current[i], type))
                    return;
            }

            _constraintTypes = current.Add(type);
        }
    }
    /// <summary>Represents an array type with a fixed rank and element type</summary>
    public sealed class ArrayTypeSymbol : TypeSymbol
    {
        private readonly NamedTypeSymbol _arrayBase;
        private ImmutableArray<TypeSymbol> _interfaces;
        public override SymbolKind Kind => SymbolKind.ArrayType;
        public override string Name
            => IsSZArray
                ? $"{ElementType.Name}[]"
                : Rank == 1
                    ? $"{ElementType.Name}[*]"
                    : $"{ElementType.Name}[{new string(',', Rank - 1)}]";

        public override Symbol? ContainingSymbol => null;
        public override ImmutableArray<Location> Locations => ImmutableArray<Location>.Empty;

        public override bool IsReferenceType => true;
        public override TypeSymbol? BaseType => _arrayBase;
        public override ImmutableArray<TypeSymbol> Interfaces
            => _interfaces.IsDefault ? ImmutableArray<TypeSymbol>.Empty : _interfaces;
        public TypeSymbol ElementType { get; }
        public int Rank { get; }
        public bool IsSZArray { get; }

        public ArrayTypeSymbol(
            TypeSymbol elementType, int rank, bool isSZArray, NamedTypeSymbol arrayBase, ImmutableArray<TypeSymbol> interfaces)
        {
            ElementType = elementType;
            Rank = rank;
            IsSZArray = isSZArray;
            _arrayBase = arrayBase;
            _interfaces = interfaces.IsDefault ? ImmutableArray<TypeSymbol>.Empty : interfaces;
        }
        internal void SetInterfaces(ImmutableArray<TypeSymbol> interfaces)
        {
            _interfaces = interfaces.IsDefault ? ImmutableArray<TypeSymbol>.Empty : interfaces;
        }
    }
    /// <summary>Represents an unmanaged pointer type</summary>
    public sealed class PointerTypeSymbol : TypeSymbol
    {
        public override SymbolKind Kind => SymbolKind.PointerType;
        public override string Name => $"{PointedAtType.Name}*";
        public override Symbol? ContainingSymbol => null;
        public override ImmutableArray<Location> Locations => ImmutableArray<Location>.Empty;

        public TypeSymbol PointedAtType { get; }

        public PointerTypeSymbol(TypeSymbol pointedAtType)
            => PointedAtType = pointedAtType;
    }
    /// <summary>Represents a function pointer signature</summary>
    public sealed class FunctionPointerTypeSymbol : TypeSymbol
    {
        public override SymbolKind Kind => SymbolKind.FunctionPointerType;
        public override Symbol? ContainingSymbol => null;
        public override ImmutableArray<Location> Locations => ImmutableArray<Location>.Empty;
        public override bool IsValueType => true;

        public FunctionPointerCallingConvention CallingConvention { get; }
        public TypeSymbol ReturnType { get; }
        public FunctionPointerRefKind ReturnRefKind { get; }
        public ImmutableArray<FunctionPointerParameter> Parameters { get; }

        public FunctionPointerTypeSymbol(
            FunctionPointerCallingConvention callingConvention,
            TypeSymbol returnType,
            FunctionPointerRefKind returnRefKind,
            ImmutableArray<FunctionPointerParameter> parameters)
        {
            CallingConvention = callingConvention;
            ReturnType = returnType;
            ReturnRefKind = returnRefKind;
            Parameters = parameters.IsDefault ? ImmutableArray<FunctionPointerParameter>.Empty : parameters;
        }

        public override string Name
        {
            get
            {
                var builder = new StringBuilder("delegate*");
                switch (CallingConvention)
                {
                    case FunctionPointerCallingConvention.Unmanaged:
                        builder.Append(" unmanaged");
                        break;
                    case FunctionPointerCallingConvention.Cdecl:
                    case FunctionPointerCallingConvention.Stdcall:
                    case FunctionPointerCallingConvention.Thiscall:
                    case FunctionPointerCallingConvention.Fastcall:
                        builder.Append(" unmanaged[").Append(CallingConvention).Append(']');
                        break;
                }

                builder.Append('<');
                for (int i = 0; i < Parameters.Length; i++)
                {
                    if (i != 0)
                        builder.Append(", ");
                    AppendRefKind(builder, Parameters[i].RefKind);
                    builder.Append(Parameters[i].Type.Name);
                }
                if (Parameters.Length != 0)
                    builder.Append(", ");
                AppendRefKind(builder, ReturnRefKind);
                builder.Append(ReturnType.Name).Append('>');
                return builder.ToString();
            }
        }

        private static void AppendRefKind(StringBuilder builder, FunctionPointerRefKind refKind)
        {
            switch (refKind)
            {
                case FunctionPointerRefKind.Ref:
                    builder.Append("ref ");
                    break;
                case FunctionPointerRefKind.Out:
                    builder.Append("out ");
                    break;
                case FunctionPointerRefKind.In:
                    builder.Append("in ");
                    break;
                case FunctionPointerRefKind.RefReadOnly:
                    builder.Append("ref readonly ");
                    break;
            }
        }
    }
    /// <summary>Represents a managed by-reference type</summary>
    public sealed class ByRefTypeSymbol : TypeSymbol
    {
        public override SymbolKind Kind => SymbolKind.ByRefType;
        public override string Name => $"{ElementType.Name}&";
        public override Symbol? ContainingSymbol => null;
        public override ImmutableArray<Location> Locations => ImmutableArray<Location>.Empty;
        public TypeSymbol ElementType { get; }
        public ByRefTypeSymbol(TypeSymbol elementType)
            => ElementType = elementType;
    }
    /// <summary>Names a tuple element that has no field of that name in the ValueTuple holding it</summary>
    internal sealed class TupleElementFieldSymbol : FieldSymbol
    {
        public override string Name { get; }
        public override Symbol? ContainingSymbol { get; }
        public override ImmutableArray<Location> Locations => ImmutableArray<Location>.Empty;

        public override TypeSymbol Type { get; }
        public override bool IsStatic => false;
        public override bool IsConst => false;
        public override Optional<object> ConstantValueOpt => Optional<object>.None;

        public int ElementIndex { get; }

        public TupleElementFieldSymbol(string name, TupleTypeSymbol containingTuple, int elementIndex)
        {
            Name = name;
            ContainingSymbol = containingTuple;
            ElementIndex = elementIndex;
            Type = containingTuple.ElementTypes[elementIndex];
        }
    }
    /// <summary>Represents an unresolved or invalid type while preserving binding progress</summary>
    public sealed class ErrorTypeSymbol : NamedTypeSymbol
    {
        public override SymbolKind Kind => SymbolKind.Error;
        public override string Name { get; }
        public override Symbol? ContainingSymbol { get; }
        public override ImmutableArray<Location> Locations { get; }
        public override TypeKind TypeKind => TypeKind.Error;
        public override int Arity => 0;
        public ErrorTypeSymbol(string name, Symbol? containing, ImmutableArray<Location> locations)
        {
            Name = name;
            ContainingSymbol = containing;
            Locations = locations;
        }

        public override ImmutableArray<TypeParameterSymbol> TypeParameters => ImmutableArray<TypeParameterSymbol>.Empty;
        public override ImmutableArray<Symbol> GetMembers() => ImmutableArray<Symbol>.Empty;
        public override ImmutableArray<NamedTypeSymbol> GetTypeMembers(string name, int arity)
            => ImmutableArray<NamedTypeSymbol>.Empty;
    }
    /// <summary>Base abstraction for a field</summary>
    public abstract class FieldSymbol : Symbol
    {
        public sealed override SymbolKind Kind => SymbolKind.Field;
        public abstract TypeSymbol Type { get; }
        public abstract bool IsStatic { get; }
        public abstract bool IsConst { get; }
        public virtual bool IsReadOnly => false;
        public abstract Optional<object> ConstantValueOpt { get; }
        public virtual FieldSymbol OriginalDefinition => this;
    }
    /// <summary>Base abstraction for a property or indexer</summary>
    public abstract class PropertySymbol : Symbol
    {
        public sealed override SymbolKind Kind => SymbolKind.Property;
        public abstract TypeSymbol Type { get; }
        public abstract bool IsStatic { get; }
        public abstract bool HasGet { get; }
        public abstract bool HasSet { get; }
        public abstract MethodSymbol? GetMethod { get; }
        public abstract MethodSymbol? SetMethod { get; }
        /// <summary>Interface member implemented explicitly by this property</summary>
        public virtual PropertySymbol? ExplicitInterfaceImplementation => null;
        /// <summary>Declared with an interface-qualified name, so never found by member lookup</summary>
        public virtual bool IsExplicitInterfaceImplementation => ExplicitInterfaceImplementation is not null;
        public virtual ImmutableArray<ParameterSymbol> Parameters => ImmutableArray<ParameterSymbol>.Empty;
    }

    /// <summary>The method a method group converts to, with the body lowering emits for it</summary>
    internal sealed record MethodGroupWrapper(MethodSymbol Target, NamedTypeSymbol DelegateType, TypeSymbol? ValueReceiverType, Symbol Owner, MethodSymbol Method, BoundStatement Body);

    /// <summary>Represents an event, whose only operations outside its type are the add and remove accessors</summary>
    public abstract class EventSymbol : Symbol
    {
        public sealed override SymbolKind Kind => SymbolKind.Event;
        public abstract TypeSymbol Type { get; }
        public abstract bool IsStatic { get; }
        public abstract MethodSymbol AddMethod { get; }
        public abstract MethodSymbol RemoveMethod { get; }
        /// <summary>The delegate field of a field-like event</summary>
        public virtual FieldSymbol? BackingFieldOpt => null;
        /// <summary>Interface member implemented explicitly by this event</summary>
        public virtual EventSymbol? ExplicitInterfaceImplementation => null;
        /// <summary>Declared with an interface-qualified name, so never found by member lookup</summary>
        public virtual bool IsExplicitInterfaceImplementation => ExplicitInterfaceImplementation is not null;
    }

    /// <summary>Represents an event declared in source</summary>
    internal sealed class SourceEventSymbol : EventSymbol
    {
        private readonly SourceMethodSymbol _addMethod;
        private readonly SourceMethodSymbol _removeMethod;
        private readonly SynthesizedBackingFieldSymbol? _backingField;
        private readonly List<AttributeData> _attributes = new();
        private TypeSymbol _type;
        private EventSymbol? _explicitInterfaceImplementation;
        private bool _isExplicitDeclaration;
        public override string Name { get; }
        public override Symbol? ContainingSymbol { get; }
        public override ImmutableArray<Location> Locations { get; }
        public override ImmutableArray<SyntaxReference> DeclaringSyntaxReferences { get; }
        public override Accessibility DeclaredAccessibility { get; }
        public override TypeSymbol Type => _type;
        public override bool IsStatic { get; }
        public override MethodSymbol AddMethod => _addMethod;
        public override MethodSymbol RemoveMethod => _removeMethod;
        public override FieldSymbol? BackingFieldOpt => _backingField;
        public override EventSymbol? ExplicitInterfaceImplementation => _explicitInterfaceImplementation;
        public override bool IsExplicitInterfaceImplementation => _isExplicitDeclaration || _explicitInterfaceImplementation is not null;
        internal TypeSyntax DeclaredTypeSyntax { get; }
        internal bool IsUnsafe { get; }
        /// <summary>The declaration holding the attribute lists, shared by all events of one field-like declaration</summary>
        internal MemberDeclarationSyntax AttributeOwner { get; }
        /// <summary>The declaring part of a partial event, the symbol itself comes from the implementing part</summary>
        internal EventFieldDeclarationSyntax? PartialDefinition { get; set; }
        public SourceEventSymbol(
            string name,
            Symbol containing,
            TypeSyntax declaredTypeSyntax,
            TypeSymbol placeholderType,
            bool isStatic,
            bool isUnsafe,
            Accessibility declaredAccessibility,
            SourceMethodSymbol addMethod,
            SourceMethodSymbol removeMethod,
            SynthesizedBackingFieldSymbol? backingField,
            Location location,
            SyntaxReference declarationRef,
            MemberDeclarationSyntax attributeOwner)
        {
            Name = name;
            ContainingSymbol = containing;
            DeclaredTypeSyntax = declaredTypeSyntax;
            _type = placeholderType;
            IsStatic = isStatic;
            IsUnsafe = isUnsafe;
            DeclaredAccessibility = declaredAccessibility;
            _addMethod = addMethod;
            _removeMethod = removeMethod;
            _backingField = backingField;
            Locations = ImmutableArray.Create(location);
            DeclaringSyntaxReferences = ImmutableArray.Create(declarationRef);
            AttributeOwner = attributeOwner;
        }
        internal void SetType(TypeSymbol type)
        {
            _type = type;
            _addMethod.Parameters[0].Type = type;
            _removeMethod.Parameters[0].Type = type;
            _backingField?.SetType(type);
        }
        internal void MarkExplicitInterfaceDeclaration()
        {
            _isExplicitDeclaration = true;
            _addMethod.MarkExplicitInterfaceDeclaration();
            _removeMethod.MarkExplicitInterfaceDeclaration();
        }
        internal void SetExplicitInterfaceImplementation(EventSymbol interfaceEvent)
        {
            _explicitInterfaceImplementation = interfaceEvent;
            _addMethod.SetExplicitInterfaceImplementation(interfaceEvent.AddMethod);
            _removeMethod.SetExplicitInterfaceImplementation(interfaceEvent.RemoveMethod);
        }
        // The method target of a field-like event applies to both accessors
        internal void AddAttribute(AttributeData attribute)
        {
            if (attribute.Target == AttributeApplicationTarget.Method)
            {
                _addMethod.AddAttribute(attribute);
                _removeMethod.AddAttribute(attribute);
            }
            else
            {
                _attributes.Add(attribute);
            }
        }
        public override ImmutableArray<AttributeData> GetAttributes() => _attributes.ToImmutableArray();
    }

    /// <summary>Projects an event through its containing type substitutions</summary>
    internal sealed class SubstitutedEventSymbol : EventSymbol
    {
        private readonly EventSymbol _original;
        private readonly TypeManager _types;
        private readonly ImmutableDictionary<TypeParameterSymbol, TypeSymbol> _map;
        public override string Name => _original.Name;
        public override Symbol? ContainingSymbol { get; }
        public override ImmutableArray<Location> Locations => _original.Locations;
        public override ImmutableArray<SyntaxReference> DeclaringSyntaxReferences => _original.DeclaringSyntaxReferences;
        public override Accessibility DeclaredAccessibility => _original.DeclaredAccessibility;
        public override bool IsFromMetadata => _original.IsFromMetadata;
        public override TypeSymbol Type { get; }
        public override bool IsStatic => _original.IsStatic;
        public override MethodSymbol AddMethod { get; }
        public override MethodSymbol RemoveMethod { get; }
        public override FieldSymbol? BackingFieldOpt { get; }
        public override bool IsExplicitInterfaceImplementation => _original.IsExplicitInterfaceImplementation;
        public override EventSymbol? ExplicitInterfaceImplementation
            => _original.ExplicitInterfaceImplementation is EventSymbol implemented && implemented.ContainingSymbol is NamedTypeSymbol owner
                ? new SubstitutedEventSymbol(implemented, (NamedTypeSymbol)TypeSubstituter.Substitute(owner, _types, _map), _types, _map)
                : null;
        public override ImmutableArray<AttributeData> GetAttributes() => _original.GetAttributes();
        public SubstitutedEventSymbol(
            EventSymbol original,
            NamedTypeSymbol containing,
            TypeManager types,
            ImmutableDictionary<TypeParameterSymbol, TypeSymbol> map)
        {
            _original = original;
            _types = types;
            _map = map;
            ContainingSymbol = containing;
            Type = TypeSubstituter.Substitute(original.Type, types, map);
            AddMethod = new SubstitutedMethodSymbol(original.AddMethod, containing, types, map);
            RemoveMethod = new SubstitutedMethodSymbol(original.RemoveMethod, containing, types, map);
            if (original.BackingFieldOpt is FieldSymbol backingField)
                BackingFieldOpt = new SubstitutedFieldSymbol(backingField, containing, types, map);
        }
    }

    /// <summary>Represents an event read from metadata</summary>
    internal sealed class ExternalEventSymbol : EventSymbol
    {
        private readonly List<AttributeData> _attributes = new();
        public override string Name { get; }
        public override Symbol? ContainingSymbol { get; }
        public override ImmutableArray<Location> Locations => ImmutableArray<Location>.Empty;
        public override Accessibility DeclaredAccessibility { get; }
        public override bool IsFromMetadata => true;
        public override TypeSymbol Type { get; }
        public override bool IsStatic { get; }
        public override MethodSymbol AddMethod { get; }
        public override MethodSymbol RemoveMethod { get; }
        public ExternalEventSymbol(
            string name,
            Symbol containing,
            TypeSymbol type,
            bool isStatic,
            Accessibility declaredAccessibility,
            MethodSymbol addMethod,
            MethodSymbol removeMethod)
        {
            Name = name;
            ContainingSymbol = containing;
            Type = type;
            IsStatic = isStatic;
            DeclaredAccessibility = declaredAccessibility;
            AddMethod = addMethod;
            RemoveMethod = removeMethod;
        }
        private EventSymbol? _explicitInterfaceImplementation;
        public override EventSymbol? ExplicitInterfaceImplementation => _explicitInterfaceImplementation;
        internal void SetExplicitInterfaceImplementation(EventSymbol interfaceEvent) => _explicitInterfaceImplementation = interfaceEvent;
        public override ImmutableArray<AttributeData> GetAttributes() => _attributes.ToImmutableArray();
        internal void AddAttribute(AttributeData attribute) => _attributes.Add(attribute);
    }

    internal enum ExtensionMemberKind : byte
    {
        Method,
        Property,
        Operator,
    }
    /// <summary>Describes a member of a C# 14 extension block through the static method that implements it</summary>
    internal sealed class ExtensionMemberInfo
    {
        public ExtensionMemberKind Kind { get; }
        /// <summary>The member name; for an accessor, the property name</summary>
        public string Name { get; }
        public bool IsStatic { get; }
        public bool IsSetter { get; }
        /// <summary>The block's type parameters lead the implementation method's own</summary>
        public int BlockTypeParameterCount { get; }
        public string GroupingTypeName { get; }
        /// <summary>The extended type in terms of the implementation method's type parameters</summary>
        public TypeSymbol? ExtendedType { get; internal set; }
        internal SyntaxReference? BlockSyntax { get; }
        public ExtensionMemberInfo(
            ExtensionMemberKind kind,
            string name,
            bool isStatic,
            bool isSetter,
            int blockTypeParameterCount,
            string groupingTypeName,
            SyntaxReference? blockSyntax = null)
        {
            Kind = kind;
            Name = name;
            IsStatic = isStatic;
            IsSetter = isSetter;
            BlockTypeParameterCount = blockTypeParameterCount;
            GroupingTypeName = groupingTypeName;
            BlockSyntax = blockSyntax;
        }
    }
    /// <summary>An extension property seen from one access, with accessors constructed for its receiver</summary>
    internal sealed class ExtensionPropertySymbol : PropertySymbol
    {
        public override string Name { get; }
        public override Symbol? ContainingSymbol { get; }
        public override ImmutableArray<Location> Locations => ImmutableArray<Location>.Empty;
        public override TypeSymbol Type { get; }
        public override bool IsStatic { get; }
        public override bool HasGet => GetMethod is not null;
        public override bool HasSet => SetMethod is not null;
        public override MethodSymbol? GetMethod { get; }
        public override MethodSymbol? SetMethod { get; }
        public override Accessibility DeclaredAccessibility { get; }
        public ExtensionPropertySymbol(string name, Symbol? containing, TypeSymbol type, bool isStatic, MethodSymbol? getMethod, MethodSymbol? setMethod)
        {
            Name = name;
            ContainingSymbol = containing;
            Type = type;
            IsStatic = isStatic;
            GetMethod = getMethod;
            SetMethod = setMethod;
            DeclaredAccessibility = (getMethod ?? setMethod)?.DeclaredAccessibility ?? Accessibility.Public;
        }
    }
    /// <summary>Base abstraction for a method, constructor, operator, or accessor</summary>
    public abstract class MethodSymbol : Symbol
    {
        internal virtual ExtensionMemberInfo? ExtensionMember => null;
        public sealed override SymbolKind Kind => SymbolKind.Method;
        public abstract TypeSymbol ReturnType { get; }
        internal virtual string MetadataName => IsConstructor ? (IsStatic ? ".cctor" : ".ctor") : Name;
        public virtual bool ReturnsByRefReadonly => false;
        public virtual bool IsInitOnly => DeclaringSyntaxReferences.Any(r => r.Node.Kind == SyntaxKind.InitAccessorDeclaration);
        public abstract ImmutableArray<ParameterSymbol> Parameters { get; }
        public abstract ImmutableArray<TypeParameterSymbol> TypeParameters { get; }
        public abstract bool IsStatic { get; }
        public abstract bool IsConstructor { get; }
        public abstract bool IsAsync { get; }
        public virtual bool IsExtern => false;
        public DllImportData? GetDllImportData() => MethodAttributeFacts.GetDllImportData(this);
        public virtual bool IsExtensionMethod => false;
        public virtual bool IsVirtual => false;
        public virtual bool IsAbstract => false;
        public virtual bool IsOverride => false;
        public virtual bool IsSealed => false;
        public virtual MethodSymbol? OverriddenMethod => null;
        /// <summary>Definition before method type-argument substitution</summary>
        public virtual MethodSymbol OriginalDefinition => this;
        /// <summary>Interface member implemented explicitly by this method</summary>
        public virtual MethodSymbol? ExplicitInterfaceImplementation => null;
        /// <summary>Declared with an interface-qualified name, so never found by member lookup</summary>
        public virtual bool IsExplicitInterfaceImplementation => ExplicitInterfaceImplementation is not null;
        public virtual ImmutableArray<TypeSymbol> TypeArguments
        {
            get
            {
                var tps = TypeParameters;
                if (tps.IsDefaultOrEmpty)
                    return ImmutableArray<TypeSymbol>.Empty;

                var b = ImmutableArray.CreateBuilder<TypeSymbol>(tps.Length);
                for (int i = 0; i < tps.Length; i++)
                    b.Add(tps[i]);
                return b.ToImmutable();
            }
        }
        public virtual bool IsSpecialName
            => IsConstructor
            || Name.StartsWith("get_", StringComparison.Ordinal)
            || Name.StartsWith("set_", StringComparison.Ordinal)
            || Name.StartsWith("op_", StringComparison.Ordinal);

        public virtual bool IsRuntimeSpecialName => IsConstructor;
    }
    /// <summary>Represents a constructor created during binding</summary>
    internal sealed class SynthesizedConstructorSymbol : MethodSymbol
    {
        public override string Name { get; }
        public override Symbol? ContainingSymbol { get; }
        public override ImmutableArray<Location> Locations => ImmutableArray<Location>.Empty;

        public override TypeSymbol ReturnType { get; }
        public override ImmutableArray<ParameterSymbol> Parameters { get; }
        public override ImmutableArray<TypeParameterSymbol> TypeParameters => ImmutableArray<TypeParameterSymbol>.Empty;

        public override bool IsStatic { get; }
        public override bool IsConstructor => true;
        public override bool IsAsync => false;
        public override Accessibility DeclaredAccessibility => IsStatic ? Accessibility.Private : Accessibility.Public;
        public SynthesizedConstructorSymbol(
            NamedTypeSymbol containing,
            TypeSymbol voidType,
            bool isStatic,
            ImmutableArray<ParameterSymbol> parameters)
        {
            ContainingSymbol = containing;
            Name = containing.Name;
            ReturnType = voidType;
            IsStatic = isStatic;
            Parameters = parameters.IsDefault ? ImmutableArray<ParameterSymbol>.Empty : parameters;
        }
    }
    /// <summary>Represents storage created for an automatically implemented property</summary>
    internal sealed class SynthesizedBackingFieldSymbol : FieldSymbol
    {
        private TypeSymbol _type;
        private readonly List<AttributeData> _attributes = new();

        public override string Name { get; }
        public override Symbol? ContainingSymbol { get; }
        public override ImmutableArray<Location> Locations => ImmutableArray<Location>.Empty;

        public override bool IsStatic { get; }
        public override bool IsConst => false;
        public override bool IsReadOnly { get; }
        public override Optional<object> ConstantValueOpt => Optional<object>.None;
        public override TypeSymbol Type => _type;
        public override Accessibility DeclaredAccessibility => Accessibility.Private;

        public SynthesizedBackingFieldSymbol(
            string name,
            Symbol containing,
            TypeSymbol placeholderType,
            bool isStatic,
            bool isReadOnly)
        {
            Name = name;
            ContainingSymbol = containing;
            _type = placeholderType;
            IsStatic = isStatic;
            IsReadOnly = isReadOnly;
        }

        internal void SetType(TypeSymbol type) => _type = type;
        public override ImmutableArray<AttributeData> GetAttributes() => _attributes.ToImmutableArray();
        internal void AddAttribute(AttributeData attribute) => _attributes.Add(attribute);
    }
    /// <summary>Specifies parameter passing by value or by reference</summary>
    public enum ParameterRefKind : byte
    {
        None = 0,
        Ref,
        Out,
        In
    }
    /// <summary>Represents a method, accessor, or lambda parameter</summary>
    public sealed class ParameterSymbol : Symbol
    {
        public override SymbolKind Kind => SymbolKind.Parameter;
        public override string Name { get; }
        public override Symbol? ContainingSymbol { get; }
        public override ImmutableArray<Location> Locations { get; }
        public TypeSymbol Type { get; internal set; }
        private List<AttributeData>? _attributes;
        public bool IsReadOnlyRef { get; internal set; }
        public bool IsScoped { get; internal set; }
        public bool IsParams { get; internal set; }
        public ParameterRefKind RefKind { get; internal set; }
        public bool HasExplicitDefault { get; internal set; }
        public Optional<object> DefaultValueOpt { get; internal set; }
        public ParameterSymbol(
            string name,
            Symbol containing,
            TypeSymbol type,
            ImmutableArray<Location> locations,
            bool isReadOnlyRef = false,
            ParameterRefKind refKind = ParameterRefKind.None,
            bool isScoped = false,
            bool isParams = false,
            bool hasExplicitDefault = false,
            Optional<object> defaultValueOpt = default)
        {
            Name = name;
            ContainingSymbol = containing;
            Type = type;
            Locations = locations;
            IsReadOnlyRef = isReadOnlyRef;
            RefKind = refKind;
            IsScoped = isScoped;
            IsParams = isParams;
            HasExplicitDefault = hasExplicitDefault;
            DefaultValueOpt = defaultValueOpt;
        }
        public override ImmutableArray<AttributeData> GetAttributes()
        => _attributes is null ? ImmutableArray<AttributeData>.Empty : _attributes.ToImmutableArray();
        internal void AddAttribute(AttributeData a)
        {
            (_attributes ??= new List<AttributeData>()).Add(a);
        }
        internal void SetDefaultValue(Optional<object> constantValueOpt)
        {
            HasExplicitDefault = true;
            DefaultValueOpt = constantValueOpt;
        }
    }
    /// <summary>Represents a local variable within an executable body</summary>
    public sealed class LocalSymbol : Symbol
    {
        public override SymbolKind Kind => SymbolKind.Local;
        public override string Name { get; }
        public override Symbol? ContainingSymbol { get; }
        public override ImmutableArray<Location> Locations { get; }
        public TypeSymbol Type { get; }
        public bool IsConst { get; }
        public bool IsByRef { get; }
        public bool IsReadOnly { get; }
        public bool IsScoped { get; }
        public Optional<object> ConstantValueOpt { get; }
        public LocalSymbol(
            string name,
            Symbol containing,
            TypeSymbol type,
            ImmutableArray<Location> locations,
            bool isByRef = false,
            bool isConst = false,
            bool isReadOnly = false,
            bool isScoped = false,
            Optional<object> constantValueOpt = default)
        {
            Name = name;
            ContainingSymbol = containing;
            Type = type;
            Locations = locations;

            IsByRef = isByRef;
            IsConst = isConst;
            IsReadOnly = isConst || isReadOnly;
            IsScoped = isScoped;
            ConstantValueOpt = isConst ? constantValueOpt : Optional<object>.None;
        }
    }
    /// <summary>Represents a source alias bound to a namespace or type</summary>
    public sealed class AliasSymbol : Symbol
    {
        public override SymbolKind Kind => SymbolKind.Alias;
        public override string Name { get; }
        public override Symbol? ContainingSymbol { get; }
        public override ImmutableArray<Location> Locations { get; }
        public Symbol Target { get; }

        public AliasSymbol(string name, Symbol? containing, Symbol target, ImmutableArray<Location> locations)
        {
            Name = name;
            ContainingSymbol = containing;
            Target = target;
            Locations = locations;
        }
    }



    /// <summary>Collects namespace declarations and members from source</summary>
    internal sealed class SourceNamespaceSymbol : NamespaceSymbol
    {
        private readonly Dictionary<string, SourceNamespaceSymbol> _namespaces = new(StringComparer.Ordinal);
        private readonly Dictionary<(string name, int arity), List<NamedTypeSymbol>> _typesByName = new();

        private readonly List<SyntaxReference> _declRefs = new();
        private readonly List<Location> _locations = new();

        public override string Name { get; }
        public override Symbol? ContainingSymbol { get; }
        public override bool IsGlobalNamespace { get; }
        public override ImmutableArray<Location> Locations => _locations.ToImmutableArray();
        public override ImmutableArray<SyntaxReference> DeclaringSyntaxReferences => _declRefs.ToImmutableArray();

        public SourceNamespaceSymbol(string name, Symbol? containing, bool isGlobal)
        {
            Name = name;
            ContainingSymbol = containing;
            IsGlobalNamespace = isGlobal;
        }

        public void AddDeclaration(SyntaxTree tree, SyntaxNode node)
        {
            _declRefs.Add(new SyntaxReference(tree, node));
            _locations.Add(new Location(tree, node.Span));
        }

        public SourceNamespaceSymbol GetOrAddNamespace(string name, Func<SourceNamespaceSymbol> factory)
        {
            if (!_namespaces.TryGetValue(name, out var ns))
                _namespaces[name] = ns = factory();
            return ns;
        }

        public void AddType(NamedTypeSymbol type)
        {
            var key = (type.Name, type.Arity);
            if (!_typesByName.TryGetValue(key, out var list))
                _typesByName[key] = list = new List<NamedTypeSymbol>();
            list.Add(type);
            InvalidateExtensionContainerTypes();
        }

        public override ImmutableArray<NamespaceSymbol> GetNamespaceMembers()
        {
            return _namespaces.Values.Cast<NamespaceSymbol>().ToImmutableArray();
        }

        public override ImmutableArray<NamedTypeSymbol> GetTypeMembers(string name, int arity)
        {
            if (arity >= 0)
                return _typesByName.TryGetValue((name, arity), out var list)
                    ? list.ToImmutableArray()
                    : ImmutableArray<NamedTypeSymbol>.Empty;

            // An arity of -1 matches any arity
            return _typesByName
                .Where(kv => kv.Key.name == name)
                .SelectMany(kv => kv.Value)
                .ToImmutableArray();
        }
        public override ImmutableArray<NamedTypeSymbol> GetTypeMembers()
        {
            if (_typesByName.Count == 0)
                return ImmutableArray<NamedTypeSymbol>.Empty;
            var b = ImmutableArray.CreateBuilder<NamedTypeSymbol>();
            foreach (var kv in _typesByName)
            {
                var list = kv.Value;
                for (int i = 0; i < list.Count; i++)
                    b.Add(list[i]);
            }
            return b.ToImmutable();
        }
    }
    /// <summary>Represents a field declared in source</summary>
    internal sealed class SourceFieldSymbol : FieldSymbol
    {
        private TypeSymbol _type;
        private Optional<object> _constantValueOpt;

        private readonly List<Location> _locations = new();
        private readonly List<SyntaxReference> _declRefs = new();
        private readonly List<AttributeData> _attributes = new();
        internal SyntaxReference AttributeOwnerDeclarationRef { get; }
        public override string Name { get; }
        public override Symbol? ContainingSymbol { get; }
        public override ImmutableArray<Location> Locations => _locations.ToImmutableArray();
        public override ImmutableArray<SyntaxReference> DeclaringSyntaxReferences => _declRefs.ToImmutableArray();
        public override bool IsStatic { get; }
        public override bool IsConst { get; }
        public override Optional<object> ConstantValueOpt => _constantValueOpt;
        public override TypeSymbol Type => _type;
        internal TypeSyntax? DeclaredTypeSyntax { get; }
        internal bool IsUnsafe { get; }
        public override Accessibility DeclaredAccessibility { get; }
        public override bool IsReadOnly { get; }
        public SourceFieldSymbol(
            string name,
            Symbol containing,
            TypeSyntax? declaredTypeSyntax,
            TypeSymbol placeholderType,
            bool isStatic,
            bool isConst,
            bool isReadOnly,
            bool isUnsafe,
            Accessibility declaredAccessibility,
            Location location,
            SyntaxReference declarationRef,
            SyntaxReference attributeOwnerDeclarationRef)
        {
            Name = name;
            ContainingSymbol = containing;

            DeclaredTypeSyntax = declaredTypeSyntax;
            _type = placeholderType;

            IsStatic = isStatic;
            IsConst = isConst;
            IsReadOnly = isReadOnly;
            IsUnsafe = isUnsafe;

            _constantValueOpt = Optional<object>.None;
            DeclaredAccessibility = declaredAccessibility;
            _locations.Add(location);
            _declRefs.Add(declarationRef);
            AttributeOwnerDeclarationRef = attributeOwnerDeclarationRef;
        }
        public override ImmutableArray<AttributeData> GetAttributes() => _attributes.ToImmutableArray();
        internal void AddAttribute(AttributeData a) => _attributes.Add(a);
        internal void SetType(TypeSymbol type) => _type = type;
        internal void SetConstantValue(Optional<object> constantValueOpt) => _constantValueOpt = constantValueOpt;

        internal void AddDeclaration(Location location, SyntaxReference declarationRef)
        {
            _locations.Add(location);
            _declRefs.Add(declarationRef);
        }
    }
    /// <summary>Represents a property or indexer declared in source</summary>
    internal sealed class SourcePropertySymbol : PropertySymbol
    {
        private TypeSymbol _type;
        private PropertySymbol? _explicitInterfaceImplementation;
        private readonly List<AttributeData> _attributes = new();
        private readonly List<Location> _locations = new();
        private readonly List<SyntaxReference> _declRefs = new();
        public override string Name { get; }
        public override Symbol? ContainingSymbol { get; }
        public override ImmutableArray<Location> Locations => _locations.ToImmutableArray();
        public override ImmutableArray<SyntaxReference> DeclaringSyntaxReferences => _declRefs.ToImmutableArray();
        public override TypeSymbol Type => _type;
        public override PropertySymbol? ExplicitInterfaceImplementation => _explicitInterfaceImplementation;
        public override bool IsStatic { get; }
        public override bool HasGet { get; }
        public override bool HasSet { get; }
        public override MethodSymbol? GetMethod { get; }
        public override MethodSymbol? SetMethod { get; }
        private ImmutableArray<ParameterSymbol> _parameters;
        public override ImmutableArray<ParameterSymbol> Parameters => _parameters;
        internal TypeSyntax DeclaredTypeSyntax { get; }
        internal FieldSymbol? BackingFieldOpt { get; private set; }
        public override Accessibility DeclaredAccessibility { get; }
        public SourcePropertySymbol(
            string name,
            Symbol containing,
            TypeSyntax declaredTypeSyntax,
            TypeSymbol placeholderType,
            bool isStatic,
            Accessibility declaredAccessibility,
            bool hasGet,
            bool hasSet,
            MethodSymbol? getMethod,
            MethodSymbol? setMethod,
            Location location,
            SyntaxReference declarationRef)
        {
            Name = name;
            ContainingSymbol = containing;

            DeclaredTypeSyntax = declaredTypeSyntax;
            _type = placeholderType;

            IsStatic = isStatic;
            HasGet = hasGet;
            HasSet = hasSet;
            GetMethod = getMethod;
            SetMethod = setMethod;
            DeclaredAccessibility = declaredAccessibility;

            _parameters = ImmutableArray<ParameterSymbol>.Empty;

            _locations.Add(location);
            _declRefs.Add(declarationRef);
        }
        internal void SetType(TypeSymbol type) => _type = type;
        internal void SetExplicitInterfaceImplementation(PropertySymbol property)
            => _explicitInterfaceImplementation = property ?? throw new ArgumentNullException(nameof(property));
        private bool _isExplicitDeclaration;
        public override bool IsExplicitInterfaceImplementation => _isExplicitDeclaration || _explicitInterfaceImplementation is not null;
        internal void MarkExplicitInterfaceDeclaration() => _isExplicitDeclaration = true;
        internal void SetParameters(ImmutableArray<ParameterSymbol> parameters)
            => _parameters = parameters.IsDefault ? ImmutableArray<ParameterSymbol>.Empty : parameters;
        internal void AddDeclaration(Location location, SyntaxReference declarationRef)
        {
            _locations.Add(location);
            _declRefs.Add(declarationRef);
        }
        internal FieldSymbol EnsureBackingField(bool isReadOnly)
        {
            if (BackingFieldOpt is FieldSymbol existing)
                return existing;

            if (ContainingSymbol is not NamedTypeSymbol ownerType)
                throw new InvalidOperationException("A source property backing field requires a named containing type.");

            var backing = new SynthesizedBackingFieldSymbol(
                name: $"<{Name}>k__BackingField",
                containing: ownerType,
                placeholderType: Type,
                isStatic: IsStatic,
                isReadOnly: isReadOnly);

            switch (ownerType)
            {
                case SourceNamedTypeSymbol sourceType:
                    sourceType.AddMember(backing);
                    break;
                case SpecialNamedTypeSymbol specialType:
                    specialType.AddMember(backing);
                    break;
                default:
                    throw new InvalidOperationException("Unsupported containing type for a synthesized backing field.");
            }

            BackingFieldOpt = backing;
            return backing;
        }
        public override ImmutableArray<AttributeData> GetAttributes() => _attributes.ToImmutableArray();

        internal void AddAttribute(AttributeData a) => _attributes.Add(a);
    }
    internal sealed class PrimaryConstructorInfo
    {
        internal SourceNamedTypeSymbol Type { get; }
        internal SyntaxTree Tree { get; }
        internal TypeDeclarationSyntax Syntax { get; }
        internal SourceMethodSymbol Constructor { get; }
        internal Dictionary<ParameterSymbol, SynthesizedBackingFieldSymbol> Captures { get; } = new();
        internal BoundMethodBody? Body { get; set; }

        internal PrimaryConstructorInfo(SourceNamedTypeSymbol type, SyntaxTree tree, TypeDeclarationSyntax syntax, SourceMethodSymbol constructor)
        {
            Type = type;
            Tree = tree;
            Syntax = syntax;
            Constructor = constructor;
        }

        internal SynthesizedBackingFieldSymbol Capture(ParameterSymbol parameter)
        {
            if (!Captures.TryGetValue(parameter, out SynthesizedBackingFieldSymbol? field))
            {
                field = new SynthesizedBackingFieldSymbol($"<{parameter.Name}>P", Type, parameter.Type, false, Type.IsReadOnlyStruct);
                Captures.Add(parameter, field);
                Type.AddMember(field);
            }
            return field;
        }
    }

    /// <summary>Represents a named type declared in source</summary>
    internal sealed class SourceNamedTypeSymbol : NamedTypeSymbol
    {
        internal RecordTypeInfo? RecordInfo { get; set; }
        internal PrimaryConstructorInfo? PrimaryConstructorInfo { get; set; }
        internal MethodSymbol? PrimaryConstructor => PrimaryConstructorInfo?.Constructor ?? RecordInfo?.PrimaryConstructor;
        public override bool IsRecord => RecordInfo is not null || (IsFromMetadata && base.IsRecord);
        private bool _isSealed;
        private bool _isAbstract;
        private bool _isUnsafe;
        private readonly bool _isReadOnlyStruct;
        private bool _isRefLikeType;
        private readonly int _arity;
        private readonly List<SyntaxReference> _declRefs = new();
        private readonly List<Location> _locations = new();
        private readonly List<Symbol> _members = new();
        private ImmutableArray<Symbol> _memberSnapshot;
        private Action? _memberLoader;
        private readonly Dictionary<(string name, int arity), List<NamedTypeSymbol>> _nestedTypesByName = new();

        private TypeSymbol? _defaultBaseType;
        private bool _defaultBaseTypeSet;

        private TypeSymbol? _declaredBaseType;
        private bool _declaredBaseTypeSet;

        private ImmutableArray<TypeSymbol> _declaredInterfaces;
        private bool _declaredInterfacesSet;

        private TypeSymbol? _enumUnderlyingType;
        private bool _enumUnderlyingTypeSet;

        private ImmutableArray<TypeParameterSymbol> _typeParameters;
        private readonly List<AttributeData> _attributes = new();
        public override bool IsSealed => _isSealed;
        public override bool IsAbstract => _isAbstract;
        internal bool IsUnsafe => _isUnsafe;
        public override bool IsRefLikeType => _isRefLikeType;
        internal void MarkRefLike() => _isRefLikeType = true;
        public override bool IsReadOnlyStruct => _isReadOnlyStruct;
        public override int Arity => _arity;
        public override Accessibility DeclaredAccessibility { get; }
        public override bool IsFromMetadata { get; }
        private bool _mayContainExtensionMembers;
        private bool _mayContainExtensionBlocks;
        internal override bool MayContainExtensionMembers => _mayContainExtensionMembers;
        internal override bool MayContainExtensionBlocks => _mayContainExtensionBlocks;
        internal override void MarkMayContainExtensionMembers(bool inBlock)
        {
            _mayContainExtensionMembers = true;
            _mayContainExtensionBlocks |= inBlock;
        }
        public override string Name { get; }
        public override Symbol? ContainingSymbol { get; }
        public override ImmutableArray<Location> Locations => _locations.ToImmutableArray();
        public override TypeKind TypeKind { get; }

        public override TypeSymbol? BaseType
            => _declaredBaseTypeSet ? _declaredBaseType
                : _defaultBaseTypeSet ? _defaultBaseType
                : null;

        public override ImmutableArray<TypeSymbol> Interfaces
            => _declaredInterfacesSet
                ? _declaredInterfaces
                : ImmutableArray<TypeSymbol>.Empty;

        public override bool IsReferenceType =>
            TypeKind is TypeKind.Class or TypeKind.Interface or TypeKind.Delegate;

        public override bool IsValueType => TypeKind is TypeKind.Struct or TypeKind.Enum;

        public override ImmutableArray<TypeParameterSymbol> TypeParameters
            => _typeParameters.IsDefault ? ImmutableArray<TypeParameterSymbol>.Empty : _typeParameters;

        public override TypeSymbol? EnumUnderlyingType => _enumUnderlyingTypeSet ? _enumUnderlyingType : null;
        internal void MarkSealed() => _isSealed = true;
        internal void MarkAbstract() => _isAbstract = true;
        internal void MarkUnsafe() => _isUnsafe = true;
        internal void SetEnumUnderlyingType(TypeSymbol underlyingType)
        {
            if (TypeKind != TypeKind.Enum)
                throw new InvalidOperationException("Enum underlying type can only be set on enum types.");

            if (_enumUnderlyingTypeSet)
                throw new InvalidOperationException($"Enum underlying type already set for '{Name}'.");

            _enumUnderlyingType = underlyingType;
            _enumUnderlyingTypeSet = true;
        }
        internal void SetDefaultBaseType(TypeSymbol? baseType)
        {
            if (_defaultBaseTypeSet) throw new InvalidOperationException("Default base type already set.");
            _defaultBaseTypeSet = true;
            _defaultBaseType = baseType;
        }
        internal void SetDeclaredBaseType(TypeSymbol? baseType)
        {
            if (_declaredBaseTypeSet) throw new InvalidOperationException("Declared base type already set.");
            _declaredBaseTypeSet = true;
            _declaredBaseType = baseType;
        }
        internal void SetDeclaredInterfaces(ImmutableArray<TypeSymbol> interfaces)
        {
            if (_declaredInterfacesSet)
                throw new InvalidOperationException("Declared interfaces already set.");

            _declaredInterfacesSet = true;
            _declaredInterfaces = interfaces.IsDefault
                ? ImmutableArray<TypeSymbol>.Empty
                : interfaces;
        }
        internal void AddSynthesizedInterface(TypeSymbol type)
        {
            if (!Interfaces.Any(i => LocalScopeBinder.AreSameType(i, type)))
            {
                _declaredInterfaces = Interfaces.Add(type);
                _declaredInterfacesSet = true;
            }
        }
        public void SetTypeParameters(ImmutableArray<TypeParameterSymbol> tps)
        {
            if (!_typeParameters.IsDefault) throw new InvalidOperationException("TypeParameters already set.");

            if (!tps.IsDefaultOrEmpty && tps.Length != _arity)
                throw new ArgumentException("TypeParameters length must match Arity.");

            if (tps.IsDefault && _arity != 0)
                throw new ArgumentException("TypeParameters must be set for generic types.");

            _typeParameters = tps;
        }
        public SourceNamedTypeSymbol(
            string name,
            Symbol? containing,
            TypeKind typeKind,
            int arity,
            Accessibility declaredAccessibility,
            bool isFromMetadata = false,
            bool isReadOnlyStruct = false,
            bool isRefLikeType = false,
            bool isSealed = false,
            bool isUnsafe = false)
        {
            Name = name;
            ContainingSymbol = containing;
            TypeKind = typeKind;

            _arity = arity < 0 ? throw new ArgumentOutOfRangeException(nameof(arity)) : arity;
            DeclaredAccessibility = declaredAccessibility;
            IsFromMetadata = isFromMetadata;
            _typeParameters = default;
            _isReadOnlyStruct = isReadOnlyStruct;
            _isRefLikeType = isRefLikeType;
            _isSealed = isSealed;
            _isUnsafe = isUnsafe;
        }

        public void AddDeclaration(SyntaxTree tree, SyntaxNode node)
        {
            _declRefs.Add(new SyntaxReference(tree, node));
            _locations.Add(new Location(tree, node.Span));
        }

        public override ImmutableArray<SyntaxReference> DeclaringSyntaxReferences => _declRefs.ToImmutableArray();

        public void AddMember(Symbol member)
        {
            _members.Add(member);
            _memberSnapshot = default;
        }

        internal void MoveMember(Symbol member, int index)
        {
            _members.Remove(member);
            _members.Insert(index, member);
            _memberSnapshot = default;
        }

        public void AddNestedType(NamedTypeSymbol type)
        {
            var key = (type.Name, type.Arity);
            if (!_nestedTypesByName.TryGetValue(key, out var list))
                _nestedTypesByName[key] = list = new List<NamedTypeSymbol>();
            list.Add(type);
            _members.Add(type);
            _memberSnapshot = default;
        }

        internal void SetMemberLoader(Action loader) => _memberLoader = loader;
        internal override IEnumerable<NamedTypeSymbol> GetNestedTypes() => _nestedTypesByName.Values.SelectMany(static list => list);
        public override ImmutableArray<Symbol> GetMembers()
        {
            if (_memberLoader is Action load)
            {
                _memberLoader = null;
                load();
            }
            if (_memberSnapshot.IsDefault)
                _memberSnapshot = _members.ToImmutableArray();
            return _memberSnapshot;
        }

        public override ImmutableArray<NamedTypeSymbol> GetTypeMembers(string name, int arity)
        {
            if (arity >= 0)
                return _nestedTypesByName.TryGetValue((name, arity), out var list)
                    ? list.ToImmutableArray()
                    : ImmutableArray<NamedTypeSymbol>.Empty;

            return _nestedTypesByName
                .Where(kv => kv.Key.name == name)
                .SelectMany(kv => kv.Value)
                .ToImmutableArray();
        }
        public override ImmutableArray<AttributeData> GetAttributes() => _attributes.ToImmutableArray();

        internal void AddAttribute(AttributeData a) => _attributes.Add(a);
    }
    /// <summary>Represents a local function declared within an executable body</summary>
    internal sealed class LocalFunctionSymbol : MethodSymbol
    {
        public override string Name { get; }
        public override Symbol? ContainingSymbol { get; }
        public override ImmutableArray<Location> Locations { get; }

        public LocalFunctionStatementSyntax Declaration { get; }

        private TypeSymbol _returnType;
        private bool _returnsByRefReadonly;
        private ImmutableArray<ParameterSymbol> _parameters;
        private ImmutableArray<TypeParameterSymbol> _typeParameters;
        public override TypeSymbol ReturnType => _returnType;
        public override bool ReturnsByRefReadonly => _returnsByRefReadonly;
        public override ImmutableArray<ParameterSymbol> Parameters => _parameters;
        public override ImmutableArray<TypeParameterSymbol> TypeParameters
            => _typeParameters.IsDefault ? ImmutableArray<TypeParameterSymbol>.Empty : _typeParameters;

        public override bool IsStatic { get; }
        public override bool IsConstructor => false;
        public override bool IsAsync { get; }
        public override bool IsExtern { get; }

        private readonly SyntaxReference _declRef;
        public override ImmutableArray<SyntaxReference> DeclaringSyntaxReferences => ImmutableArray.Create(_declRef);

        public LocalFunctionSymbol(
            string name,
            Symbol containing,
            LocalFunctionStatementSyntax declaration,
            SyntaxTree tree,
            ImmutableArray<Location> locations,
            bool isStatic,
            bool isAsync,
            bool isExtern)
        {
            Name = name;
            ContainingSymbol = containing;
            Declaration = declaration;

            _declRef = new SyntaxReference(tree, declaration);
            Locations = locations.IsDefault ? ImmutableArray<Location>.Empty : locations;

            IsStatic = isStatic;
            IsAsync = isAsync;
            IsExtern = isExtern;

            _returnType = new ErrorTypeSymbol("error", containing: null, locations: ImmutableArray<Location>.Empty);
            _parameters = ImmutableArray<ParameterSymbol>.Empty;
        }

        internal void SetSignature(TypeSymbol returnType, ImmutableArray<ParameterSymbol> parameters, bool returnsByRefReadonly = false)
        {
            _returnType = returnType;
            _returnsByRefReadonly = returnsByRefReadonly;
            _parameters = parameters.IsDefault ? ImmutableArray<ParameterSymbol>.Empty : parameters;
        }
        internal void SetTypeParameters(ImmutableArray<TypeParameterSymbol> typeParameters)
        {
            if (!_typeParameters.IsDefault)
                throw new InvalidOperationException("TypeParameters already set.");
            _typeParameters = typeParameters.IsDefault
                ? ImmutableArray<TypeParameterSymbol>.Empty
                : typeParameters;
        }
    }
    /// <summary>Represents a method-like declaration from source</summary>
    internal sealed class SourceMethodSymbol : MethodSymbol
    {
        private bool _isInitOnly;
        public override bool IsInitOnly => _isInitOnly || base.IsInitOnly;
        internal void MarkInitOnly() => _isInitOnly = true;
        public override string Name { get; }
        public override Symbol? ContainingSymbol { get; }
        public override ImmutableArray<Location> Locations { get; }
        private TypeSymbol _returnType;
        private bool _returnsByRefReadonly;
        public override TypeSymbol ReturnType => _returnType;
        public override bool ReturnsByRefReadonly => _returnsByRefReadonly;
        private ImmutableArray<ParameterSymbol> _parameters;
        public override ImmutableArray<ParameterSymbol> Parameters => _parameters;
        private ImmutableArray<TypeParameterSymbol> _typeParameters;
        public override ImmutableArray<TypeParameterSymbol> TypeParameters
            => _typeParameters.IsDefault ? ImmutableArray<TypeParameterSymbol>.Empty : _typeParameters;
        private MethodSymbol? _explicitInterfaceImplementation;
        public override MethodSymbol? ExplicitInterfaceImplementation
            => _explicitInterfaceImplementation;
        public override Accessibility DeclaredAccessibility { get; }
        public override bool IsStatic { get; }
        public override bool IsConstructor { get; }
        public override bool IsAsync => _isAsync;
        public override bool IsExtern { get; }
        private bool _isAsync;
        private bool _isVirtual;
        private bool _isAbstract;
        private bool _isOverride;
        private bool _isSealed;
        private MethodSymbol? _overridden;
        public override bool IsVirtual => _isVirtual;
        public override bool IsAbstract => _isAbstract;
        public override bool IsOverride => _isOverride;
        public override bool IsSealed => _isSealed;
        public override MethodSymbol? OverriddenMethod => _overridden;
        private readonly List<SyntaxReference> _declRefs = new();
        private readonly List<AttributeData> _attributes = new();
        public override ImmutableArray<SyntaxReference> DeclaringSyntaxReferences => _declRefs.ToImmutableArray();
        private readonly bool _isExtensionMethod;
        public override bool IsExtensionMethod => _isExtensionMethod;
        internal bool IsUnsafe { get; }
        internal SourcePropertySymbol? AssociatedProperty { get; private set; }
        private ExtensionMemberInfo? _extensionMember;
        internal override ExtensionMemberInfo? ExtensionMember => _extensionMember;
        internal void SetExtensionMember(ExtensionMemberInfo info) => _extensionMember = info;
        public SourceMethodSymbol(
            string name,
            Symbol containing,
            TypeSymbol returnType,
            ImmutableArray<TypeParameterSymbol> typeParameters,
            bool isStatic,
            bool isConstructor,
            bool isAsync,
            ImmutableArray<Location> locations,
            Accessibility declaredAccessibility = Accessibility.Public,
            bool isExtensionMethod = false,
            bool isUnsafe = false,
            bool isExtern = false)
        {
            Name = name;
            ContainingSymbol = containing;
            _returnType = returnType;
            _typeParameters = typeParameters;
            IsStatic = isStatic;
            IsConstructor = isConstructor;
            _isAsync = isAsync;
            IsExtern = isExtern;
            _isExtensionMethod = isExtensionMethod;
            IsUnsafe = isUnsafe;
            Locations = locations;
            DeclaredAccessibility = declaredAccessibility;
            _parameters = default;
        }
        internal void SetDispatchFlags(bool isVirtual, bool isAbstract, bool isOverride, bool isSealed)
        {
            _isVirtual = isVirtual;
            _isAbstract = isAbstract;
            _isOverride = isOverride;
            _isSealed = isSealed;
        }
        internal void SetExplicitInterfaceImplementation(MethodSymbol method)
        {
            _explicitInterfaceImplementation = method
                ?? throw new ArgumentNullException(nameof(method));
        }
        private bool _isExplicitDeclaration;
        public override bool IsExplicitInterfaceImplementation => _isExplicitDeclaration || _explicitInterfaceImplementation is not null;
        internal void MarkExplicitInterfaceDeclaration() => _isExplicitDeclaration = true;
        internal void SetOverriddenMethod(MethodSymbol overridden) => _overridden = overridden;
        internal bool ImplementsInterfaceMethodImplicitly { get; private set; }
        internal void MarkImplicitInterfaceImplementation() => ImplementsInterfaceMethodImplicitly = true;
        private List<MethodSymbol>? _implicitStaticInterfaceImplementations;
        /// <summary>Static abstract or virtual interface members this public static method implements by name</summary>
        internal IReadOnlyList<MethodSymbol> ImplicitStaticInterfaceImplementations
            => (IReadOnlyList<MethodSymbol>?)_implicitStaticInterfaceImplementations ?? Array.Empty<MethodSymbol>();
        internal void AddImplicitStaticInterfaceImplementation(MethodSymbol interfaceMethod)
            => (_implicitStaticInterfaceImplementations ??= new List<MethodSymbol>()).Add(interfaceMethod);
        internal void SetAssociatedProperty(SourcePropertySymbol property)
            => AssociatedProperty ??= property ?? throw new ArgumentNullException(nameof(property));
        internal bool IsEventAccessor { get; private set; }
        public override bool IsSpecialName => IsEventAccessor || base.IsSpecialName;
        internal void MarkEventAccessor() => IsEventAccessor = true;
        internal void SetTypeParameters(ImmutableArray<TypeParameterSymbol> typeParameters)
        {
            if (!_typeParameters.IsDefault) throw new InvalidOperationException("TypeParameters already set.");
            _typeParameters = typeParameters;
        }
        // The entry point of top-level statements turns async at its first await
        internal void MarkTopLevelAsync(TypeSymbol taskType)
        {
            _isAsync = true;
            SetReturnType(taskType);
        }

        internal void SetReturnType(TypeSymbol type, bool returnsByRefReadonly = false)
        {
            _returnType = type;
            _returnsByRefReadonly = returnsByRefReadonly;
        }
        public void SetParameters(ImmutableArray<ParameterSymbol> parameters)
        {
            if (!_parameters.IsDefault) throw new InvalidOperationException("Parameters already set.");
            _parameters = parameters;
        }
        public override ImmutableArray<AttributeData> GetAttributes() => _attributes.ToImmutableArray();
        internal void AddAttribute(AttributeData a) => _attributes.Add(a);
        public void AddDeclaration(SyntaxReference decl) => _declRefs.Add(decl);
    }
    /// <summary>Rewrites types by applying a type-parameter substitution map</summary>
    internal static class TypeSubstituter
    {
        internal static TypeSymbol Substitute(TypeSymbol type, TypeManager types, ImmutableDictionary<TypeParameterSymbol, TypeSymbol> map)
        {
            if (map.IsEmpty)
                return type;

            if (type is TypeParameterSymbol tp && map.TryGetValue(tp, out var repl))
                return repl;

            switch (type)
            {
                case ArrayTypeSymbol at:
                    {
                        var elem = Substitute(at.ElementType, types, map);
                        return ReferenceEquals(elem, at.ElementType) ? at : types.GetArrayType(elem, at.Rank, at.IsSZArray);
                    }
                case PointerTypeSymbol pt:
                    {
                        var p = Substitute(pt.PointedAtType, types, map);
                        return ReferenceEquals(p, pt.PointedAtType) ? pt : types.GetPointerType(p);
                    }
                case FunctionPointerTypeSymbol fp:
                    {
                        var returnType = Substitute(fp.ReturnType, types, map);
                        bool changed = !ReferenceEquals(returnType, fp.ReturnType);
                        var parameters = ImmutableArray.CreateBuilder<FunctionPointerParameter>(fp.Parameters.Length);
                        for (int i = 0; i < fp.Parameters.Length; i++)
                        {
                            var parameter = fp.Parameters[i];
                            var parameterType = Substitute(parameter.Type, types, map);
                            changed |= !ReferenceEquals(parameterType, parameter.Type);
                            parameters.Add(new FunctionPointerParameter(parameterType, parameter.RefKind));
                        }
                        return changed
                            ? types.GetFunctionPointerType(fp.CallingConvention, returnType, fp.ReturnRefKind, parameters.ToImmutable())
                            : fp;
                    }
                case TupleTypeSymbol tt:
                    {
                        var elems = tt.ElementTypes;
                        bool changed = false;
                        var b = ImmutableArray.CreateBuilder<TypeSymbol>(elems.Length);
                        for (int i = 0; i < elems.Length; i++)
                        {
                            var e = Substitute(elems[i], types, map);
                            if (!ReferenceEquals(e, elems[i])) changed = true;
                            b.Add(e);
                        }
                        return changed ? types.GetTupleType(b.ToImmutable(), tt.ElementNames) : tt;
                    }
                case ByRefTypeSymbol br:
                    {
                        var e = Substitute(br.ElementType, types, map);
                        return ReferenceEquals(e, br.ElementType) ? br : types.GetByRefType(e);
                    }
                case NamedTypeSymbol nt:
                    {
                        NamedTypeSymbol? newContaining = null;
                        bool changed = false;

                        if (nt.ContainingSymbol is NamedTypeSymbol containingNt)
                        {
                            var containingSub = Substitute(containingNt, types, map);
                            if (containingSub is NamedTypeSymbol containingNamed)
                            {
                                newContaining = containingNamed;
                                if (!ReferenceEquals(containingNamed, containingNt))
                                    changed = true;
                            }
                        }

                        var srcArgs = nt.TypeArguments;
                        ImmutableArray<TypeSymbol> newArgs =
                            srcArgs.IsDefault ? ImmutableArray<TypeSymbol>.Empty : srcArgs;

                        if (!srcArgs.IsDefaultOrEmpty)
                        {
                            var b = ImmutableArray.CreateBuilder<TypeSymbol>(srcArgs.Length);
                            for (int i = 0; i < srcArgs.Length; i++)
                            {
                                var a = Substitute(srcArgs[i], types, map);
                                if (!ReferenceEquals(a, srcArgs[i]))
                                    changed = true;
                                b.Add(a);
                            }
                            newArgs = b.ToImmutable();
                        }

                        if (!changed)
                            return nt;

                        return types.ConstructNamedType(nt.OriginalDefinition, newContaining, newArgs);
                    }


                default:
                    return type.SubstituteTypeParameters(types, map);
            }
        }
    }
    /// <summary>Projects a named type through substitutions from its containing type</summary>
    public class SubstitutedNamedTypeSymbol : NamedTypeSymbol
    {
        private readonly TypeManager _types;

        private readonly NamedTypeSymbol _originalDefinition;
        private readonly ImmutableArray<TypeSymbol> _typeArguments;

        public override NamedTypeSymbol OriginalDefinition => _originalDefinition;
        public override ImmutableArray<TypeSymbol> TypeArguments => _typeArguments;

        internal NamedTypeSymbol? ContainingTypeOpt { get; }
        internal ImmutableDictionary<TypeParameterSymbol, TypeSymbol> SubstitutionMap { get; }

        private bool _membersInitialized;
        private ImmutableArray<Symbol> _members;
        private ImmutableArray<Symbol> _originalMembers;

        private TypeSymbol? _originalBaseType;
        private TypeSymbol? _baseType;

        private ImmutableArray<TypeSymbol> _lazyInterfaces;
        private bool _lazyInterfacesInitialized;
        public override Accessibility DeclaredAccessibility => _originalDefinition.DeclaredAccessibility;
        public override bool IsFromMetadata => _originalDefinition.IsFromMetadata;
        public override bool IsSealed => _originalDefinition.IsSealed;
        public override bool IsRefLikeType => _originalDefinition.IsRefLikeType;
        public override bool IsReadOnlyStruct => _originalDefinition.IsReadOnlyStruct;
        public override bool IsRecord => _originalDefinition.IsRecord;
        public override bool IsAbstract => _originalDefinition.IsAbstract;
        internal SubstitutedNamedTypeSymbol(
            TypeManager types,
            NamedTypeSymbol originalDefinition,
            NamedTypeSymbol? containingTypeOpt,
            ImmutableArray<TypeSymbol> typeArguments,
            ImmutableDictionary<TypeParameterSymbol, TypeSymbol> substitutionMap)
        {
            _types = types;
            _originalDefinition = originalDefinition;
            ContainingTypeOpt = containingTypeOpt;
            _typeArguments = typeArguments.IsDefault ? ImmutableArray<TypeSymbol>.Empty : typeArguments;
            SubstitutionMap = substitutionMap;
            _members = default;
        }
        public override string Name
        {
            get
            {
                if (_originalDefinition.Arity == 0 || _typeArguments.Length != _originalDefinition.Arity)
                    return _originalDefinition.Name;

                var sb = new StringBuilder();
                sb.Append(_originalDefinition.Name);
                sb.Append('<');
                for (int i = 0; i < _typeArguments.Length; i++)
                {
                    if (i != 0) sb.Append(", ");
                    sb.Append(_typeArguments[i].Name);
                }
                sb.Append('>');
                return sb.ToString();
            }
        }
        public override TypeSymbol? EnumUnderlyingType
        {
            get
            {
                var ut = _originalDefinition.EnumUnderlyingType;
                return ut is null ? null : TypeSubstituter.Substitute(ut, _types, SubstitutionMap);
            }
        }
        public override ImmutableArray<TypeSymbol> Interfaces
        {
            get
            {
                var src = _originalDefinition.Interfaces;
                if (_lazyInterfacesInitialized && _lazyInterfaces.Length == src.Length)
                    return _lazyInterfaces;

                _lazyInterfacesInitialized = true;

                if (src.IsDefaultOrEmpty)
                    return _lazyInterfaces = ImmutableArray<TypeSymbol>.Empty;

                var b = ImmutableArray.CreateBuilder<TypeSymbol>(src.Length);
                for (int i = 0; i < src.Length; i++)
                    b.Add(TypeSubstituter.Substitute(src[i], _types, SubstitutionMap));

                return _lazyInterfaces = b.ToImmutable();
            }
        }
        public override Symbol? ContainingSymbol => ContainingTypeOpt ?? _originalDefinition.ContainingSymbol;
        public override ImmutableArray<Location> Locations => _originalDefinition.Locations;
        public override ImmutableArray<SyntaxReference> DeclaringSyntaxReferences => _originalDefinition.DeclaringSyntaxReferences;

        public override TypeKind TypeKind => _originalDefinition.TypeKind;
        public override SpecialType SpecialType => _originalDefinition.SpecialType;
        public override bool IsReferenceType => _originalDefinition.IsReferenceType;
        public override bool IsValueType => _originalDefinition.IsValueType;

        public override int Arity => _originalDefinition.Arity;
        public override ImmutableArray<TypeParameterSymbol> TypeParameters => _originalDefinition.TypeParameters;

        public override TypeSymbol? BaseType
        {
            get
            {
                var bt = _originalDefinition.BaseType;
                if (ReferenceEquals(bt, _originalBaseType)) return _baseType;
                _originalBaseType = bt;
                _baseType = bt is null ? null : TypeSubstituter.Substitute(bt, _types, SubstitutionMap);
                return _baseType;
            }
        }

        public override ImmutableArray<Symbol> GetMembers()
        {
            var orig = _originalDefinition.GetMembers();
            if (_membersInitialized && _originalMembers == orig) return _members;
            _membersInitialized = true;
            _originalMembers = orig;
            var b = ImmutableArray.CreateBuilder<Symbol>(orig.Length);

            for (int i = 0; i < orig.Length; i++)
            {
                var m = orig[i];
                switch (m)
                {
                    case NamedTypeSymbol nt:
                        b.Add(_types.SubstituteNamedType(nt, this));
                        break;

                    case MethodSymbol ms:
                        b.Add(new SubstitutedMethodSymbol(ms, this, _types, SubstitutionMap));
                        break;

                    case FieldSymbol fs:
                        b.Add(new SubstitutedFieldSymbol(fs, this, _types, SubstitutionMap));
                        break;

                    case PropertySymbol ps:
                        b.Add(new SubstitutedPropertySymbol(ps, this, _types, SubstitutionMap));
                        break;

                    case EventSymbol es:
                        b.Add(new SubstitutedEventSymbol(es, this, _types, SubstitutionMap));
                        break;

                    default:
                        b.Add(m);
                        break;
                }
            }

            _members = b.ToImmutable();
            return _members;
        }

        public override ImmutableArray<NamedTypeSymbol> GetTypeMembers(string name, int arity)
        {
            var nested = _originalDefinition.GetTypeMembers(name, arity);
            if (nested.IsDefaultOrEmpty)
                return nested;

            var b = ImmutableArray.CreateBuilder<NamedTypeSymbol>(nested.Length);
            for (int i = 0; i < nested.Length; i++)
                b.Add(_types.SubstituteNamedType(nested[i], this));

            return b.ToImmutable();
        }
    }
    /// <summary>A ValueTuple instance as a tuple, with the names its elements may have</summary>
    public sealed class TupleTypeSymbol : SubstitutedNamedTypeSymbol
    {
        /// <summary>Elements past the seventh live in a tuple of their own, the field Rest</summary>
        internal const int RestIndex = 7;

        private ImmutableArray<Symbol> _declaredMembers;
        private ImmutableArray<Symbol> _members;

        public ImmutableArray<TypeSymbol> ElementTypes { get; }
        public ImmutableArray<string?> ElementNames { get; }
        public int Cardinality => ElementTypes.Length;

        public override string Name
        {
            get
            {
                if (Cardinality == 1)
                    return base.Name;

                var sb = new StringBuilder();
                sb.Append('(');
                for (int i = 0; i < Cardinality; i++)
                {
                    if (i != 0) sb.Append(", ");
                    sb.Append(ElementTypes[i].Name);
                    if (ElementNames[i] is string name)
                        sb.Append(' ').Append(name);
                }
                return sb.Append(')').ToString();
            }
        }

        internal TupleTypeSymbol(
            TypeManager types,
            NamedTypeSymbol definition,
            ImmutableArray<TypeSymbol> typeArguments,
            ImmutableDictionary<TypeParameterSymbol, TypeSymbol> substitutionMap,
            ImmutableArray<TypeSymbol> elementTypes,
            ImmutableArray<string?> elementNames)
            : base(types, definition, containingTypeOpt: null, typeArguments, substitutionMap)
        {
            ElementTypes = elementTypes;
            ElementNames = elementNames;
        }

        public override ImmutableArray<Symbol> GetMembers()
        {
            ImmutableArray<Symbol> declared = base.GetMembers();
            if (_declaredMembers == declared)
                return _members;

            var members = declared.ToBuilder();
            for (int i = 0; i < Cardinality; i++)
            {
                string itemName = ItemName(i);
                if (i >= RestIndex)
                    members.Add(new TupleElementFieldSymbol(itemName, this, i));
                if (ElementNames[i] is string name && name != itemName)
                    members.Add(new TupleElementFieldSymbol(name, this, i));
            }

            _declaredMembers = declared;
            return _members = members.ToImmutable();
        }

        internal FieldSymbol GetElement(int index) => GetField(ItemName(index));

        internal FieldSymbol GetField(string name)
        {
            foreach (Symbol member in GetMembers())
            {
                if (member is FieldSymbol field && field.Name == name)
                    return field;
            }
            throw new InvalidOperationException($"Field '{name}' not found in '{Name}'.");
        }

        private static string ItemName(int index) => "Item" + (index + 1).ToString();

        /// <summary>The elements of a ValueTuple with these type arguments, or default if its eighth is not a tuple</summary>
        internal static ImmutableArray<TypeSymbol> GetElementTypes(ImmutableArray<TypeSymbol> typeArguments)
        {
            if (typeArguments.Length <= RestIndex)
                return typeArguments;

            return typeArguments[RestIndex] is TupleTypeSymbol rest
                ? typeArguments.RemoveAt(RestIndex).AddRange(rest.ElementTypes)
                : default;
        }

        /// <summary>The only position where an element may have a name that ValueTuple declares, 0 for nowhere, or -1 for any other name</summary>
        internal static int GetReservedPosition(string name)
        {
            if (name is "CompareTo" or "Deconstruct" or "Equals" or "GetHashCode" or "Rest" or "ToString")
                return 0;

            return name.StartsWith("Item", StringComparison.Ordinal) &&
                int.TryParse(name.AsSpan(4), NumberStyles.None, CultureInfo.InvariantCulture, out int position) &&
                position > 0 && ItemName(position - 1) == name
                ? position
                : -1;
        }
    }
    /// <summary>Projects a field through its containing type substitutions</summary>
    internal sealed class SubstitutedFieldSymbol : FieldSymbol
    {
        private readonly FieldSymbol _original;
        private readonly TypeSymbol _type;

        public override string Name => _original.Name;
        public override Symbol? ContainingSymbol { get; }
        public override ImmutableArray<Location> Locations => _original.Locations;

        public override bool IsStatic => _original.IsStatic;
        public override bool IsConst => _original.IsConst;
        public override bool IsReadOnly => _original.IsReadOnly;
        public override Optional<object> ConstantValueOpt => _original.ConstantValueOpt;
        public override FieldSymbol OriginalDefinition => _original.OriginalDefinition;

        public override TypeSymbol Type => _type;
        public override Accessibility DeclaredAccessibility => _original.DeclaredAccessibility;
        public override bool IsFromMetadata => _original.IsFromMetadata;
        public SubstitutedFieldSymbol(FieldSymbol original, NamedTypeSymbol containing, TypeManager types, ImmutableDictionary<TypeParameterSymbol, TypeSymbol> map)
        {
            _original = original;
            ContainingSymbol = containing;
            _type = TypeSubstituter.Substitute(original.Type, types, map);
        }
    }
    /// <summary>Projects a property through its containing type substitutions</summary>
    internal sealed class SubstitutedPropertySymbol : PropertySymbol
    {
        private readonly PropertySymbol _original;
        private readonly TypeManager _types;
        private readonly ImmutableDictionary<TypeParameterSymbol, TypeSymbol> _map;
        private readonly TypeSymbol _type;
        private readonly MethodSymbol? _getMethod;
        private readonly MethodSymbol? _setMethod;
        private readonly ImmutableArray<ParameterSymbol> _parameters;
        private PropertySymbol? _explicitInterfaceImplementation;
        private bool _explicitInterfaceImplementationInitialized;

        public override string Name => _original.Name;
        public override Symbol? ContainingSymbol { get; }
        public override ImmutableArray<Location> Locations => _original.Locations;
        public override ImmutableArray<SyntaxReference> DeclaringSyntaxReferences => _original.DeclaringSyntaxReferences;
        public override Accessibility DeclaredAccessibility => _original.DeclaredAccessibility;
        public override bool IsFromMetadata => _original.IsFromMetadata;
        public override TypeSymbol Type => _type;
        public override bool IsExplicitInterfaceImplementation => _original.IsExplicitInterfaceImplementation;
        public override PropertySymbol? ExplicitInterfaceImplementation
        {
            get
            {
                if (_explicitInterfaceImplementationInitialized)
                    return _explicitInterfaceImplementation;

                _explicitInterfaceImplementationInitialized = true;

                PropertySymbol? impl = _original.ExplicitInterfaceImplementation;
                if (impl is null)
                    return null;

                if (impl.ContainingSymbol is NamedTypeSymbol owner)
                {
                    var substitutedOwner = (NamedTypeSymbol)TypeSubstituter.Substitute(owner, _types, _map);
                    _explicitInterfaceImplementation =
                        new SubstitutedPropertySymbol(impl, substitutedOwner, _types, _map);
                }
                else
                {
                    _explicitInterfaceImplementation = impl;
                }

                return _explicitInterfaceImplementation;
            }
        }
        public override bool IsStatic => _original.IsStatic;
        public override bool HasGet => _getMethod is not null;
        public override bool HasSet => _setMethod is not null;
        public override MethodSymbol? GetMethod => _getMethod;
        public override MethodSymbol? SetMethod => _setMethod;
        public override ImmutableArray<ParameterSymbol> Parameters => _parameters;
        public override ImmutableArray<AttributeData> GetAttributes() => _original.GetAttributes();
        public SubstitutedPropertySymbol(
            PropertySymbol original,
            NamedTypeSymbol containing,
            TypeManager types,
            ImmutableDictionary<TypeParameterSymbol, TypeSymbol> map)
        {
            _original = original;
            _types = types;
            _map = map;
            ContainingSymbol = containing;

            _type = TypeSubstituter.Substitute(original.Type, types, map);

            if (original.GetMethod is MethodSymbol gm)
                _getMethod = new SubstitutedMethodSymbol(gm, containing, types, map);

            if (original.SetMethod is MethodSymbol sm)
                _setMethod = new SubstitutedMethodSymbol(sm, containing, types, map);

            var ps = original.Parameters;
            if (ps.IsDefaultOrEmpty)
            {
                _parameters = ImmutableArray<ParameterSymbol>.Empty;
            }
            else
            {
                var b = ImmutableArray.CreateBuilder<ParameterSymbol>(ps.Length);
                for (int i = 0; i < ps.Length; i++)
                {
                    var p = ps[i];
                    var pt = TypeSubstituter.Substitute(p.Type, types, map);
                    b.Add(new ParameterSymbol(
                        p.Name, this, pt, p.Locations,
                        isReadOnlyRef: p.IsReadOnlyRef,
                        refKind: p.RefKind,
                        isScoped: p.IsScoped,
                        hasExplicitDefault: p.HasExplicitDefault,
                        defaultValueOpt: p.DefaultValueOpt));
                }
                _parameters = b.ToImmutable();
            }
        }
    }
    /// <summary>Projects a method through its containing type substitutions</summary>
    internal sealed class SubstitutedMethodSymbol : MethodSymbol
    {
        private readonly MethodSymbol _original;
        private readonly TypeManager _types;
        private readonly ImmutableDictionary<TypeParameterSymbol, TypeSymbol> _map;
        private readonly TypeSymbol _returnType;
        private readonly ImmutableArray<ParameterSymbol> _parameters;
        private MethodSymbol? _explicitInterfaceImplementation;
        private bool _explicitInterfaceImplementationInitialized;
        public override string Name => _original.Name;
        public override Symbol? ContainingSymbol { get; }
        public override ImmutableArray<Location> Locations => _original.Locations;
        public override ImmutableArray<SyntaxReference> DeclaringSyntaxReferences => _original.DeclaringSyntaxReferences;
        public override Accessibility DeclaredAccessibility => _original.DeclaredAccessibility;
        public override bool IsFromMetadata => _original.IsFromMetadata;
        public override bool IsStatic => _original.IsStatic;
        public override bool IsConstructor => _original.IsConstructor;
        public override bool IsAsync => _original.IsAsync;
        public override bool IsExtern => _original.IsExtern;
        public override bool IsExtensionMethod => _original.IsExtensionMethod;
        public override bool IsVirtual => _original.IsVirtual;
        public override bool IsAbstract => _original.IsAbstract;
        public override bool IsOverride => _original.IsOverride;
        public override bool IsSealed => _original.IsSealed;
        public override ImmutableArray<TypeParameterSymbol> TypeParameters => _original.TypeParameters;
        internal override ExtensionMemberInfo? ExtensionMember => _original.ExtensionMember;
        public override TypeSymbol ReturnType => _returnType;
        public override bool ReturnsByRefReadonly => _original.ReturnsByRefReadonly;
        public override bool IsInitOnly => _original.IsInitOnly;
        public override ImmutableArray<ParameterSymbol> Parameters => _parameters;
        public override MethodSymbol OriginalDefinition => _original.OriginalDefinition;
        public override bool IsExplicitInterfaceImplementation => _original.IsExplicitInterfaceImplementation;
        public override MethodSymbol? ExplicitInterfaceImplementation
        {
            get
            {
                if (_explicitInterfaceImplementationInitialized)
                    return _explicitInterfaceImplementation;

                _explicitInterfaceImplementationInitialized = true;

                var impl = _original.ExplicitInterfaceImplementation;
                if (impl is null)
                    return null;

                if (impl.ContainingSymbol is NamedTypeSymbol owner)
                {
                    var substitutedOwner = (NamedTypeSymbol)TypeSubstituter.Substitute(owner, _types, _map);
                    _explicitInterfaceImplementation =
                        new SubstitutedMethodSymbol(impl, substitutedOwner, _types, _map);
                }
                else
                {
                    _explicitInterfaceImplementation = impl;
                }

                return _explicitInterfaceImplementation;
            }
        }
        public override MethodSymbol? OverriddenMethod
        {
            get
            {
                var overridden = _original.OverriddenMethod;
                if (overridden is null)
                    return null;

                if (overridden.ContainingSymbol is NamedTypeSymbol owner)
                {
                    var substitutedOwner = (NamedTypeSymbol)TypeSubstituter.Substitute(owner, _types, _map);
                    return new SubstitutedMethodSymbol(overridden, substitutedOwner, _types, _map);
                }

                return overridden;
            }
        }
        public override ImmutableArray<AttributeData> GetAttributes() => _original.GetAttributes();
        public SubstitutedMethodSymbol(
            MethodSymbol original,
            NamedTypeSymbol containing,
            TypeManager types,
            ImmutableDictionary<TypeParameterSymbol, TypeSymbol> map)
        {
            _original = original;
            ContainingSymbol = containing;
            _types = types;
            _map = map;
            _returnType = TypeSubstituter.Substitute(original.ReturnType, types, map);

            var ps = original.Parameters;
            var b = ImmutableArray.CreateBuilder<ParameterSymbol>(ps.Length);
            for (int i = 0; i < ps.Length; i++)
            {
                var p = ps[i];
                var pt = TypeSubstituter.Substitute(p.Type, types, map);
                b.Add(new ParameterSymbol(
                    p.Name, this, pt, p.Locations,
                    isReadOnlyRef: p.IsReadOnlyRef,
                    refKind: p.RefKind,
                    isScoped: p.IsScoped,
                    isParams: p.IsParams,
                    hasExplicitDefault: p.HasExplicitDefault,
                    defaultValueOpt: p.DefaultValueOpt));
            }
            _parameters = b.ToImmutable();
        }
    }
    /// <summary>Represents a generic method with concrete type arguments</summary>
    internal sealed class ConstructedMethodSymbol : MethodSymbol
    {
        private readonly MethodSymbol _definition;
        private readonly TypeSymbol _returnType;
        private readonly ImmutableArray<ParameterSymbol> _parameters;
        private readonly ImmutableArray<TypeSymbol> _typeArguments;
        public override MethodSymbol OriginalDefinition => _definition.OriginalDefinition;
        public override ImmutableArray<TypeSymbol> TypeArguments => _typeArguments;
        public override string Name => _definition.Name;
        public override Symbol? ContainingSymbol => _definition.ContainingSymbol;
        public override ImmutableArray<Location> Locations => _definition.Locations;
        public override ImmutableArray<SyntaxReference> DeclaringSyntaxReferences => _definition.DeclaringSyntaxReferences;
        public override Accessibility DeclaredAccessibility => _definition.DeclaredAccessibility;
        public override bool IsFromMetadata => _definition.IsFromMetadata;
        public override bool IsStatic => _definition.IsStatic;
        public override bool IsConstructor => _definition.IsConstructor;
        public override bool IsAsync => _definition.IsAsync;
        public override bool IsExtern => _definition.IsExtern;
        public override bool IsExtensionMethod => _definition.IsExtensionMethod;
        public override bool IsVirtual => _definition.IsVirtual;
        public override bool IsAbstract => _definition.IsAbstract;
        public override bool IsOverride => _definition.IsOverride;
        public override bool IsSealed => _definition.IsSealed;
        public override ImmutableArray<TypeParameterSymbol> TypeParameters => _definition.TypeParameters;
        internal override ExtensionMemberInfo? ExtensionMember => _definition.ExtensionMember;

        public override TypeSymbol ReturnType => _returnType;
        public override bool ReturnsByRefReadonly => _definition.ReturnsByRefReadonly;
        public override bool IsInitOnly => _definition.IsInitOnly;
        public override ImmutableArray<ParameterSymbol> Parameters => _parameters;
        public override ImmutableArray<AttributeData> GetAttributes() => _definition.GetAttributes();
        public ConstructedMethodSymbol(MethodSymbol definition, ImmutableArray<TypeSymbol> typeArguments, TypeManager types)
        {
            _definition = definition;
            _typeArguments = typeArguments.IsDefault ? ImmutableArray<TypeSymbol>.Empty : typeArguments;

            var tps = definition.TypeParameters;
            var map = ImmutableDictionary<TypeParameterSymbol, TypeSymbol>.Empty;

            if (!tps.IsDefaultOrEmpty && _typeArguments.Length == tps.Length)
            {
                var mb = map.ToBuilder();
                for (int i = 0; i < tps.Length; i++)
                    mb[tps[i]] = _typeArguments[i];
                map = mb.ToImmutable();
            }

            _returnType = TypeSubstituter.Substitute(definition.ReturnType, types, map);

            var ps = definition.Parameters;
            var b = ImmutableArray.CreateBuilder<ParameterSymbol>(ps.Length);
            for (int i = 0; i < ps.Length; i++)
            {
                var p = ps[i];
                var pt = TypeSubstituter.Substitute(p.Type, types, map);
                b.Add(new ParameterSymbol(
                    p.Name,
                    this,
                    pt,
                    p.Locations,
                    isReadOnlyRef: p.IsReadOnlyRef,
                    refKind: p.RefKind,
                    isScoped: p.IsScoped,
                    isParams: p.IsParams,
                    hasExplicitDefault: p.HasExplicitDefault,
                    defaultValueOpt: p.DefaultValueOpt));
            }
            _parameters = b.ToImmutable();
        }
    }
    /// <summary>Provides a mutable namespace used to build synthetic symbol graphs</summary>
    internal sealed class SyntheticNamespaceSymbol : NamespaceSymbol
    {
        private readonly Dictionary<string, SyntheticNamespaceSymbol> _namespaces = new(StringComparer.Ordinal);
        private readonly Dictionary<(string name, int arity), List<NamedTypeSymbol>> _types = new();

        public override string Name { get; }
        public override Symbol? ContainingSymbol { get; }
        public override bool IsGlobalNamespace { get; }
        public override ImmutableArray<Location> Locations => ImmutableArray<Location>.Empty;

        public SyntheticNamespaceSymbol(string name, Symbol? containing, bool isGlobal)
        {
            Name = name;
            ContainingSymbol = containing;
            IsGlobalNamespace = isGlobal;
        }

        public SyntheticNamespaceSymbol GetOrAddNamespace(string name)
        {
            if (!_namespaces.TryGetValue(name, out var ns))
                _namespaces[name] = ns = new SyntheticNamespaceSymbol(name, this, isGlobal: false);
            return ns;
        }

        public void AddType(NamedTypeSymbol type)
        {
            var key = (type.Name, type.Arity);
            if (!_types.TryGetValue(key, out var list))
                _types[key] = list = new List<NamedTypeSymbol>();
            list.Add(type);
            InvalidateExtensionContainerTypes();
        }

        public override ImmutableArray<NamespaceSymbol> GetNamespaceMembers()
            => _namespaces.Values.Cast<NamespaceSymbol>().ToImmutableArray();

        public override ImmutableArray<NamedTypeSymbol> GetTypeMembers(string name, int arity)
        {
            if (arity >= 0)
                return _types.TryGetValue((name, arity), out var list)
                    ? list.ToImmutableArray()
                    : ImmutableArray<NamedTypeSymbol>.Empty;

            return _types
                .Where(kv => kv.Key.name == name)
                .SelectMany(kv => kv.Value)
                .ToImmutableArray();
        }
        public override ImmutableArray<NamedTypeSymbol> GetTypeMembers()
        {
            if (_types.Count == 0)
                return ImmutableArray<NamedTypeSymbol>.Empty;
            var b = ImmutableArray.CreateBuilder<NamedTypeSymbol>();
            foreach (var kv in _types)
            {
                var list = kv.Value;
                for (int i = 0; i < list.Count; i++)
                    b.Add(list[i]);
            }
            return b.ToImmutable();
        }
    }
    /// <summary>Represents a predefined type supplied by the core type system</summary>
    internal sealed class SpecialNamedTypeSymbol : NamedTypeSymbol
    {
        private bool _isSealed;
        internal bool IsUnsafe { get; private set; }
        public override string Name { get; }
        public override Symbol? ContainingSymbol { get; }
        public override ImmutableArray<Location> Locations => ImmutableArray<Location>.Empty;
        public override TypeKind TypeKind { get; }
        public override SpecialType SpecialType { get; }
        public override bool IsReferenceType { get; }
        public override bool IsValueType { get; }
        public override bool IsSealed => _isSealed;
        public override TypeSymbol? BaseType { get; }
        public override int Arity => 0;
        private ImmutableArray<TypeSymbol> _interfaces = ImmutableArray<TypeSymbol>.Empty;
        public override ImmutableArray<TypeSymbol> Interfaces => _interfaces;
        private readonly List<Symbol> _members = new();
        private ImmutableArray<Symbol> _memberSnapshot;
        private Action? _memberLoader;
        private readonly Dictionary<(string name, int arity), List<NamedTypeSymbol>> _nestedTypesByName = new();
        private Accessibility _declaredAccessibility;
        public override Accessibility DeclaredAccessibility => _declaredAccessibility;
        public override bool IsFromMetadata => true;
        public override ImmutableArray<TypeParameterSymbol> TypeParameters => ImmutableArray<TypeParameterSymbol>.Empty;
        public SpecialNamedTypeSymbol(
            string name,
            Symbol containing,
            TypeKind typeKind,
            SpecialType specialType,
            bool isRef,
            bool isVal,
            TypeSymbol? baseType)
        {
            Name = name;
            ContainingSymbol = containing;
            TypeKind = typeKind;
            SpecialType = specialType;
            IsReferenceType = isRef;
            IsValueType = isVal;
            BaseType = baseType;
        }
        private bool _mayContainExtensionMembers;
        private bool _mayContainExtensionBlocks;
        internal override bool MayContainExtensionMembers => _mayContainExtensionMembers;
        internal override bool MayContainExtensionBlocks => _mayContainExtensionBlocks;
        internal override void MarkMayContainExtensionMembers(bool inBlock)
        {
            _mayContainExtensionMembers = true;
            _mayContainExtensionBlocks |= inBlock;
        }
        internal void MarkSealed() => _isSealed = true;
        internal void MarkUnsafe() => IsUnsafe = true;
        internal void SetDeclaredInterfaces(ImmutableArray<TypeSymbol> interfaces) => _interfaces = interfaces;
        internal void SetDeclaredAccessibility(Accessibility accessibility) => _declaredAccessibility = accessibility;
        internal void AddMember(Symbol member)
        {
            _members.Add(member);
            _memberSnapshot = default;
        }
        internal void AddNestedType(NamedTypeSymbol type)
        {
            var key = (type.Name, type.Arity);
            if (!_nestedTypesByName.TryGetValue(key, out var list))
                _nestedTypesByName[key] = list = new List<NamedTypeSymbol>();
            list.Add(type);
            _members.Add(type);
            _memberSnapshot = default;
        }
        internal void SetMemberLoader(Action loader) => _memberLoader = loader;
        internal override IEnumerable<NamedTypeSymbol> GetNestedTypes() => _nestedTypesByName.Values.SelectMany(static list => list);
        public override ImmutableArray<Symbol> GetMembers()
        {
            if (_memberLoader is Action load)
            {
                _memberLoader = null;
                load();
            }
            if (_memberSnapshot.IsDefault)
                _memberSnapshot = _members.ToImmutableArray();
            return _memberSnapshot;
        }
        public override ImmutableArray<NamedTypeSymbol> GetTypeMembers(string name, int arity)
        {
            if (arity >= 0)
                return _nestedTypesByName.TryGetValue((name, arity), out var list)
                    ? list.ToImmutableArray()
                    : ImmutableArray<NamedTypeSymbol>.Empty;
            return _nestedTypesByName
                .Where(kv => kv.Key.name == name)
                .SelectMany(kv => kv.Value)
                .ToImmutableArray();
        }
    }
    /// <summary>Presents two namespace symbols as one combined namespace</summary>
    /// <remarks>Both inputs are expected to describe the same namespace</remarks>
    internal sealed class MergedNamespaceSymbol : NamespaceSymbol
    {
        private readonly NamespaceSymbol _a;
        private readonly NamespaceSymbol _b;
        private readonly Dictionary<(NamespaceSymbol, NamespaceSymbol), MergedNamespaceSymbol> _mergedMembers = new();

        public MergedNamespaceSymbol(NamespaceSymbol a, NamespaceSymbol b)
        {
            _a = a;
            _b = b;
        }

        public override string Name => _a.Name;
        public override Symbol? ContainingSymbol => _a.ContainingSymbol;
        public override bool IsGlobalNamespace => _a.IsGlobalNamespace || _b.IsGlobalNamespace;
        public override ImmutableArray<Location> Locations => ImmutableArray<Location>.Empty;

        public override ImmutableArray<NamespaceSymbol> GetNamespaceMembers()
        {
            var all = _a.GetNamespaceMembers().Concat(_b.GetNamespaceMembers());

            return all
                .GroupBy(ns => ns.Name, StringComparer.Ordinal)
                .Select(g =>
                {
                    NamespaceSymbol merged = g.First();
                    foreach (var next in g.Skip(1))
                        merged = Merge(merged, next);
                    return merged;
                })
                .ToImmutableArray();
        }

        // Lookups dedupe namespaces by reference, so the same pair must always merge into the same symbol
        private MergedNamespaceSymbol Merge(NamespaceSymbol a, NamespaceSymbol b)
        {
            if (!_mergedMembers.TryGetValue((a, b), out var merged))
            {
                merged = new MergedNamespaceSymbol(a, b);
                _mergedMembers.Add((a, b), merged);
            }
            return merged;
        }
        public override ImmutableArray<NamedTypeSymbol> GetTypeMembers(string name, int arity)
            => _a.GetTypeMembers(name, arity).AddRange(_b.GetTypeMembers(name, arity));
        public override ImmutableArray<NamedTypeSymbol> GetTypeMembers()
        {
            var a = _a.GetTypeMembers();
            var b = _b.GetTypeMembers();
            if (a.IsDefaultOrEmpty) return b;
            if (b.IsDefaultOrEmpty) return a;
            return a.AddRange(b);
        }
        internal override ImmutableArray<NamedTypeSymbol> GetExtensionContainerTypes(bool blocksOnly)
        {
            ImmutableArray<NamedTypeSymbol> a = _a.GetExtensionContainerTypes(blocksOnly);
            ImmutableArray<NamedTypeSymbol> b = _b.GetExtensionContainerTypes(blocksOnly);
            if (a.IsEmpty)
                return b;
            if (b.IsEmpty)
                return a;
            return a.AddRange(b);
        }
    }
    /// <summary>Represents a named or generated control-flow target</summary>
    public sealed class LabelSymbol : Symbol
    {
        public override SymbolKind Kind => SymbolKind.Label;
        public override string Name { get; }
        public override Symbol? ContainingSymbol { get; }
        public override ImmutableArray<Location> Locations => _locations.ToImmutableArray();
        public override ImmutableArray<SyntaxReference> DeclaringSyntaxReferences => _declRefs.ToImmutableArray();

        private readonly List<Location> _locations = new();
        private readonly List<SyntaxReference> _declRefs = new();

        internal bool IsDefined { get; private set; }

        internal LabelSymbol(string name, Symbol containing)
        {
            Name = name;
            ContainingSymbol = containing;
        }

        internal static LabelSymbol CreateGenerated(string debugName, MethodSymbol containing)
        {
            var label = new LabelSymbol(debugName, containing);
            label.IsDefined = true;
            return label;
        }

        internal bool TryDefine(SyntaxTree tree, SyntaxNode declarationNode)
        {
            if (IsDefined)
                return false;

            IsDefined = true;
            _locations.Add(new Location(tree, declarationNode.Span));
            _declRefs.Add(new SyntaxReference(tree, declarationNode));
            return true;
        }
    }
    /// <summary>Represents a method loaded from external metadata</summary>
    internal sealed class ExternalMethodSymbol : MethodSymbol
    {
        private MethodSymbol? _overriddenMethod;
        public override MethodSymbol? OverriddenMethod => _overriddenMethod;
        internal void SetOverriddenMethod(MethodSymbol method) => _overriddenMethod ??= method;
        private readonly bool _isVirtual;
        private readonly bool _isAbstract;
        private readonly bool _isOverride;
        private readonly bool _isSealed;
        private readonly bool _isExtensionMethod;
        private MethodSymbol? _explicitInterfaceImplementation;
        private ImmutableArray<TypeParameterSymbol> _typeParameters;
        private readonly List<AttributeData> _attributes = new();
        public override string Name { get; }
        public override Symbol? ContainingSymbol { get; }
        public override ImmutableArray<Location> Locations => ImmutableArray<Location>.Empty;
        public override MethodSymbol? ExplicitInterfaceImplementation => _explicitInterfaceImplementation;
        public override TypeSymbol ReturnType { get; }
        public override bool ReturnsByRefReadonly { get; }
        public override bool IsInitOnly { get; }
        public override ImmutableArray<ParameterSymbol> Parameters { get; }
        public override ImmutableArray<TypeParameterSymbol> TypeParameters
         => _typeParameters.IsDefault ? ImmutableArray<TypeParameterSymbol>.Empty : _typeParameters;
        public override Accessibility DeclaredAccessibility { get; }
        public override bool IsFromMetadata => true;
        public override bool IsStatic { get; }
        public override bool IsConstructor { get; }
        public override bool IsAsync => false;
        public override bool IsExtern { get; }
        public override bool IsExtensionMethod => _isExtensionMethod;
        public override bool IsVirtual => _isVirtual;
        public override bool IsAbstract => _isAbstract;
        public override bool IsOverride => _isOverride || _overriddenMethod is not null;
        public override bool IsSealed => _isSealed;
        private ExtensionMemberInfo? _extensionMember;
        internal override ExtensionMemberInfo? ExtensionMember => _extensionMember;
        internal void SetExtensionMember(ExtensionMemberInfo info) => _extensionMember = info;
        public ExternalMethodSymbol(
            string name,
            Symbol containing,
            TypeSymbol returnType,
            bool isStatic,
            bool isConstructor,
            ImmutableArray<(string name, TypeSymbol type)> parameters,
            Accessibility declaredAccessibility,
            bool isVirtual,
            bool isAbstract,
            bool isOverride,
            bool isSealed,
            bool isExtensionMethod,
            bool isExtern = false,
            bool returnsByRefReadonly = false,
            bool isInitOnly = false)
        {
            Name = name;
            ContainingSymbol = containing;
            ReturnType = returnType;
            ReturnsByRefReadonly = returnsByRefReadonly;
            IsInitOnly = isInitOnly;
            IsStatic = isStatic;
            IsConstructor = isConstructor;
            IsExtern = isExtern;
            DeclaredAccessibility = declaredAccessibility;
            _isVirtual = isVirtual;
            _isAbstract = isAbstract;
            _isOverride = isOverride;
            _isSealed = isSealed;
            _isExtensionMethod = isExtensionMethod;
            var ps = ImmutableArray.CreateBuilder<ParameterSymbol>(parameters.Length);
            for (int i = 0; i < parameters.Length; i++)
            {
                var p = parameters[i];
                ps.Add(new ParameterSymbol(
                    p.name,
                    this,
                    p.type,
                    ImmutableArray<Location>.Empty));
            }
            Parameters = ps.ToImmutable();
        }
        internal void SetTypeParameters(ImmutableArray<TypeParameterSymbol> tps)
            => _typeParameters = tps.IsDefault ? ImmutableArray<TypeParameterSymbol>.Empty : tps;
        internal void SetExplicitInterfaceImplementation(MethodSymbol method)
            => _explicitInterfaceImplementation = method ?? throw new ArgumentNullException(nameof(method));
        public override ImmutableArray<AttributeData> GetAttributes() => _attributes.ToImmutableArray();
        internal void AddAttribute(AttributeData a) => _attributes.Add(a);
    }
    /// <summary>Represents a field loaded from external metadata</summary>
    internal sealed class ExternalFieldSymbol : FieldSymbol
    {
        private readonly List<AttributeData> _attributes = new();
        public override string Name { get; }
        public override Symbol? ContainingSymbol { get; }
        public override ImmutableArray<Location> Locations => ImmutableArray<Location>.Empty;
        public override Accessibility DeclaredAccessibility { get; }
        public override bool IsFromMetadata => true;
        public override TypeSymbol Type { get; }
        public override bool IsStatic { get; }
        public override bool IsConst { get; }
        public override bool IsReadOnly { get; }
        public override Optional<object> ConstantValueOpt { get; }

        public ExternalFieldSymbol(
            string name,
            Symbol containing,
            TypeSymbol type,
            bool isStatic,
            bool isConst,
            bool isReadOnly,
            Accessibility declaredAccessibility,
            Optional<object> constantValueOpt)
        {
            Name = name;
            ContainingSymbol = containing;
            Type = type;
            IsStatic = isStatic;
            IsConst = isConst;
            IsReadOnly = isReadOnly;
            DeclaredAccessibility = declaredAccessibility;
            ConstantValueOpt = isConst ? constantValueOpt : Optional<object>.None;
        }
        public override ImmutableArray<AttributeData> GetAttributes() => _attributes.ToImmutableArray();
        internal void AddAttribute(AttributeData a) => _attributes.Add(a);
    }
    /// <summary>Represents a property loaded from external metadata</summary>
    internal sealed class ExternalPropertySymbol : PropertySymbol
    {
        private readonly List<AttributeData> _attributes = new();
        public override string Name { get; }
        public override Symbol? ContainingSymbol { get; }
        public override ImmutableArray<Location> Locations => ImmutableArray<Location>.Empty;
        public override Accessibility DeclaredAccessibility { get; }
        public override bool IsFromMetadata => true;
        public override TypeSymbol Type { get; }
        public override bool IsStatic { get; }

        public override MethodSymbol? GetMethod { get; }
        public override MethodSymbol? SetMethod { get; }

        public override bool HasGet => GetMethod is not null;
        public override bool HasSet => SetMethod is not null;

        private readonly ImmutableArray<ParameterSymbol> _parameters;
        public override ImmutableArray<ParameterSymbol> Parameters => _parameters;

        private PropertySymbol? _explicitInterfaceImplementation;
        public override PropertySymbol? ExplicitInterfaceImplementation => _explicitInterfaceImplementation;
        public ExternalPropertySymbol(
            string name,
            Symbol containing,
            TypeSymbol type,
            bool isStatic,
            Accessibility declaredAccessibility,
            MethodSymbol? getMethod,
            MethodSymbol? setMethod,
            ImmutableArray<ParameterSymbol> parameters)
        {
            Name = name;
            ContainingSymbol = containing;
            Type = type;
            IsStatic = isStatic;
            DeclaredAccessibility = declaredAccessibility;
            GetMethod = getMethod;
            SetMethod = setMethod;
            _parameters = parameters;
        }
        public override ImmutableArray<AttributeData> GetAttributes() => _attributes.ToImmutableArray();
        internal void SetExplicitInterfaceImplementation(PropertySymbol property)
            => _explicitInterfaceImplementation = property ?? throw new ArgumentNullException(nameof(property));
        internal void AddAttribute(AttributeData a) => _attributes.Add(a);
    }
    /// <summary>Represents a method implemented by a recognized intrinsic operation</summary>
    internal sealed class IntrinsicMethodSymbol : MethodSymbol
    {
        public override string Name { get; }
        public override Symbol? ContainingSymbol { get; }
        public override ImmutableArray<Location> Locations => ImmutableArray<Location>.Empty;

        public override TypeSymbol ReturnType { get; }
        public override ImmutableArray<ParameterSymbol> Parameters { get; }
        public override ImmutableArray<TypeParameterSymbol> TypeParameters => ImmutableArray<TypeParameterSymbol>.Empty;

        public override bool IsStatic => true;
        public override bool IsConstructor => false;
        public override bool IsAsync => false;

        public string IntrinsicName { get; }

        public IntrinsicMethodSymbol(
            string name,
            Symbol containing,
            TypeSymbol returnType,
            ImmutableArray<(string name, TypeSymbol type)> parameters,
            string intrinsicName)
        {
            Name = name;
            ContainingSymbol = containing;
            ReturnType = returnType;
            IntrinsicName = intrinsicName;

            var ps = ImmutableArray.CreateBuilder<ParameterSymbol>(parameters.Length);
            for (int i = 0; i < parameters.Length; i++)
            {
                var p = parameters[i];
                ps.Add(new ParameterSymbol(p.name, this, p.type, ImmutableArray<Location>.Empty));
            }
            Parameters = ps.ToImmutable();
        }
    }
}
