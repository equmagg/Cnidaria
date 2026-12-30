using System;
using System.Collections.Generic;
using System.Collections.Immutable;

namespace Cnidaria.Cs
{
    // Conversion classification and user-defined conversion lookup
    internal sealed partial class LocalScopeBinder : Binder
    {
        private Conversion ClassifyConversion(BoundExpression expr, TypeSymbol target, BindingContext context)
        {
            if (expr is BoundOutVarPendingExpression)
                return ClassifyOutVarPendingConversion(target);
            if (expr is BoundOutDiscardExpression discard)
                return ClassifyOutDiscardConversion(discard, target);
            if (expr is BoundUnboundImplicitObjectCreationExpression unbound)
                return CanBindTargetTypedObjectCreation(unbound, target, context)
                    ? new Conversion(ConversionKind.Identity)
                    : new Conversion(ConversionKind.None);
            if (expr is BoundUnboundConditionalExpression unboundConditional)
                return ClassifyConversion(unboundConditional.WhenTrue, target, context).IsImplicit &&
                       ClassifyConversion(unboundConditional.WhenFalse, target, context).IsImplicit
                    ? new Conversion(ConversionKind.Identity)
                    : new Conversion(ConversionKind.None);
            if (expr is BoundUnboundSwitchExpression unboundSwitch)
            {
                var switchSyntax = (SwitchExpressionSyntax)unboundSwitch.Syntax;
                for (int i = 0; i < unboundSwitch.Arms.Length; i++)
                {
                    if (switchSyntax.Arms[i].Expression is not ThrowExpressionSyntax && !ClassifyConversion(unboundSwitch.Arms[i], target, context).IsImplicit)
                        return new Conversion(ConversionKind.None);
                }
                return new Conversion(ConversionKind.Identity);
            }
            if (expr is BoundUnboundCollectionExpression unboundCollection)
                return CanBindTargetTypedCollectionExpression(unboundCollection, target, context)
                    ? new Conversion(ConversionKind.Identity)
                    : new Conversion(ConversionKind.None);
            if (expr is BoundUnboundLambdaExpression unboundLambda)
                return CanConvertLambdaToDelegate(unboundLambda, target, context)
                    ? new Conversion(ConversionKind.Identity)
                    : new Conversion(ConversionKind.None);
            if (expr is BoundMethodGroupExpression methodGroup)
                return CanConvertMethodGroupToDelegate(methodGroup, target, context)
                    ? new Conversion(ConversionKind.Identity)
                    : new Conversion(ConversionKind.None);
            if (expr is BoundFunctionPointerMethodGroupExpression functionPointerMethodGroup)
                return target is FunctionPointerTypeSymbol functionPointerType &&
                    TryResolveFunctionPointerMethodGroup(functionPointerMethodGroup, functionPointerType, context, out _)
                    ? new Conversion(ConversionKind.Identity)
                    : new Conversion(ConversionKind.None);
            if (expr is BoundStackAllocArrayCreationExpression sa &&
                TryGetSpanLikeElementType(target, out _, out var spanElemType) &&
                ReferenceEquals(sa.ElementType, spanElemType))
            {
                return new Conversion(ConversionKind.ImplicitStackAlloc);
            }
            if (expr.IsLValue &&
                InlineArrayFacts.TryGetInfo(expr.Type, out var inlineArray) &&
                TryGetSpanLikeElementType(target, out _, out var inlineSpanElementType) &&
                AreSameType(inlineArray.ElementType, inlineSpanElementType))
            {
                return new Conversion(ConversionKind.ImplicitInlineArray);
            }
            var standard = ClassifyConversion(expr, target, context.Compilation.Target);
            if (standard.Exists)
                return standard;
            if (expr.Type is TupleTypeSymbol sourceTuple && target is TupleTypeSymbol targetTuple && sourceTuple.Cardinality == targetTuple.Cardinality)
                return ClassifyTupleElements(expr, sourceTuple, targetTuple, context);
            return ClassifyUserDefinedConversion(expr, target, context);
        }

        // Lambdas, method groups and user-defined operators need the context to convert
        private Conversion ClassifyTupleElements(BoundExpression expr, TupleTypeSymbol source, TupleTypeSymbol target, BindingContext context)
        {
            bool allImplicit = true;
            for (int i = 0; i < source.Cardinality; i++)
            {
                Conversion element = ClassifyConversion(GetTupleElement(expr.Syntax, expr, source, i), target.ElementTypes[i], context);
                if (!element.Exists)
                    return new Conversion(ConversionKind.None);
                allImplicit &= element.IsImplicit;
            }
            return new Conversion(allImplicit ? ConversionKind.ImplicitTuple : ConversionKind.ExplicitTuple);
        }
        // User-defined candidates are collected from both source and destination types
        private Conversion ClassifyUserDefinedConversion(BoundExpression expr, TypeSymbol target, BindingContext context)
        {
            if (expr.Type is not NamedTypeSymbol && target is not NamedTypeSymbol)
                return new Conversion(ConversionKind.None);
            if (expr.Syntax is not ExpressionSyntax exprSyntax)
                return new Conversion(ConversionKind.None);

            var metadataNames = GetConversionOperatorMetadataNames(IsCheckedOverflowContext);
            var candidates = LookupUserDefinedOperatorMethods(
                leftType: expr.Type,
                rightType: target,
                metadataNames: metadataNames,
                parameterCount: 1,
                context: context);

            if (candidates.IsDefaultOrEmpty)
                return new Conversion(ConversionKind.None);

            MethodSymbol? best = null;
            bool bestImplicit = false;
            int bestScore = int.MaxValue;
            bool ambiguous = false;

            for (int i = 0; i < candidates.Length; i++)
            {
                var m = candidates[i];
                if (m.Parameters.Length != 1)
                    continue;
                if (m.ReturnType.SpecialType == SpecialType.System_Void)
                    continue;

                bool opIsImplicit = m.Name == $"{OperatorPrefix}Implicit";
                bool opIsExplicit =
                    m.Name == $"{OperatorPrefix}Explicit" ||
                    m.Name == $"{OperatorPrefix}CheckedExplicit";

                if (!opIsImplicit && !opIsExplicit)
                    continue;

                var srcToParam = ClassifyConversion(expr, m.Parameters[0].Type);
                if (!srcToParam.Exists)
                    continue;

                var dummyRet = new BoundTypeOnlyExpression(exprSyntax, m.ReturnType);
                var retToTarget = ClassifyConversion(dummyRet, target);
                if (!retToTarget.Exists)
                    continue;

                bool overallImplicit = opIsImplicit && srcToParam.IsImplicit && retToTarget.IsImplicit;

                int score = 0;
                score += ConversionScore(srcToParam.Kind);
                score += ConversionScore(retToTarget.Kind);
                score += overallImplicit ? 0 : 10; // Prefer implicit applicability

                if (IsCheckedOverflowContext &&
                    m.Name == $"{OperatorPrefix}CheckedExplicit")
                {
                    score -= 1; // Prefer checked explicit operators in checked contexts
                }

                if (score < bestScore)
                {
                    best = m;
                    bestImplicit = overallImplicit;
                    bestScore = score;
                    ambiguous = false;
                }
                else if (score == bestScore)
                {
                    ambiguous = true;
                }
            }

            if (best is null || ambiguous)
                return new Conversion(ConversionKind.None);

            return new Conversion(ConversionKind.UserDefined, best, bestImplicit);

            static int ConversionScore(ConversionKind k) => k switch
            {
                ConversionKind.Identity => 0,
                ConversionKind.ImplicitNumeric => 1,
                ConversionKind.ImplicitConstant => 1,
                ConversionKind.ImplicitReference => 1,
                ConversionKind.ImplicitTuple => 1,
                ConversionKind.NullLiteral => 1,
                ConversionKind.Boxing => 2,
                ConversionKind.ExplicitNumeric => 3,
                ConversionKind.ExplicitReference => 3,
                ConversionKind.Unboxing => 3,
                _ => 10
            };
        }
        private static ImmutableArray<string> GetConversionOperatorMetadataNames(bool isCheckedContext)
        {
            return isCheckedContext
                ? ImmutableArray.Create(
                    $"{OperatorPrefix}Implicit",
                    $"{OperatorPrefix}CheckedExplicit",
                    $"{OperatorPrefix}Explicit")
                : ImmutableArray.Create(
                    $"{OperatorPrefix}Implicit",
                    $"{OperatorPrefix}Explicit");
        }
        /// <summary>Compares semantic type identity including constructed and composite types</summary>
        public static bool AreSameType(TypeSymbol? a, TypeSymbol? b)
        {
            if (ReferenceEquals(a, b))
                return true;

            if (a is null || b is null)
                return false;

            if (a.Kind != b.Kind)
                return false;

            switch (a, b)
            {
                case (ArrayTypeSymbol aa, ArrayTypeSymbol bb):
                    return aa.Rank == bb.Rank &&
                           aa.IsSZArray == bb.IsSZArray &&
                           AreSameType(aa.ElementType, bb.ElementType);

                case (PointerTypeSymbol aa, PointerTypeSymbol bb):
                    return AreSameType(aa.PointedAtType, bb.PointedAtType);

                case (ByRefTypeSymbol aa, ByRefTypeSymbol bb):
                    return AreSameType(aa.ElementType, bb.ElementType);

                case (FunctionPointerTypeSymbol aa, FunctionPointerTypeSymbol bb):
                    if (aa.CallingConvention != bb.CallingConvention ||
                        aa.ReturnRefKind != bb.ReturnRefKind ||
                        aa.Parameters.Length != bb.Parameters.Length ||
                        !AreSameType(aa.ReturnType, bb.ReturnType))
                        return false;
                    for (int i = 0; i < aa.Parameters.Length; i++)
                    {
                        if (aa.Parameters[i].RefKind != bb.Parameters[i].RefKind ||
                            !AreSameType(aa.Parameters[i].Type, bb.Parameters[i].Type))
                            return false;
                    }
                    return true;

                case (NamedTypeSymbol aa, NamedTypeSymbol bb):
                    if (!ReferenceEquals(aa.OriginalDefinition, bb.OriginalDefinition))
                        return false;

                    var aaArgs = aa.TypeArguments;
                    var bbArgs = bb.TypeArguments;

                    if (aaArgs.Length != bbArgs.Length)
                        return false;

                    for (int i = 0; i < aaArgs.Length; i++)
                    {
                        if (!AreSameType(aaArgs[i], bbArgs[i]))
                            return false;
                    }

                    return true;
                case (TypeParameterSymbol ta, TypeParameterSymbol tb):
                    {
                        if (ta.Ordinal != tb.Ordinal)
                            return false;

                        static int OwnerKind(TypeParameterSymbol tp) => tp.ContainingSymbol switch
                        {
                            MethodSymbol => 2,
                            NamedTypeSymbol => 1,
                            _ => 0
                        };

                        int ak = OwnerKind(ta);
                        int bk = OwnerKind(tb);

                        return ak == bk || ak == 0 || bk == 0;
                    }

                default:
                    return false;
            }
        }
        private static bool IsPointerSizedOrIntegral(TypeSymbol type)
            => IsIntegral(type.SpecialType) ||
               type.SpecialType == SpecialType.System_IntPtr ||
               type.SpecialType == SpecialType.System_UIntPtr;

        private static bool HasImplicitFunctionPointerConversion(
            FunctionPointerTypeSymbol source,
            FunctionPointerTypeSymbol destination)
        {
            if (source.CallingConvention != destination.CallingConvention ||
                source.Parameters.Length != destination.Parameters.Length ||
                source.ReturnRefKind != destination.ReturnRefKind)
                return false;

            for (int i = 0; i < source.Parameters.Length; i++)
            {
                var sourceParameter = source.Parameters[i];
                var destinationParameter = destination.Parameters[i];
                if (sourceParameter.RefKind != destinationParameter.RefKind)
                    return false;

                if (sourceParameter.RefKind == FunctionPointerRefKind.None)
                {
                    if (!HasFunctionPointerSignatureTypeConversion(sourceParameter.Type, destinationParameter.Type))
                        return false;
                }
                else if (!AreSameType(sourceParameter.Type, destinationParameter.Type))
                {
                    return false;
                }
            }

            if (source.ReturnRefKind == FunctionPointerRefKind.None)
                return HasFunctionPointerSignatureTypeConversion(destination.ReturnType, source.ReturnType);

            return AreSameType(source.ReturnType, destination.ReturnType);
        }

        private static bool HasFunctionPointerSignatureTypeConversion(TypeSymbol source, TypeSymbol destination)
        {
            if (AreSameType(source, destination))
                return true;

            if (HasImplicitReferenceConversion(source, destination))
                return true;

            if (destination is PointerTypeSymbol destinationPointer &&
                destinationPointer.PointedAtType.SpecialType == SpecialType.System_Void &&
                source is PointerTypeSymbol or FunctionPointerTypeSymbol)
                return true;

            if (source is FunctionPointerTypeSymbol sourceFunctionPointer &&
                destination is FunctionPointerTypeSymbol destinationFunctionPointer)
                return HasImplicitFunctionPointerConversion(sourceFunctionPointer, destinationFunctionPointer);

            return false;
        }

        /// <summary>Classifies built-in conversions without context-dependent user-defined lookup</summary>
        internal static Conversion ClassifyConversion(BoundExpression expr, TypeSymbol target, TargetInfo? targetInfo = null)
        {
            targetInfo ??= TargetInfo.Default;
            if (expr is BoundOutVarPendingExpression)
                return ClassifyOutVarPendingConversion(target);

            if (expr is BoundOutDiscardExpression discard)
                return ClassifyOutDiscardConversion(discard, target);

            if (expr is BoundUnboundLambdaExpression || expr is BoundMethodGroupExpression)
                return new Conversion(ConversionKind.None);

            if (AreSameType(expr.Type, target))
                return new Conversion(ConversionKind.Identity);

            if (expr is BoundThrowExpression || expr.Type is ThrowTypeSymbol)
                return new Conversion(ConversionKind.Identity);

            // Default literal
            if (expr.Type is DefaultLiteralTypeSymbol)
            {
                if (target.SpecialType == SpecialType.System_Void || target is ByRefTypeSymbol)
                    return new Conversion(ConversionKind.None);

                return new Conversion(ConversionKind.Identity);
            }
            // Null literal
            if (expr.Type is NullTypeSymbol)
            {
                if (target.IsReferenceType || target is PointerTypeSymbol or FunctionPointerTypeSymbol)
                    return new Conversion(ConversionKind.NullLiteral);
                if (TryGetSystemNullableInfo(target, out _, out _))
                    return new Conversion(ConversionKind.NullLiteral);
                return new Conversion(ConversionKind.None);
            }

            if (IsTrueErrorType(expr.Type) || IsTrueErrorType(target))
                return new Conversion(ConversionKind.Identity);

            if (TryGetSystemNullableInfo(target, out _, out var targetUnderlying))
            {
                // Nullable<S> to Nullable<T>
                if (TryGetSystemNullableInfo(expr.Type, out _, out var fromUnderlying))
                {
                    var dummy = new BoundTypeOnlyExpression(SyntheticExpression(expr.Syntax), fromUnderlying);
                    var underlyingConv = ClassifyConversion(dummy, targetUnderlying);
                    if (!underlyingConv.Exists)
                        return new Conversion(ConversionKind.None);
                    return new Conversion(underlyingConv.IsImplicit ? ConversionKind.ImplicitNullable : ConversionKind.ExplicitNullable);
                }
                // Unboxing to Nullable<T> yields an empty nullable for null rather than unwrapping a T.
                if (HasExplicitUnboxingConversion(expr.Type, targetUnderlying))
                    return new Conversion(ConversionKind.Unboxing);
                // S to Nullable<T>
                var underlyingConv2 = ClassifyConversion(expr, targetUnderlying);
                if (!underlyingConv2.Exists)
                    return new Conversion(ConversionKind.None);
                return new Conversion(underlyingConv2.IsImplicit ? ConversionKind.ImplicitNullable : ConversionKind.ExplicitNullable);
            }
            if (expr.ConstantValueOpt.HasValue && expr.ConstantValueOpt.Value is null
                && (target.IsReferenceType || target is PointerTypeSymbol or FunctionPointerTypeSymbol))
                return new Conversion(ConversionKind.NullLiteral);

            // Pointer conversions
            if (target is PointerTypeSymbol && TryImplicitConstantZeroPointerConversion(expr))
                return new Conversion(ConversionKind.ImplicitConstant);
            if (target is FunctionPointerTypeSymbol && TryImplicitConstantZeroPointerConversion(expr))
                return new Conversion(ConversionKind.ImplicitConstant);
            if (expr.Type is PointerTypeSymbol fromPtr && target is PointerTypeSymbol toPtr)
            {
                bool toVoid = toPtr.PointedAtType.SpecialType == SpecialType.System_Void;

                // Pointer to void is implicit
                if (toVoid)
                    return new Conversion(ConversionKind.ImplicitNumeric);

                // Other pointer conversions are explicit
                return new Conversion(ConversionKind.ExplicitNumeric);
            }
            if (target is PointerTypeSymbol &&
                (IsIntegral(expr.Type.SpecialType) || IsEnumType(expr.Type)))
            {
                return new Conversion(ConversionKind.ExplicitNumeric);
            }
            if (expr.Type is PointerTypeSymbol &&
                (IsIntegral(target.SpecialType) || IsEnumType(target)))
            {
                return new Conversion(ConversionKind.ExplicitNumeric);
            }
            if (expr.Type is PointerTypeSymbol &&
                (target.SpecialType == SpecialType.System_IntPtr || target.SpecialType == SpecialType.System_UIntPtr))
            {
                return new Conversion(ConversionKind.ExplicitNumeric);
            }
            if ((expr.Type.SpecialType == SpecialType.System_IntPtr || expr.Type.SpecialType == SpecialType.System_UIntPtr) &&
                target is PointerTypeSymbol)
            {
                return new Conversion(ConversionKind.ExplicitNumeric);
            }
            if (expr.Type is FunctionPointerTypeSymbol && target is PointerTypeSymbol functionPointerTargetPointer &&
                functionPointerTargetPointer.PointedAtType.SpecialType == SpecialType.System_Void)
                return new Conversion(ConversionKind.ImplicitNumeric);
            if (expr.Type is PointerTypeSymbol functionPointerSourcePointer &&
                functionPointerSourcePointer.PointedAtType.SpecialType == SpecialType.System_Void &&
                target is FunctionPointerTypeSymbol)
                return new Conversion(ConversionKind.ExplicitNumeric);
            if (expr.Type is FunctionPointerTypeSymbol sourceFunctionPointer &&
                target is FunctionPointerTypeSymbol destinationFunctionPointer)
            {
                return new Conversion(HasImplicitFunctionPointerConversion(sourceFunctionPointer, destinationFunctionPointer)
                    ? ConversionKind.ImplicitNumeric
                    : ConversionKind.ExplicitNumeric);
            }
            if (target is FunctionPointerTypeSymbol && IsPointerSizedOrIntegral(expr.Type))
                return new Conversion(ConversionKind.ExplicitNumeric);
            if (expr.Type is FunctionPointerTypeSymbol && IsPointerSizedOrIntegral(target))
                return new Conversion(ConversionKind.ExplicitNumeric);
            if (expr.Type is FunctionPointerTypeSymbol || target is FunctionPointerTypeSymbol)
                return new Conversion(ConversionKind.None);

            // Tuple conversions
            if (expr.Type is TupleTypeSymbol fromTuple && target is TupleTypeSymbol toTuple)
            {
                if (fromTuple.ElementTypes.Length != toTuple.ElementTypes.Length)
                    return new Conversion(ConversionKind.None);
                bool allImplicit = true;

                if (expr is BoundTupleExpression tupleExpr)
                {
                    for (int i = 0; i < toTuple.ElementTypes.Length; i++)
                    {
                        var ec = ClassifyConversion(tupleExpr.Elements[i], toTuple.ElementTypes[i]);
                        if (!ec.Exists)
                            return new Conversion(ConversionKind.None);
                        if (!ec.IsImplicit)
                            allImplicit = false;
                    }
                }
                else
                {
                    for (int i = 0; i < toTuple.ElementTypes.Length; i++)
                    {
                        var dummy = new BoundTypeOnlyExpression(SyntheticExpression(expr.Syntax), fromTuple.ElementTypes[i]);
                        var ec = ClassifyConversion(dummy, toTuple.ElementTypes[i]);
                        if (!ec.Exists)
                            return new Conversion(ConversionKind.None);
                        if (!ec.IsImplicit)
                            allImplicit = false;
                    }
                }
                return new Conversion(allImplicit ? ConversionKind.ImplicitTuple : ConversionKind.ExplicitTuple);
            }
            bool exprHasRefLike = RefLikeRestrictionFacts.ContainsRefLike(expr.Type);
            bool targetHasRefLike = RefLikeRestrictionFacts.ContainsRefLike(target);

            // Type parameter conversions
            if (target is TypeParameterSymbol targetTp)
            {
                if ((targetTp.GenericConstraint & GenericConstraintsFlags.AllowsRefStruct) != 0)
                    return new Conversion(ConversionKind.None);

                if (expr.Type.SpecialType is SpecialType.System_Object
                    or SpecialType.System_ValueType
                    or SpecialType.System_Enum
                    || IsInterfaceType(expr.Type)
                    || (expr.Type.IsReferenceType && GenericConstraintFacts.SatisfiesTypeConstraint(targetTp, expr.Type)))
                {
                    return new Conversion(ConversionKind.Unboxing);
                }
            }

            if (expr.Type is TypeParameterSymbol tp)
            {
                if ((tp.GenericConstraint & GenericConstraintsFlags.AllowsRefStruct) != 0)
                    return new Conversion(ConversionKind.None);

                if (target.SpecialType == SpecialType.System_Object)
                    return new Conversion(ConversionKind.Boxing);
            }

            if (HasImplicitBoxingConversion(expr.Type, target))
                return new Conversion(ConversionKind.Boxing);

            // Type parameter conversions to the effective base class and interface set are implicit and box like Roslyn's
            if (expr.Type is TypeParameterSymbol constrained && GenericConstraintFacts.SatisfiesTypeConstraint(constrained, target))
                return new Conversion(ConversionKind.Boxing);

            // A type parameter converts explicitly to any interface: boxed, then cast.
            if (expr.Type is TypeParameterSymbol && IsInterfaceType(target))
                return new Conversion(ConversionKind.ExplicitReference);

            if (HasExplicitUnboxingConversion(expr.Type, target))
                return new Conversion(ConversionKind.Unboxing);

            // Enum conversions
            bool exprIsEnum = IsEnumType(expr.Type);
            bool targetIsEnum = IsEnumType(target);

            if (exprIsEnum || targetIsEnum)
            {
                if (exprIsEnum && targetIsEnum)
                    return new Conversion(ConversionKind.ExplicitNumeric);

                if (targetIsEnum)
                {
                    if (TryImplicitConstantZeroEnumConversion(expr))
                        return new Conversion(ConversionKind.ImplicitConstant);

                    var fromSt = GetEnumOrSelfNumericSpecialType(expr.Type);
                    var toSt = GetEnumOrSelfNumericSpecialType(target);

                    if (IsNumeric(fromSt) && IsNumeric(toSt))
                        return new Conversion(ConversionKind.ExplicitNumeric);

                    return new Conversion(ConversionKind.None);
                }
                if (exprIsEnum)
                {
                    var fromSt = GetEnumOrSelfNumericSpecialType(expr.Type);
                    var toSt = GetEnumOrSelfNumericSpecialType(target);

                    if (IsNumeric(fromSt) && IsNumeric(toSt))
                        return new Conversion(ConversionKind.ExplicitNumeric);
                }
            }

            // Numeric conversions
            if (IsNumeric(expr.Type.SpecialType) && IsNumeric(target.SpecialType))
            {
                if (IsImplicitNumeric(expr.Type.SpecialType, target.SpecialType))
                    return new Conversion(ConversionKind.ImplicitNumeric);

                if (TryImplicitConstantNumericConversion(expr, target))
                    return new Conversion(ConversionKind.ImplicitConstant);

                return new Conversion(ConversionKind.ExplicitNumeric);
            }

            // Reference conversions
            if (HasImplicitReferenceConversion(expr.Type, target))
                return new Conversion(ConversionKind.ImplicitReference);

            if (HasExplicitReferenceConversion(expr.Type, target))
                return new Conversion(ConversionKind.ExplicitReference);

            return new Conversion(ConversionKind.None);

            static SpecialType GetEnumOrSelfNumericSpecialType(TypeSymbol t)
            {
                if (t is NamedTypeSymbol nt && nt.TypeKind == TypeKind.Enum)
                    return nt.EnumUnderlyingType?.SpecialType ?? SpecialType.System_Int32;

                return t.SpecialType;
            }

            static bool TryImplicitConstantZeroEnumConversion(BoundExpression expr)
            {
                if (!expr.ConstantValueOpt.HasValue || expr.ConstantValueOpt.Value is null)
                    return false;

                if (!IsNumeric(expr.Type.SpecialType))
                    return false;

                return TryToDecimal(expr.ConstantValueOpt.Value, out var d) && d == 0m;
            }

            static bool TryToDecimal(object v, out decimal d)
            {
                switch (v)
                {
                    case sbyte x: d = x; return true;
                    case byte x: d = x; return true;
                    case short x: d = x; return true;
                    case ushort x: d = x; return true;
                    case int x: d = x; return true;
                    case uint x: d = x; return true;
                    case long x: d = x; return true;
                    case ulong x: d = x; return true;
                    case char x: d = x; return true;
                    default:
                        d = default;
                        return false;
                }
            }
            static bool TryImplicitConstantZeroPointerConversion(BoundExpression expr)
            {
                if (!expr.ConstantValueOpt.HasValue || expr.ConstantValueOpt.Value is null)
                    return false;

                if (!(IsIntegral(expr.Type.SpecialType) || IsEnumType(expr.Type)))
                    return false;

                return TryToDecimal(expr.ConstantValueOpt.Value, out var d) && d == 0m;
            }

            (decimal min, decimal max, bool ok) GetIntegralRange(SpecialType t) => t switch
            {
                SpecialType.System_Int8 => (sbyte.MinValue, sbyte.MaxValue, true),
                SpecialType.System_UInt8 => (byte.MinValue, byte.MaxValue, true),
                SpecialType.System_Int16 => (short.MinValue, short.MaxValue, true),
                SpecialType.System_UInt16 => (ushort.MinValue, ushort.MaxValue, true),
                SpecialType.System_Char => (char.MinValue, char.MaxValue, true),
                SpecialType.System_Int32 => (int.MinValue, int.MaxValue, true),
                SpecialType.System_UInt32 => (uint.MinValue, uint.MaxValue, true),
                SpecialType.System_Int64 => (long.MinValue, long.MaxValue, true),
                SpecialType.System_UInt64 => (0m, (decimal)ulong.MaxValue, true),
                SpecialType.System_IntPtr =>
                    (targetInfo.PointerSize == 4 ? int.MinValue : long.MinValue,
                    targetInfo.PointerSize == 4 ? int.MaxValue : long.MaxValue, true),
                SpecialType.System_UIntPtr =>
                    (targetInfo.PointerSize == 4 ? uint.MinValue : ulong.MinValue,
                    targetInfo.PointerSize == 4 ? uint.MaxValue : ulong.MaxValue, true),
                _ => (0m, 0m, false)
            };

            bool TryImplicitConstantNumericConversion(BoundExpression expr, TypeSymbol target)
            {
                if (!expr.ConstantValueOpt.HasValue)
                    return false;

                bool isSupported = expr.Type.SpecialType switch
                {
                    SpecialType.System_Int32 => IsIntegral(target.SpecialType) && target.SpecialType != SpecialType.System_Char,
                    SpecialType.System_Int64 => target.SpecialType == SpecialType.System_UInt64,
                    _ => false,
                };
                if (!isSupported)
                    return false;

                if (!TryToDecimal(expr.ConstantValueOpt.Value!, out var value))
                    return false;

                // Constant numeric conversion requires an integral value
                if (value != decimal.Truncate(value))
                    return false;

                var (min, max, ok) = GetIntegralRange(target.SpecialType);
                if (!ok) return false;

                return value >= min && value <= max;
            }
            static bool IsImplicitNumeric(SpecialType from, SpecialType to)
            {
                return from switch
                {
                    SpecialType.System_Int8 => to is SpecialType.System_Int16 or SpecialType.System_Int32 or SpecialType.System_Int64
                        or SpecialType.System_Single or SpecialType.System_Double or SpecialType.System_Decimal or SpecialType.System_IntPtr,

                    SpecialType.System_UInt8 => to is SpecialType.System_Int16 or SpecialType.System_UInt16 or SpecialType.System_Int32
                        or SpecialType.System_UInt32 or SpecialType.System_Int64 or SpecialType.System_UInt64
                        or SpecialType.System_Single or SpecialType.System_Double or SpecialType.System_Decimal
                        or SpecialType.System_IntPtr or SpecialType.System_UIntPtr,

                    SpecialType.System_Int16 => to is SpecialType.System_Int32 or SpecialType.System_Int64
                        or SpecialType.System_Single or SpecialType.System_Double or SpecialType.System_Decimal or SpecialType.System_IntPtr,

                    SpecialType.System_UInt16 => to is SpecialType.System_Int32 or SpecialType.System_UInt32 or SpecialType.System_Int64
                        or SpecialType.System_UInt64 or SpecialType.System_Single or SpecialType.System_Double or SpecialType.System_Decimal
                        or SpecialType.System_IntPtr or SpecialType.System_UIntPtr,

                    SpecialType.System_Int32 => to is SpecialType.System_Int64 or SpecialType.System_Single or SpecialType.System_Double
                        or SpecialType.System_Decimal or SpecialType.System_IntPtr,
                    SpecialType.System_UInt32 => to is SpecialType.System_Int64 or SpecialType.System_UInt64 or SpecialType.System_Single
                        or SpecialType.System_Double or SpecialType.System_Decimal or SpecialType.System_UIntPtr,
                    SpecialType.System_Int64 => to is SpecialType.System_Single or SpecialType.System_Double or SpecialType.System_Decimal,
                    SpecialType.System_UInt64 => to is SpecialType.System_Single or SpecialType.System_Double or SpecialType.System_Decimal,

                    SpecialType.System_Char => to is SpecialType.System_UInt16 or SpecialType.System_Int32 or SpecialType.System_UInt32
                        or SpecialType.System_Int64 or SpecialType.System_UInt64
                        or SpecialType.System_Single or SpecialType.System_Double or SpecialType.System_Decimal
                        or SpecialType.System_IntPtr or SpecialType.System_UIntPtr,

                    SpecialType.System_Single => to is SpecialType.System_Double,

                    SpecialType.System_IntPtr => to is
                        SpecialType.System_Int64 or
                        SpecialType.System_Single or
                        SpecialType.System_Double or
                        SpecialType.System_Decimal,

                    SpecialType.System_UIntPtr => to is
                        SpecialType.System_UInt64 or
                        SpecialType.System_Single or
                        SpecialType.System_Double or
                        SpecialType.System_Decimal,

                    _ => false
                };
            }
        }
        private static Conversion ClassifyOutVarPendingConversion(TypeSymbol target)
        {
            return target is ByRefTypeSymbol
                ? new Conversion(ConversionKind.Identity)
                : new Conversion(ConversionKind.None);
        }
        private static Conversion ClassifyOutDiscardConversion(BoundOutDiscardExpression discard, TypeSymbol target)
        {
            if (target is not ByRefTypeSymbol targetByRef)
                return new Conversion(ConversionKind.None);

            if (discard.ExplicitElementTypeOpt is null)
                return new Conversion(ConversionKind.Identity);

            return AreSameType(discard.ExplicitElementTypeOpt, targetByRef.ElementType)
                ? new Conversion(ConversionKind.Identity)
                : new Conversion(ConversionKind.None);
        }
        private static bool ImplementsInterface(TypeSymbol source, TypeSymbol destinationInterface, int varianceDepth = 0)
        {
            var seen = new HashSet<TypeSymbol>(ReferenceEqualityComparer<TypeSymbol>.Instance);
            return ImplementsInterfaceCore(source, destinationInterface, seen, varianceDepth);

            static bool ImplementsInterfaceCore(
                TypeSymbol current,
                TypeSymbol destinationInterface,
                HashSet<TypeSymbol> seen,
                int varianceDepth)
            {
                if (!seen.Add(current))
                    return false;

                var interfaces = current.Interfaces;
                for (int i = 0; i < interfaces.Length; i++)
                {
                    var iface = interfaces[i];
                    if (ReferenceEquals(iface, destinationInterface) || IsVarianceConvertible(iface, destinationInterface, varianceDepth))
                        return true;

                    if (ImplementsInterfaceCore(iface, destinationInterface, seen, varianceDepth))
                        return true;
                }

                if (current.BaseType is TypeSymbol bt)
                    return ImplementsInterfaceCore(bt, destinationInterface, seen, varianceDepth);

                return false;
            }
        }

        // Deeper than real types nest, a proof this long comes from a type that expands forever and does not convert
        private const int MaxVarianceDepth = 50;

        // C# 18.2.3.3
        internal static bool IsVarianceConvertible(TypeSymbol source, TypeSymbol destination, int depth)
        {
            if (source is not NamedTypeSymbol from || destination is not NamedTypeSymbol to || !AreInstancesOfVariantType(from, to) || depth == MaxVarianceDepth)
                return false;

            ImmutableArray<TypeParameterSymbol> parameters = from.TypeParameters;
            ImmutableArray<TypeSymbol> fromArguments = from.TypeArguments;
            ImmutableArray<TypeSymbol> toArguments = to.TypeArguments;
            for (int i = 0; i < parameters.Length; i++)
            {
                if (AreSameType(fromArguments[i], toArguments[i]))
                    continue;

                bool converts = parameters[i].Variance switch
                {
                    VarianceKind.Out => HasImplicitReferenceConversion(fromArguments[i], toArguments[i], depth + 1),
                    VarianceKind.In => HasImplicitReferenceConversion(toArguments[i], fromArguments[i], depth + 1),
                    _ => false,
                };
                if (!converts)
                    return false;
            }

            return true;
        }

        // C# 10.3.5
        private static bool IsExplicitDelegateVarianceConvertible(TypeSymbol source, TypeSymbol destination)
        {
            if (source is not NamedTypeSymbol from || destination is not NamedTypeSymbol to || from.TypeKind != TypeKind.Delegate || !AreInstancesOfVariantType(from, to))
                return false;

            ImmutableArray<TypeParameterSymbol> parameters = from.TypeParameters;
            ImmutableArray<TypeSymbol> fromArguments = from.TypeArguments;
            ImmutableArray<TypeSymbol> toArguments = to.TypeArguments;
            for (int i = 0; i < parameters.Length; i++)
            {
                if (AreSameType(fromArguments[i], toArguments[i]))
                    continue;

                bool converts = parameters[i].Variance switch
                {
                    VarianceKind.Out => HasExplicitReferenceConversion(fromArguments[i], toArguments[i]),
                    VarianceKind.In => fromArguments[i].IsReferenceType && toArguments[i].IsReferenceType,
                    _ => false,
                };
                if (!converts)
                    return false;
            }

            return true;
        }

        // The type arguments of a containing generic type are never variant
        private static bool AreInstancesOfVariantType(NamedTypeSymbol left, NamedTypeSymbol right)
            => left.TypeKind is TypeKind.Interface or TypeKind.Delegate &&
               left.Arity != 0 &&
               ReferenceEquals(left.OriginalDefinition, right.OriginalDefinition) &&
               (left.ContainingSymbol is not NamedTypeSymbol leftContaining ||
                (right.ContainingSymbol is NamedTypeSymbol rightContaining && AreSameType(leftContaining, rightContaining)));

        // C# 10.2.8, a single-dimensional array also converts to the generic list interfaces of what its element converts to
        internal static bool IsArrayListInterfaceConversion(TypeSymbol source, TypeSymbol destination, int varianceDepth)
            => source is ArrayTypeSymbol array && array.IsSZArray &&
               destination is NamedTypeSymbol list && list.Arity == 1 && IsArrayListInterface(list) &&
               HasImplicitReferenceConversion(array.ElementType, list.TypeArguments[0], varianceDepth);

        private static bool IsInterfaceType(TypeSymbol t)
            => t is NamedTypeSymbol nt && nt.TypeKind == TypeKind.Interface;
        private static bool HasImplicitBoxingConversion(TypeSymbol source, TypeSymbol destination)
        {
            if (!source.IsValueType)
                return false;

            if (RefLikeRestrictionFacts.ContainsRefLike(source))
                return false;

            if (!destination.IsReferenceType)
                return false;

            // Boxing to object
            if (destination.SpecialType == SpecialType.System_Object)
                return true;

            // Boxing a struct to ValueType
            if (destination.SpecialType == SpecialType.System_ValueType)
                return !IsEnumType(source);

            // Boxing an enum to System.Enum
            if (destination.SpecialType == SpecialType.System_Enum)
                return IsEnumType(source);

            // Boxing to an implemented interface
            if (IsInterfaceType(destination) && ImplementsInterface(source, destination))
                return true;

            return false;
        }
        private static bool HasExplicitUnboxingConversion(TypeSymbol source, TypeSymbol destination)
        {
            if (!destination.IsValueType)
                return false;

            if (RefLikeRestrictionFacts.ContainsRefLike(destination))
                return false;

            if (!source.IsReferenceType)
                return false;

            // Unboxing from object, ValueType, Enum, or an interface
            if (source.SpecialType is SpecialType.System_Object
                or SpecialType.System_ValueType
                or SpecialType.System_Enum)
                return true;

            if (IsInterfaceType(source))
                return true;

            return false;
        }
        internal static bool HasImplicitReferenceConversion(TypeSymbol source, TypeSymbol destination, int varianceDepth = 0)
        {
            if (!source.IsReferenceType || !destination.IsReferenceType)
                return false;

            if (AreSameType(source, destination))
                return true;

            // A reference-type type parameter converts to object and to what its constraints convert to (C# 10.2.12)
            if (source is TypeParameterSymbol typeParameter)
                return GenericConstraintFacts.SatisfiesTypeConstraint(typeParameter, destination, varianceDepth);

            // Reference conversion to a base class
            if (IsBaseTypeOf(destination, source))
                return true;

            // Reference conversion to an implemented interface
            if (IsInterfaceType(destination) && ImplementsInterface(source, destination, varianceDepth))
                return true;

            if (IsVarianceConvertible(source, destination, varianceDepth) || IsArrayListInterfaceConversion(source, destination, varianceDepth))
                return true;

            // Interface reference conversion to object
            if (IsInterfaceType(source) && destination.SpecialType == SpecialType.System_Object)
                return true;

            // Array covariance
            if (source is ArrayTypeSymbol srcArr && destination is ArrayTypeSymbol dstArr)
            {
                if (srcArr.Rank != dstArr.Rank || srcArr.IsSZArray != dstArr.IsSZArray)
                    return false;

                if (!srcArr.ElementType.IsReferenceType || !dstArr.ElementType.IsReferenceType)
                    return false;

                return HasImplicitReferenceConversion(srcArr.ElementType, dstArr.ElementType, varianceDepth);
            }

            return false;

        }
        private static bool HasExplicitReferenceConversion(TypeSymbol source, TypeSymbol destination)
        {
            if (!source.IsReferenceType || !destination.IsReferenceType)
                return false;

            if (AreSameType(source, destination))
                return true;

            if (HasImplicitReferenceConversion(source, destination))
                return true;

            // Reference downcast
            if (IsBaseTypeOf(source, destination))
                return true;

            if (IsExplicitDelegateVarianceConvertible(source, destination))
                return true;

            bool srcIface = IsInterfaceType(source);
            bool dstIface = IsInterfaceType(destination);

            if (srcIface && dstIface)
                return true;

            if (!srcIface && dstIface)
            {
                if (ImplementsInterface(source, destination))
                    return true;

                return source is NamedTypeSymbol sourceType && !sourceType.IsSealed;
            }
            if (srcIface && !dstIface)
            {
                if (destination is NamedTypeSymbol ntDest)
                    return !ntDest.IsSealed || ImplementsInterface(ntDest, source);

                return destination is ArrayTypeSymbol destinationArray && destinationArray.IsSZArray && IsArrayListInterface(source);
            }

            // Array covariance
            if (source is ArrayTypeSymbol srcArr && destination is ArrayTypeSymbol dstArr)
            {
                if (srcArr.Rank != dstArr.Rank || srcArr.IsSZArray != dstArr.IsSZArray)
                    return false;

                if (!srcArr.ElementType.IsReferenceType || !dstArr.ElementType.IsReferenceType)
                    return false;

                return HasExplicitReferenceConversion(srcArr.ElementType, dstArr.ElementType);
            }

            return false;
        }

        // The interfaces a single-dimensional array can be cast from
        private static bool IsArrayListInterface(TypeSymbol type)
            => type is NamedTypeSymbol named &&
               named.OriginalDefinition.Name is "IEnumerable" or "ICollection" or "IList" or "IReadOnlyCollection" or "IReadOnlyList" &&
               named.ContainingSymbol is NamespaceSymbol containing &&
               containing.Name is "Generic" or "Collections";

        private static bool TryGetSystemNullableInfo(TypeSymbol t, out NamedTypeSymbol nullableType, out TypeSymbol underlying)
        {
            if (t is NamedTypeSymbol nt && nt.IsValueType)
            {
                var def = nt.OriginalDefinition;
                if (def.Arity == 1
                    && def.Name == "Nullable"
                    && def.ContainingSymbol is NamespaceSymbol ns
                    && ns.Name == "System")
                {
                    nullableType = nt;
                    underlying = nt.TypeArguments[0];
                    return true;
                }
            }

            nullableType = null!;
            underlying = null!;
            return false;
        }
    }
}
