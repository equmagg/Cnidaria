using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;

namespace Cnidaria.Cs
{
    /// <summary>Lowers lambda captures into explicit closure cells and closure objects</summary>
    internal sealed class LambdaClosureRewriter : BoundTreeRewriterWithStackGuard
    {
        private readonly Compilation _compilation;
        private readonly ArrayTypeSymbol _closureType;
        private readonly Dictionary<Symbol, BoundExpression> _cellByCapturedSymbol = new(ReferenceEqualityComparer<Symbol>.Instance);
        private readonly Dictionary<Symbol, List<LocalSymbol>> _cellLocalsByCapturedSymbol = new(ReferenceEqualityComparer<Symbol>.Instance);
        private int _tempId;
        private BoundStatement? _rootBody;
        private Dictionary<LocalFunctionSymbol, BoundLocalFunctionStatement>? _localFunctions;
        // What 'this' reads as in the lambda being rewritten, null where it is the method's own
        private BoundExpression? _currentThis;

        /// <summary>Represents a lowered lambda method with an explicit closure parameter</summary>
        internal sealed class ClosureLambdaMethodSymbol : MethodSymbol
        {
            public override string Name { get; }
            public override Symbol? ContainingSymbol { get; }
            public override ImmutableArray<Location> Locations { get; }
            public override TypeSymbol ReturnType { get; }
            public override bool ReturnsByRefReadonly => _original.ReturnsByRefReadonly;
            private ImmutableArray<ParameterSymbol> _parameters;
            public override ImmutableArray<ParameterSymbol> Parameters => _parameters.IsDefault ? ImmutableArray<ParameterSymbol>.Empty : _parameters;
            public override ImmutableArray<TypeParameterSymbol> TypeParameters { get; }
            public override bool IsStatic => true;
            public override bool IsConstructor => false;
            public override bool IsAsync { get; }
            private readonly MethodSymbol _original;
            // The closure slot of each cell, for calls to local functions that capture those cells
            public Dictionary<LocalSymbol, int> CellSlots { get; } = new(ReferenceEqualityComparer<LocalSymbol>.Instance);
            public override ImmutableArray<AttributeData> GetAttributes() => _original.GetAttributes();

            public ClosureLambdaMethodSymbol(MethodSymbol original, ImmutableArray<TypeParameterSymbol> typeParameters)
            {
                _original = original;
                TypeParameters = typeParameters.IsDefault ? ImmutableArray<TypeParameterSymbol>.Empty : typeParameters;
                Name = original.Name;
                ContainingSymbol = original.ContainingSymbol;
                Locations = original.Locations;
                ReturnType = original.ReturnType;
                _parameters = ImmutableArray<ParameterSymbol>.Empty;
                IsAsync = original.IsAsync;
            }

            public void SetParameters(ImmutableArray<ParameterSymbol> parameters)
                => _parameters = parameters.IsDefault ? ImmutableArray<ParameterSymbol>.Empty : parameters;
        }

        /// <summary>Collects symbols referenced by a lambda but owned by an outer method</summary>
        private sealed class LambdaCaptureCollector : BoundTreeRewriter
        {
            private readonly LambdaClosureRewriter _rewriter;
            private readonly HashSet<Symbol> _owners = new(ReferenceEqualityComparer<Symbol>.Instance);
            private readonly HashSet<Symbol> _seen = new(ReferenceEqualityComparer<Symbol>.Instance);
            private readonly ImmutableArray<Symbol>.Builder _captures = ImmutableArray.CreateBuilder<Symbol>();
            private bool _usesThis;

            private LambdaCaptureCollector(LambdaClosureRewriter rewriter, MethodSymbol lambdaMethod)
            {
                _rewriter = rewriter;
                _owners.Add(lambdaMethod);
            }

            public static ImmutableArray<Symbol> Collect(LambdaClosureRewriter rewriter, MethodSymbol lambdaMethod, BoundStatement body, out bool usesThis)
            {
                var c = new LambdaCaptureCollector(rewriter, lambdaMethod);
                c.RewriteStatement(body);
                usesThis = c._usesThis;
                return c._captures.ToImmutable();
            }

            protected override BoundExpression RewriteExpressionCore(BoundExpression node)
            {
                switch (node)
                {
                    case BoundLocalExpression local when !IsOwned(local.Local):
                        Add(local.Local);
                        return node;

                    case BoundParameterExpression parameter when !IsOwned(parameter.Parameter):
                        Add(parameter.Parameter);
                        return node;

                    case BoundThisExpression:
                    case BoundBaseExpression:
                        _usesThis = true;
                        return node;

                    default:
                        return base.RewriteExpressionCore(node);
                }
            }

            protected override BoundExpression RewriteCallExpression(BoundCallExpression node)
            {
                if (node.ReceiverOpt is null && !node.Method.IsStatic)
                    _usesThis = true;

                // What a local function declared outside captures has to reach it through this lambda
                if (node.Method.OriginalDefinition is LocalFunctionSymbol function &&
                    !IsOwned(function) &&
                    _owners.Add(function) &&
                    _rewriter.TryGetLocalFunction(function, out BoundLocalFunctionStatement? statement))
                {
                    RewriteStatement(statement.Body);
                }

                return base.RewriteCallExpression(node);
            }

            // The wrapper of a local function can be declared outside the lambda converting it, its parameters are still its own
            protected override BoundExpression RewriteLambdaExpression(BoundLambdaExpression node)
            {
                _owners.Add(node.Method);
                return base.RewriteLambdaExpression(node);
            }

            // Functions nested in the lambda own their symbols too, those are not captures of the lambda
            private bool IsOwned(Symbol symbol)
            {
                for (Symbol? owner = symbol.ContainingSymbol; owner is MethodSymbol; owner = owner.ContainingSymbol)
                {
                    if (_owners.Contains(owner))
                        return true;
                }

                return false;
            }

            private void Add(Symbol symbol)
            {
                if (symbol is LocalSymbol local && local.IsConst)
                    return;

                if (_seen.Add(symbol))
                    _captures.Add(symbol);
            }
        }

        /// <summary>Finds symbols owned by a method that must be stored in closure cells</summary>
        private sealed class OwnCapturedSymbolCollector : BoundTreeRewriter
        {
            private readonly LambdaClosureRewriter _rewriter;
            private readonly MethodSymbol _owner;
            private readonly HashSet<Symbol> _seen = new(ReferenceEqualityComparer<Symbol>.Instance);
            private readonly ImmutableArray<Symbol>.Builder _symbols = ImmutableArray.CreateBuilder<Symbol>();

            private OwnCapturedSymbolCollector(LambdaClosureRewriter rewriter, MethodSymbol owner)
            {
                _rewriter = rewriter;
                _owner = owner;
            }

            public static ImmutableArray<Symbol> Collect(LambdaClosureRewriter rewriter, MethodSymbol owner, BoundStatement body)
            {
                var c = new OwnCapturedSymbolCollector(rewriter, owner);
                c.RewriteStatement(body);
                return c._symbols.ToImmutable();
            }

            protected override BoundExpression RewriteLambdaExpression(BoundLambdaExpression node)
            {
                AddOwned(LambdaCaptureCollector.Collect(_rewriter, node.Method, node.Body, out _));
                return base.RewriteLambdaExpression(node);
            }

            // A byref cannot live across a suspension, so what an async or iterator local function captures goes to cells too
            protected override BoundStatement RewriteLocalFunctionStatement(BoundLocalFunctionStatement node)
            {
                if (node.LocalFunction.IsAsync || IRLowering.ContainsYield(node.Body))
                    AddOwned(LambdaCaptureCollector.Collect(_rewriter, node.LocalFunction, node.Body, out _));
                return base.RewriteLocalFunctionStatement(node);
            }

            private void AddOwned(ImmutableArray<Symbol> captures)
            {
                for (int i = 0; i < captures.Length; i++)
                {
                    var s = captures[i];
                    if (ReferenceEquals(s.ContainingSymbol, _owner) && _seen.Add(s))
                        _symbols.Add(s);
                }
            }
        }

        private sealed class LocalFunctionIndexer : BoundTreeRewriter
        {
            private readonly Dictionary<LocalFunctionSymbol, BoundLocalFunctionStatement> _localFunctions;

            public LocalFunctionIndexer(Dictionary<LocalFunctionSymbol, BoundLocalFunctionStatement> localFunctions)
            {
                _localFunctions = localFunctions;
            }

            protected override BoundStatement RewriteLocalFunctionStatement(BoundLocalFunctionStatement node)
            {
                _localFunctions[node.LocalFunction] = node;
                return base.RewriteLocalFunctionStatement(node);
            }
        }

        private bool TryGetLocalFunction(LocalFunctionSymbol function, [NotNullWhen(true)] out BoundLocalFunctionStatement? statement)
        {
            if (_localFunctions is null)
            {
                _localFunctions = new Dictionary<LocalFunctionSymbol, BoundLocalFunctionStatement>(ReferenceEqualityComparer<LocalFunctionSymbol>.Instance);
                if (_rootBody is not null)
                    new LocalFunctionIndexer(_localFunctions).RewriteNode(_rootBody);
            }

            return _localFunctions.TryGetValue(function, out statement);
        }

        private static NamedTypeSymbol GetThisType(MethodSymbol method)
        {
            for (Symbol? owner = method.ContainingSymbol; owner is not null; owner = owner.ContainingSymbol)
            {
                if (owner is NamedTypeSymbol type)
                    return type;
            }

            throw new InvalidOperationException($"Lambda '{method.Name}' has no containing type.");
        }

        /// <summary>Preserves a captured symbol mapping while entering a nested method scope</summary>
        private readonly struct SavedCell
        {
            public readonly Symbol Symbol;
            public readonly bool HadOld;
            public readonly BoundExpression? Old;

            public SavedCell(Symbol symbol, bool hadOld, BoundExpression? old)
            {
                Symbol = symbol;
                HadOld = hadOld;
                Old = old;
            }
        }

        public LambdaClosureRewriter(Compilation compilation)
        {
            _compilation = compilation ?? throw new ArgumentNullException(nameof(compilation));
            _closureType = _compilation.CreateArrayType(_compilation.GetSpecialType(SpecialType.System_Object), rank: 1);
        }
        private static ImmutableArray<TypeParameterSymbol> GetEnclosingMethodTypeParameters(MethodSymbol lambda)
        {
            for (Symbol? containing = lambda.ContainingSymbol; containing is MethodSymbol method; containing = method.ContainingSymbol)
            {
                if (!method.TypeParameters.IsDefaultOrEmpty)
                    return method.TypeParameters;
            }
            return ImmutableArray<TypeParameterSymbol>.Empty;
        }

        protected override BoundMethodBody RewriteMethodBody(BoundMethodBody node)
        {
            _rootBody = node.Body;
            var body = RewriteMethodLike(node.Syntax, node.Method, node.Body, closureParameterOpt: null, externalCaptures: ImmutableArray<Symbol>.Empty, out _);
            if (!ReferenceEquals(body, node.Body))
                return new BoundMethodBody(node.Syntax, node.Method, body);

            return node;
        }

        /// <summary>Rewrites a lambda body and materializes its closure target when captures exist</summary>
        protected override BoundExpression RewriteLambdaExpression(BoundLambdaExpression node)
        {
            ImmutableArray<Symbol> externalCaptures = LambdaCaptureCollector.Collect(this, node.Method, node.Body, out bool usesThis);

            ParameterSymbol? closureParameter = null;
            MethodSymbol targetMethod = node.Method;
            BoundExpression? target = node.TargetOpt is null ? null : RewriteExpression(node.TargetOpt);
            BoundExpression? thisInBody = null;
            ImmutableArray<TypeParameterSymbol> enclosingTypeParameters = GetEnclosingMethodTypeParameters(node.Method);

            if (!externalCaptures.IsDefaultOrEmpty || usesThis || !enclosingTypeParameters.IsDefaultOrEmpty)
            {
                var closureMethod = new ClosureLambdaMethodSymbol(node.Method, enclosingTypeParameters);
                var parameters = ImmutableArray.CreateBuilder<ParameterSymbol>(node.Method.Parameters.Length + 1);
                NamedTypeSymbol thisType = GetThisType(node.Method);
                BoundExpression outerThis = _currentThis ?? new BoundThisExpression(new ThisExpressionSyntax(default), thisType);
                if (!externalCaptures.IsDefaultOrEmpty)
                {
                    closureParameter = new ParameterSymbol(
                        name: "<>closure",
                        containing: closureMethod,
                        type: _closureType,
                        locations: ImmutableArray<Location>.Empty);
                    parameters.Add(closureParameter);

                    ImmutableArray<BoundExpression>.Builder cells = ImmutableArray.CreateBuilder<BoundExpression>(externalCaptures.Length + 1);
                    for (int i = 0; i < externalCaptures.Length; i++)
                    {
                        if (!_cellByCapturedSymbol.TryGetValue(externalCaptures[i], out var cell))
                        {
                            throw new NotSupportedException(
                                $"Cannot build closure for captured symbol '{externalCaptures[i].Name}'. The defining scope has not been closure-lowered.");
                        }
                        cells.Add(cell);
                        if (_cellLocalsByCapturedSymbol.TryGetValue(externalCaptures[i], out List<LocalSymbol>? cellLocals))
                        {
                            foreach (LocalSymbol cellLocal in cellLocals)
                                closureMethod.CellSlots[cellLocal] = i;
                        }
                    }
                    // 'this' never changes, so each closure can hold its own cell for it
                    if (usesThis)
                    {
                        cells.Add(CreateCell(node.Syntax, thisType, outerThis));
                        thisInBody = new BoundClosureAccessExpression(
                            node.Syntax,
                            thisType,
                            new BoundClosureSlotExpression(node.Syntax, GetCellType(thisType), new BoundParameterExpression(node.Syntax, closureParameter), externalCaptures.Length));
                    }
                    target = new BoundClosureCreationExpression(node.Syntax, _closureType, cells.ToImmutable());
                }
                else if (usesThis)
                {
                    // Nothing else is captured, so the delegate closes over 'this' directly
                    var thisParameter = new ParameterSymbol(
                        name: "<>this",
                        containing: closureMethod,
                        type: thisType,
                        locations: ImmutableArray<Location>.Empty);
                    parameters.Add(thisParameter);
                    thisInBody = new BoundParameterExpression(node.Syntax, thisParameter);
                    target = outerThis;
                }
                parameters.AddRange(node.Method.Parameters);
                closureMethod.SetParameters(parameters.ToImmutable());
                targetMethod = closureMethod;
            }

            BoundExpression? outerThisInBody = _currentThis;
            _currentThis = thisInBody;
            BoundStatement body = RewriteMethodLike(node.Syntax, node.Method, node.Body, closureParameter, externalCaptures, out _);
            _currentThis = outerThisInBody;

            if (!ReferenceEquals(body, node.Body) || !ReferenceEquals(targetMethod, node.Method) || !ReferenceEquals(target, node.TargetOpt))
            {
                return new BoundLambdaExpression(
                    (ExpressionSyntax)node.Syntax,
                    (NamedTypeSymbol)node.Type,
                    targetMethod,
                    node.InvokeMethod,
                    body,
                    node.IsStatic,
                    node.IsAsync,
                    target);
            }

            return node;
        }
        // One element holds the variable, so its address is that of the element
        private ArrayTypeSymbol GetCellType(TypeSymbol type)
            => _compilation.CreateArrayType(type is ByRefTypeSymbol byRef ? byRef.ElementType : type, rank: 1);
        private BoundClosureCellCreationExpression CreateCell(SyntaxNode syntax, TypeSymbol type, BoundExpression value)
            => new(syntax, GetCellType(type), value);
        private static TypeSymbol GetCapturedType(Symbol symbol) => symbol switch
        {
            LocalSymbol local => local.Type,
            ParameterSymbol parameter => parameter.Type,
            _ => throw new NotSupportedException($"Cannot capture '{symbol.Name}'.")
        };
        protected override BoundStatement RewriteLocalFunctionStatement(BoundLocalFunctionStatement node)
        {
            // A local function has its own 'this', whoever calls it passes the one they have
            BoundExpression? outerThis = _currentThis;
            _currentThis = null;
            var body = RewriteMethodLike(
                node.Syntax,
                node.LocalFunction,
                node.Body,
                closureParameterOpt: null,
                externalCaptures: ImmutableArray<Symbol>.Empty,
                out var bodyChanged);
            _currentThis = outerThis;

            if (bodyChanged || !ReferenceEquals(body, node.Body))
            {
                return new BoundLocalFunctionStatement(
                    (LocalFunctionStatementSyntax)node.Syntax,
                    node.LocalFunction,
                    body);
            }

            return node;
        }
        protected override BoundCatchBlock RewriteCatchBlock(BoundCatchBlock node)
        {
            var rewritten = base.RewriteCatchBlock(node);
            if (node.ExceptionLocalOpt is not LocalSymbol exceptionLocal ||
                !_cellByCapturedSymbol.TryGetValue(exceptionLocal, out var cell) || cell is not BoundLocalExpression cellLocal)
            {
                return rewritten;
            }

            var cellInit = CreateCell(
                node.Syntax, exceptionLocal.Type, new BoundLocalExpression(node.Syntax, exceptionLocal));
            var declaration = new BoundLocalDeclarationStatement(node.Syntax, cellLocal.Local, cellInit);
            BoundExpression? filter = rewritten.FilterOpt;
            BoundBlockStatement body = rewritten.Body;
            if (filter is not null)
            {
                filter = new BoundSequenceExpression(
                    filter.Syntax,
                    ImmutableArray.Create(cellLocal.Local),
                    ImmutableArray.Create<BoundStatement>(declaration),
                    filter);
            }
            else
            {
                body = new BoundBlockStatement(body.Syntax, body.Statements.Insert(0, declaration));
            }

            return new BoundCatchBlock((CatchClauseSyntax)node.Syntax, node.ExceptionType, exceptionLocal, filter, body);
        }

        protected override BoundStatement RewriteLocalDeclarationStatement(BoundLocalDeclarationStatement node)
        {
            if (_cellByCapturedSymbol.TryGetValue(node.Local, out var cell) && cell is BoundLocalExpression cellLocal)
            {
                var init = node.Initializer is null
                    ? MakeDefaultValue(node.Syntax, node.Local.Type)
                    : RewriteExpression(node.Initializer);

                var cellInit = CreateCell(node.Syntax, node.Local.Type, init);
                return new BoundLocalDeclarationStatement(node.Syntax, cellLocal.Local, cellInit);
            }

            return base.RewriteLocalDeclarationStatement(node);
        }

        protected override BoundExpression RewriteRefExpression(BoundRefExpression node)
        {
            if (!node.DeclaresOperand || node.Operand is not BoundLocalExpression local ||
                !_cellByCapturedSymbol.TryGetValue(local.Local, out BoundExpression? cell) || cell is not BoundLocalExpression cellLocal)
            {
                return base.RewriteRefExpression(node);
            }

            return new BoundRefExpression(node.Syntax, node.Type, new BoundSequenceExpression(
                node.Syntax,
                ImmutableArray<LocalSymbol>.Empty,
                ImmutableArray.Create<BoundStatement>(DeclareEmptyCell(node.Syntax, local.Local, cellLocal.Local)),
                new BoundClosureAccessExpression(node.Syntax, local.Local.Type, cellLocal)));
        }

        private BoundLocalDeclarationStatement DeclareEmptyCell(SyntaxNode syntax, LocalSymbol captured, LocalSymbol cell)
            => new BoundLocalDeclarationStatement(syntax, cell, CreateCell(syntax, captured.Type, MakeDefaultValue(syntax, captured.Type)));

        protected override BoundExpression RewriteIsPatternExpression(BoundIsPatternExpression node)
        {
            if (node.DeclaredLocalOpt is not LocalSymbol local ||
                !_cellByCapturedSymbol.TryGetValue(local, out BoundExpression? cell) || cell is not BoundLocalExpression cellLocal)
            {
                return base.RewriteIsPatternExpression(node);
            }

            return MatchInto(
                node,
                RewriteExpression(node.Operand),
                new BoundClosureAccessExpression(node.Syntax, local.Type, cellLocal),
                local.ContainingSymbol!,
                ImmutableArray.Create<BoundStatement>(DeclareEmptyCell(node.Syntax, local, cellLocal.Local)));
        }

        protected override BoundExpression RewriteExpressionCore(BoundExpression node)
        {
            switch (node)
            {
                case BoundLocalExpression local when _cellByCapturedSymbol.TryGetValue(local.Local, out var localCell):
                    return new BoundClosureAccessExpression(local.Syntax, local.Local.Type, localCell);

                case BoundParameterExpression parameter when _cellByCapturedSymbol.TryGetValue(parameter.Parameter, out var parameterCell):
                    return new BoundClosureAccessExpression(parameter.Syntax, parameter.Parameter.Type, parameterCell);

                case BoundThisExpression when _currentThis is not null:
                    return _currentThis;

                // Still a base expression, a base call must stay non-virtual
                case BoundBaseExpression baseExpression when _currentThis is not null:
                    return new BoundBaseExpression((ExpressionSyntax)baseExpression.Syntax, baseExpression.ContainingType, baseExpression.BaseType, _currentThis);

                default:
                    return base.RewriteExpressionCore(node);
            }
        }

        protected override BoundExpression RewriteCallExpression(BoundCallExpression node)
        {
            BoundExpression rewritten = base.RewriteCallExpression(node);
            if (_currentThis is null ||
                rewritten is not BoundCallExpression call ||
                call.ReceiverOpt is not null ||
                call.Method.IsStatic)
            {
                return rewritten;
            }

            return new BoundCallExpression(call.Syntax, _currentThis, call.Method, call.Arguments, call.ConstrainedToTypeOpt);
        }

        /// <summary>Rewrites a method-like body under the closure cells visible in that scope</summary>
        /// <remarks>Owned captures allocate cells while external captures bind to closure slots</remarks>
        private BoundStatement RewriteMethodLike(
            SyntaxNode syntax,
            MethodSymbol method,
            BoundStatement body,
            ParameterSymbol? closureParameterOpt,
            ImmutableArray<Symbol> externalCaptures,
            out bool changed)
        {
            changed = false;
            var saved = new List<SavedCell>();
            var prologue = ImmutableArray.CreateBuilder<BoundStatement>();

            // Nested scopes may shadow a mapping and must restore it on exit
            void PushCell(Symbol symbol, BoundExpression cell)
            {
                bool hadOld = _cellByCapturedSymbol.TryGetValue(symbol, out var old);
                saved.Add(new SavedCell(symbol, hadOld, old));
                _cellByCapturedSymbol[symbol] = cell;
            }

            LocalSymbol NewCellLocal(Symbol symbol)
            {
                var cellLocal = new LocalSymbol(
                    name: $"<>cell{_tempId++}_{symbol.Name}",
                    containing: method,
                    type: GetCellType(GetCapturedType(symbol)),
                    locations: ImmutableArray<Location>.Empty);
                if (!_cellLocalsByCapturedSymbol.TryGetValue(symbol, out List<LocalSymbol>? cellLocals))
                    _cellLocalsByCapturedSymbol.Add(symbol, cellLocals = new List<LocalSymbol>());
                cellLocals.Add(cellLocal);
                return cellLocal;
            }

            try
            {
                if (closureParameterOpt is not null)
                {
                    var closureExpr = new BoundParameterExpression(syntax, closureParameterOpt);
                    // A local function here gets the cells themselves, which a lambda nested next to it can hold too
                    var declaredFunctions = new Dictionary<LocalFunctionSymbol, BoundLocalFunctionStatement>(ReferenceEqualityComparer<LocalFunctionSymbol>.Instance);
                    new LocalFunctionIndexer(declaredFunctions).RewriteNode(body);
                    for (int i = 0; i < externalCaptures.Length; i++)
                    {
                        BoundExpression cell = new BoundClosureSlotExpression(syntax, GetCellType(GetCapturedType(externalCaptures[i])), closureExpr, i);
                        if (declaredFunctions.Count != 0)
                        {
                            LocalSymbol cellLocal = NewCellLocal(externalCaptures[i]);
                            prologue.Add(new BoundLocalDeclarationStatement(syntax, cellLocal, cell));
                            cell = new BoundLocalExpression(syntax, cellLocal);
                        }
                        PushCell(externalCaptures[i], cell);
                    }
                }

                ImmutableArray<Symbol> ownCaptured = OwnCapturedSymbolCollector.Collect(this, method, body);
                for (int i = 0; i < ownCaptured.Length; i++)
                {
                    var symbol = ownCaptured[i];
                    LocalSymbol cellLocal = NewCellLocal(symbol);
                    var cellExpr = new BoundLocalExpression(syntax, cellLocal);
                    PushCell(symbol, cellExpr);

                    if (symbol is ParameterSymbol parameter)
                    {
                        var init = new BoundParameterExpression(syntax, parameter);
                        var cellInit = CreateCell(syntax, parameter.Type, init);
                        prologue.Add(new BoundLocalDeclarationStatement(syntax, cellLocal, cellInit));
                    }
                }

                var rewrittenBody = RewriteStatement(body);

                if (prologue.Count != 0)
                {
                    if (rewrittenBody is BoundBlockStatement block)
                    {
                        var statements = ImmutableArray.CreateBuilder<BoundStatement>(prologue.Count + block.Statements.Length);
                        statements.AddRange(prologue);
                        statements.AddRange(block.Statements);
                        rewrittenBody = new BoundBlockStatement(block.Syntax, statements.ToImmutable());
                    }
                    else
                    {
                        var statements = ImmutableArray.CreateBuilder<BoundStatement>(prologue.Count + 1);
                        statements.AddRange(prologue);
                        statements.Add(rewrittenBody);
                        rewrittenBody = new BoundBlockStatement(syntax, statements.ToImmutable());
                    }
                }

                changed = !ReferenceEquals(rewrittenBody, body) || prologue.Count != 0 || closureParameterOpt is not null;
                return rewrittenBody;
            }
            finally
            {
                for (int i = saved.Count - 1; i >= 0; i--)
                {
                    var item = saved[i];
                    if (item.HadOld)
                        _cellByCapturedSymbol[item.Symbol] = item.Old!;
                    else
                        _cellByCapturedSymbol.Remove(item.Symbol);
                }
            }
        }

        private BoundExpression MakeDefaultValue(SyntaxNode syntax, TypeSymbol type)
        {
            if (type.IsReferenceType || type is PointerTypeSymbol || type is ByRefTypeSymbol)
                return new BoundLiteralExpression(syntax, NullTypeSymbol.Instance, null);

            return type.SpecialType switch
            {
                SpecialType.System_Boolean => new BoundLiteralExpression(syntax, type, false),
                SpecialType.System_Char => new BoundLiteralExpression(syntax, type, '\0'),
                SpecialType.System_Int8 => new BoundLiteralExpression(syntax, type, (sbyte)0),
                SpecialType.System_UInt8 => new BoundLiteralExpression(syntax, type, (byte)0),
                SpecialType.System_Int16 => new BoundLiteralExpression(syntax, type, (short)0),
                SpecialType.System_UInt16 => new BoundLiteralExpression(syntax, type, (ushort)0),
                SpecialType.System_Int32 => new BoundLiteralExpression(syntax, type, 0),
                SpecialType.System_UInt32 => new BoundLiteralExpression(syntax, type, 0u),
                SpecialType.System_Int64 => new BoundLiteralExpression(syntax, type, 0L),
                SpecialType.System_UInt64 => new BoundLiteralExpression(syntax, type, 0UL),
                SpecialType.System_Single => new BoundLiteralExpression(syntax, type, 0f),
                SpecialType.System_Double => new BoundLiteralExpression(syntax, type, 0d),
                _ when type is NamedTypeSymbol named && named.IsValueType
                    => new BoundObjectCreationExpression(syntax, named, constructorOpt: null, ImmutableArray<BoundExpression>.Empty),
                _ => new BoundLiteralExpression(syntax, type, 0),
            };
        }
    }
    /// <summary>Lowers local function captures into hidden by-ref parameters</summary>
    internal sealed class LocalFunctionClosureRewriter : BoundTreeRewriterWithStackGuard
    {
        private readonly Compilation _compilation;
        private readonly List<Dictionary<LocalFunctionSymbol, CaptureInfo>> _localFunctionScopes = new();
        private readonly Dictionary<LocalFunctionSymbol, BoundLocalFunctionStatement> _localFunctionStatements =
            new(ReferenceEqualityComparer<LocalFunctionSymbol>.Instance);
        private Dictionary<Symbol, ParameterSymbol> _captureParameterMap =
            new(ReferenceEqualityComparer<Symbol>.Instance);
        // Inside a lambda, where the closure holds the cells that local functions it calls capture
        private Dictionary<Symbol, BoundExpression> _closureSlots =
            new(ReferenceEqualityComparer<Symbol>.Instance);

        /// <summary>Describes the lowered signature and capture order of a local function</summary>
        private readonly struct CaptureInfo
        {
            public readonly LocalFunctionSymbol Original;
            public readonly LocalFunctionSymbol Lowered;
            public readonly ImmutableArray<Symbol> CapturedSymbols;
            public readonly ImmutableArray<ParameterSymbol> HiddenParameters;
            public readonly ImmutableArray<TypeSymbol> TypeArguments;

            public CaptureInfo(
                LocalFunctionSymbol original,
                LocalFunctionSymbol lowered,
                ImmutableArray<Symbol> capturedSymbols,
                ImmutableArray<ParameterSymbol> hiddenParameters,
                ImmutableArray<TypeSymbol> typeArguments = default)
            {
                Original = original;
                Lowered = lowered;
                CapturedSymbols = capturedSymbols.IsDefault ? ImmutableArray<Symbol>.Empty : capturedSymbols;
                HiddenParameters = hiddenParameters.IsDefault ? ImmutableArray<ParameterSymbol>.Empty : hiddenParameters;
                TypeArguments = typeArguments.IsDefault ? ImmutableArray<TypeSymbol>.Empty : typeArguments;
            }
        }

        /// <summary>Preserves a capture parameter mapping across nested local functions</summary>
        private readonly struct SavedCaptureParameter
        {
            public readonly Symbol Symbol;
            public readonly bool HadOldValue;
            public readonly ParameterSymbol OldValue;

            public SavedCaptureParameter(Symbol symbol, bool hadOldValue, ParameterSymbol oldValue)
            {
                Symbol = symbol;
                HadOldValue = hadOldValue;
                OldValue = oldValue;
            }
        }

        /// <summary>Collects symbols used by a local function and owned by an outer scope</summary>
        private sealed class CaptureCollector : BoundTreeRewriter
        {
            private readonly MethodSymbol _owner;
            private readonly HashSet<Symbol> _seen = new(ReferenceEqualityComparer<Symbol>.Instance);
            private readonly ImmutableArray<Symbol>.Builder _captures = ImmutableArray.CreateBuilder<Symbol>();
            private readonly List<LocalFunctionSymbol> _called = new();

            private CaptureCollector(MethodSymbol owner)
            {
                _owner = owner;
            }

            public static ImmutableArray<Symbol> Collect(MethodSymbol owner, BoundStatement body, out List<LocalFunctionSymbol> called)
            {
                var collector = new CaptureCollector(owner);
                collector.RewriteStatement(body);
                called = collector._called;
                return collector._captures.ToImmutable();
            }

            protected override BoundStatement RewriteLocalFunctionStatement(BoundLocalFunctionStatement node)
                => node;

            protected override BoundExpression RewriteCallExpression(BoundCallExpression node)
            {
                if (node.Method.OriginalDefinition is LocalFunctionSymbol function)
                    _called.Add(function);
                return base.RewriteCallExpression(node);
            }

            protected override BoundExpression RewriteLambdaExpression(BoundLambdaExpression node)
            {
                if (node.TargetOpt is not null)
                    RewriteExpression(node.TargetOpt);
                return node;
            }

            protected override BoundExpression RewriteExpressionCore(BoundExpression node)
            {
                switch (node)
                {
                    case BoundLocalExpression local when !ReferenceEquals(local.Local.ContainingSymbol, _owner):
                        Add(local.Local);
                        return node;

                    case BoundParameterExpression parameter when !ReferenceEquals(parameter.Parameter.ContainingSymbol, _owner):
                        Add(parameter.Parameter);
                        return node;

                    default:
                        return base.RewriteExpressionCore(node);
                }
            }

            private void Add(Symbol symbol)
            {
                if (_seen.Add(symbol))
                    _captures.Add(symbol);
            }
        }

        /// <summary>Collects nested local function declarations without entering lambda bodies</summary>
        private sealed class NestedLocalFunctionCollector : BoundTreeRewriter
        {
            private readonly ImmutableArray<BoundLocalFunctionStatement>.Builder _localFunctions =
                ImmutableArray.CreateBuilder<BoundLocalFunctionStatement>();

            private NestedLocalFunctionCollector()
            {
            }

            public static ImmutableArray<BoundLocalFunctionStatement> Collect(BoundStatement body)
            {
                var collector = new NestedLocalFunctionCollector();
                collector.RewriteStatement(body);
                return collector._localFunctions.ToImmutable();
            }

            protected override BoundStatement RewriteLocalFunctionStatement(BoundLocalFunctionStatement node)
            {
                _localFunctions.Add(node);
                return node;
            }
        }

        public LocalFunctionClosureRewriter(Compilation compilation)
        {
            _compilation = compilation ?? throw new ArgumentNullException(nameof(compilation));
        }

        protected override BoundStatement RewriteBlockStatement(BoundBlockStatement node)
        {
            bool changed;
            ImmutableArray<BoundStatement> statements;
            if (node.Syntax is SwitchSectionSyntax)
            {
                statements = RewriteStatements(node.Statements, out changed);
            }
            else
            {
                statements = RewriteScopedStatements(node.Statements, out changed);
            }
            if (changed)
                return new BoundBlockStatement(node.Syntax, statements);

            return node;
        }

        protected override BoundStatement RewriteStatementList(BoundStatementList node)
        {
            var statements = RewriteScopedStatements(node.Statements, out var changed);
            if (changed)
                return new BoundStatementList(node.Syntax, statements);

            return node;
        }

        protected override BoundStatement RewriteLocalFunctionStatement(BoundLocalFunctionStatement node)
        {
            if (!TryGetCaptureInfo(node.LocalFunction, out var info))
                return base.RewriteLocalFunctionStatement(node);

            var saved = PushCaptureParameters(node.Syntax, info);
            try
            {
                var body = RewriteStatement(node.Body);
                if (!ReferenceEquals(body, node.Body) || !ReferenceEquals(info.Lowered, node.LocalFunction))
                {
                    return new BoundLocalFunctionStatement(
                        (LocalFunctionStatementSyntax)node.Syntax,
                        info.Lowered,
                        body);
                }

                return node;
            }
            finally
            {
                PopCaptureParameters(saved);
            }
        }

        protected override BoundExpression RewriteExpressionCore(BoundExpression node)
        {
            switch (node)
            {
                case BoundLocalExpression local when _captureParameterMap.TryGetValue(local.Local, out var localCapture):
                    return new BoundParameterExpression(local.Syntax, localCapture);

                case BoundParameterExpression parameter when _captureParameterMap.TryGetValue(parameter.Parameter, out var parameterCapture):
                    return new BoundParameterExpression(parameter.Syntax, parameterCapture);

                case BoundCallExpression call:
                    return RewriteCallExpressionWithCaptures(call);

                case BoundLambdaExpression lambda:
                    return RewriteClosedLambdaExpression(lambda);

                default:
                    return base.RewriteExpressionCore(node);
            }
        }

        /// <summary>Rewrites lambda references to captured symbols through current hidden parameters</summary>
        private BoundExpression RewriteClosedLambdaExpression(BoundLambdaExpression node)
        {
            var target = node.TargetOpt is null ? null : RewriteExpression(node.TargetOpt);

            // The hidden parameters around a lambda are out of its reach, it only has what its closure holds
            Dictionary<Symbol, ParameterSymbol> outerParameters = _captureParameterMap;
            Dictionary<Symbol, BoundExpression> outerSlots = _closureSlots;
            _captureParameterMap = new Dictionary<Symbol, ParameterSymbol>(ReferenceEqualityComparer<Symbol>.Instance);
            _closureSlots = CreateClosureSlots(node);
            BoundStatement body = RewriteStatement(node.Body);
            _captureParameterMap = outerParameters;
            _closureSlots = outerSlots;

            if (!ReferenceEquals(target, node.TargetOpt) || !ReferenceEquals(body, node.Body))
            {
                return new BoundLambdaExpression(
                    (ExpressionSyntax)node.Syntax,
                    (NamedTypeSymbol)node.Type,
                    node.Method,
                    node.InvokeMethod,
                    body,
                    node.IsStatic,
                    node.IsAsync,
                    target);
            }
            return node;
        }

        private Dictionary<Symbol, BoundExpression> CreateClosureSlots(BoundLambdaExpression node)
        {
            var slots = new Dictionary<Symbol, BoundExpression>(ReferenceEqualityComparer<Symbol>.Instance);
            if (node.Method is not LambdaClosureRewriter.ClosureLambdaMethodSymbol closureMethod || closureMethod.CellSlots.Count == 0)
                return slots;

            var closure = new BoundParameterExpression(node.Syntax, closureMethod.Parameters[0]);
            foreach ((LocalSymbol cell, int slot) in closureMethod.CellSlots)
                slots[cell] = new BoundClosureSlotExpression(node.Syntax, cell.Type, closure, slot);
            return slots;
        }

        /// <summary>Appends hidden capture arguments to local function calls</summary>
        private BoundExpression RewriteCallExpressionWithCaptures(BoundCallExpression node)
        {
            var receiver = node.ReceiverOpt is null ? null : RewriteExpression(node.ReceiverOpt);
            var arguments = RewriteExpressions(node.Arguments, out var argsChanged);
            var localFunction = node.Method.OriginalDefinition as LocalFunctionSymbol;
            if (localFunction != null && TryGetCaptureInfo(localFunction, out var info))
            {
                ImmutableArray<BoundExpression> rewrittenArguments = arguments;

                if (!info.HiddenParameters.IsDefaultOrEmpty)
                {
                    var builder = ImmutableArray.CreateBuilder<BoundExpression>(arguments.Length + info.HiddenParameters.Length);
                    builder.AddRange(arguments);

                    for (int i = 0; i < info.HiddenParameters.Length; i++)
                    {
                        var hiddenParameter = info.HiddenParameters[i];
                        var capturedValue = MakeCurrentCaptureValueExpression(node.Syntax, info.CapturedSymbols[i]);

                        builder.Add(hiddenParameter.Type is ByRefTypeSymbol
                            ? new BoundRefExpression(node.Syntax, hiddenParameter.Type, capturedValue)
                            : capturedValue);
                    }

                    rewrittenArguments = builder.ToImmutable();
                }
                var targetMethod = RewriteLocalFunctionCallTarget(node.Method, localFunction, info);
                if (!ReferenceEquals(receiver, node.ReceiverOpt) ||
                    argsChanged ||
                    !ReferenceEquals(targetMethod, node.Method) ||
                    rewrittenArguments.Length != node.Arguments.Length)
                {
                    return new BoundCallExpression(node.Syntax, receiver, targetMethod, rewrittenArguments, node.ConstrainedToTypeOpt);
                }

                return node;
            }

            if (!ReferenceEquals(receiver, node.ReceiverOpt) || argsChanged)
                return new BoundCallExpression(node.Syntax, receiver, node.Method, arguments, node.ConstrainedToTypeOpt);

            return node;
        }
        /// <summary>Retargets direct and constructed calls to the lowered local function symbol</summary>
        private MethodSymbol RewriteLocalFunctionCallTarget(
            MethodSymbol method,
            LocalFunctionSymbol original,
            CaptureInfo info)
        {
            var lowered = info.Lowered;

            if (method is ConstructedMethodSymbol constructed &&
                ReferenceEquals(constructed.OriginalDefinition, original))
            {
                return new ConstructedMethodSymbol(
                    lowered,
                    constructed.TypeArguments,
                    _compilation.TypeManager);
            }

            if (!info.TypeArguments.IsDefaultOrEmpty)
                return new ConstructedMethodSymbol(lowered, info.TypeArguments, _compilation.TypeManager);

            return lowered;
        }
        /// <summary>Rewrites statements under the local functions declared in the same scope</summary>
        private ImmutableArray<BoundStatement> RewriteScopedStatements(
            ImmutableArray<BoundStatement> statements,
            out bool changed)
        {
            changed = false;
            if (statements.IsDefaultOrEmpty)
                return statements;

            var localFunctions = CollectCaptureInfos(statements);
            _localFunctionScopes.Add(localFunctions);

            try
            {
                var builder = ImmutableArray.CreateBuilder<BoundStatement>(statements.Length);
                for (int i = 0; i < statements.Length; i++)
                {
                    var statement = statements[i];
                    var rewritten = RewriteStatement(statement);
                    if (!ReferenceEquals(rewritten, statement))
                        changed = true;
                    builder.Add(rewritten);
                }

                return changed ? builder.ToImmutable() : statements;
            }
            finally
            {
                _localFunctionScopes.RemoveAt(_localFunctionScopes.Count - 1);
            }
        }

        /// <summary>Builds capture metadata for local functions declared directly in a scope</summary>
        private Dictionary<LocalFunctionSymbol, CaptureInfo> CollectCaptureInfos(ImmutableArray<BoundStatement> statements)
        {
            var map = new Dictionary<LocalFunctionSymbol, CaptureInfo>(ReferenceEqualityComparer<LocalFunctionSymbol>.Instance);

            // A local function may call one declared later in its scope
            RegisterLocalFunctions(statements);

            for (int i = 0; i < statements.Length; i++)
            {
                if (statements[i] is BoundLocalFunctionStatement localFunction)
                {
                    map[localFunction.LocalFunction] = CreateCaptureInfo(localFunction);
                }
                else if (statements[i] is BoundBlockStatement section && section.Syntax is SwitchSectionSyntax)
                {
                    foreach (var (symbol, info) in CollectCaptureInfos(section.Statements))
                        map[symbol] = info;
                }
            }

            return map;
        }

        private void RegisterLocalFunctions(ImmutableArray<BoundStatement> statements)
        {
            for (int i = 0; i < statements.Length; i++)
            {
                if (statements[i] is BoundLocalFunctionStatement localFunction)
                    _localFunctionStatements[localFunction.LocalFunction] = localFunction;
                else if (statements[i] is BoundBlockStatement section && section.Syntax is SwitchSectionSyntax)
                    RegisterLocalFunctions(section.Statements);
            }
        }

        /// <summary>Collects direct and transitively required captures in stable encounter order</summary>
        private ImmutableArray<Symbol> CollectRequiredCaptures(MethodSymbol owner, BoundStatement body, HashSet<MethodSymbol> visited)
        {
            var captures = ImmutableArray.CreateBuilder<Symbol>();
            var seen = new HashSet<Symbol>(ReferenceEqualityComparer<Symbol>.Instance);

            void Add(Symbol symbol)
            {
                if (seen.Add(symbol))
                    captures.Add(symbol);
            }

            void AddFrom(BoundLocalFunctionStatement function)
            {
                ImmutableArray<Symbol> functionCaptures = CollectRequiredCaptures(function.LocalFunction, function.Body, visited);
                for (int i = 0; i < functionCaptures.Length; i++)
                {
                    if (!ReferenceEquals(functionCaptures[i].ContainingSymbol, owner))
                        Add(functionCaptures[i]);
                }
            }

            ImmutableArray<Symbol> directCaptures = CaptureCollector.Collect(owner, body, out List<LocalFunctionSymbol> called);
            for (int i = 0; i < directCaptures.Length; i++)
                Add(directCaptures[i]);

            ImmutableArray<BoundLocalFunctionStatement> nestedLocalFunctions = NestedLocalFunctionCollector.Collect(body);
            for (int i = 0; i < nestedLocalFunctions.Length; i++)
            {
                if (visited.Add(nestedLocalFunctions[i].LocalFunction))
                    AddFrom(nestedLocalFunctions[i]);
            }

            // A call passes the captures of the callee on, so the caller has to hold them too
            for (int i = 0; i < called.Count; i++)
            {
                if (visited.Add(called[i]) && _localFunctionStatements.TryGetValue(called[i], out BoundLocalFunctionStatement? callee))
                    AddFrom(callee);
            }

            return captures.ToImmutable();
        }

        /// <summary>Creates a lowered local function symbol with hidden capture parameters</summary>
        private CaptureInfo CreateCaptureInfo(BoundLocalFunctionStatement statement)
        {
            var original = statement.LocalFunction;
            var visited = new HashSet<MethodSymbol>(ReferenceEqualityComparer<MethodSymbol>.Instance) { original };
            ImmutableArray<Symbol> capturedSymbols = CollectRequiredCaptures(original, statement.Body, visited);
            var enclosingTypeParameters = GetEnclosingMethodTypeParameters(original);

            if (capturedSymbols.IsDefaultOrEmpty && enclosingTypeParameters.IsDefaultOrEmpty)
                return new CaptureInfo(original, original, capturedSymbols, ImmutableArray<ParameterSymbol>.Empty);

            var declaration = original.Declaration;
            var tree = original.DeclaringSyntaxReferences.Length != 0
                ? original.DeclaringSyntaxReferences[0].SyntaxTree
                : throw new InvalidOperationException("Local function syntax reference is missing.");

            var lowered = new LocalFunctionSymbol(
                original.Name,
                original.ContainingSymbol ?? throw new InvalidOperationException("Local function containing symbol is missing."),
                declaration,
                tree,
                original.Locations,
                original.IsStatic,
                original.IsAsync,
                original.IsExtern);
            // A local function is emitted as a method of a non-generic host type, so the type
            // parameters of the enclosing method have to become its own and be passed by every call.
            var loweredTypeParameters = enclosingTypeParameters.IsDefaultOrEmpty
                ? original.TypeParameters
                : enclosingTypeParameters;
            lowered.SetTypeParameters(loweredTypeParameters);

            var allParameters = ImmutableArray.CreateBuilder<ParameterSymbol>(original.Parameters.Length + capturedSymbols.Length);
            allParameters.AddRange(original.Parameters);

            bool suspends = original.IsAsync || IRLowering.ContainsYield(statement.Body);
            var hiddenParameters = ImmutableArray.CreateBuilder<ParameterSymbol>(capturedSymbols.Length);
            for (int i = 0; i < capturedSymbols.Length; i++)
            {
                var symbol = capturedSymbols[i];
                TypeSymbol hiddenType = GetHiddenCaptureParameterType(symbol, suspends);
                var hiddenParameter = new ParameterSymbol(
                    name: $"<>capture{i}_{symbol.Name}",
                    containing: lowered,
                    type: hiddenType,
                    locations: ImmutableArray<Location>.Empty);

                allParameters.Add(hiddenParameter);
                hiddenParameters.Add(hiddenParameter);
            }

            lowered.SetSignature(original.ReturnType, allParameters.ToImmutable(), original.ReturnsByRefReadonly);

            return new CaptureInfo(
                original,
                lowered,
                capturedSymbols,
                hiddenParameters.ToImmutable(),
                ImmutableArray<TypeSymbol>.CastUp(enclosingTypeParameters));
        }

        /// <summary>Type parameters of the method the local function is declared in</summary>
        private static ImmutableArray<TypeParameterSymbol> GetEnclosingMethodTypeParameters(LocalFunctionSymbol localFunction)
        {
            // A local function that declares its own type parameters would collide with the
            // enclosing ones on the method type parameter ordinals, so it is left alone.
            if (!localFunction.TypeParameters.IsDefaultOrEmpty)
                return ImmutableArray<TypeParameterSymbol>.Empty;

            // The member at the end of the chain of local functions and lambdas
            Symbol? containing = localFunction.ContainingSymbol;
            while (containing is MethodSymbol nested && nested.ContainingSymbol is MethodSymbol enclosing)
                containing = enclosing;

            if (containing is not MethodSymbol method || method.TypeParameters.IsDefaultOrEmpty)
                return ImmutableArray<TypeParameterSymbol>.Empty;

            return method.TypeParameters;
        }

        /// <summary>Chooses the transport type for a captured symbol</summary>
        private TypeSymbol GetHiddenCaptureParameterType(Symbol symbol, bool suspends)
        {
            return symbol switch
            {
                // All a suspending function captures is cells and closures, which never change, so a copy is the same
                LocalSymbol local when suspends => local.Type,
                ParameterSymbol parameter when suspends => parameter.Type,
                LocalSymbol local => _compilation.CreateByRefType(local.Type),
                ParameterSymbol parameter when parameter.Type is ByRefTypeSymbol => parameter.Type,
                ParameterSymbol parameter => _compilation.CreateByRefType(parameter.Type),
                _ => throw new NotSupportedException($"Unsupported captured symbol '{symbol.Kind}'.")
            };
        }

        /// <summary>Resolves a capture to the nearest visible local, parameter, or hidden parameter</summary>
        private BoundExpression MakeCurrentCaptureValueExpression(SyntaxNode syntax, Symbol capturedSymbol)
        {
            if (_captureParameterMap.TryGetValue(capturedSymbol, out var parameter))
                return new BoundParameterExpression(syntax, parameter);

            if (_closureSlots.TryGetValue(capturedSymbol, out BoundExpression? slot))
                return slot;

            return capturedSymbol switch
            {
                LocalSymbol local => new BoundLocalExpression(syntax, local),
                ParameterSymbol originalParameter => new BoundParameterExpression(syntax, originalParameter),
                _ => throw new NotSupportedException($"Unsupported captured symbol '{capturedSymbol.Kind}'.")
            };
        }

        /// <summary>Installs hidden parameters as the current values of captured symbols</summary>
        private SavedCaptureParameter[] PushCaptureParameters(SyntaxNode syntax, CaptureInfo info)
        {
            if (info.HiddenParameters.IsDefaultOrEmpty)
                return Array.Empty<SavedCaptureParameter>();

            var saved = new SavedCaptureParameter[info.HiddenParameters.Length];
            for (int i = 0; i < info.HiddenParameters.Length; i++)
            {
                var symbol = info.CapturedSymbols[i];
                bool hadOldValue = _captureParameterMap.TryGetValue(symbol, out var oldValue);
                saved[i] = new SavedCaptureParameter(symbol, hadOldValue, oldValue!);
                _captureParameterMap[symbol] = info.HiddenParameters[i];
            }

            return saved;
        }

        /// <summary>Restores capture mappings after leaving a lowered local function</summary>
        private void PopCaptureParameters(SavedCaptureParameter[] saved)
        {
            for (int i = saved.Length - 1; i >= 0; i--)
            {
                var item = saved[i];
                if (item.HadOldValue)
                    _captureParameterMap[item.Symbol] = item.OldValue;
                else
                    _captureParameterMap.Remove(item.Symbol);
            }
        }

        /// <summary>Finds capture metadata in the nearest enclosing declaration scope</summary>
        private bool TryGetCaptureInfo(LocalFunctionSymbol symbol, out CaptureInfo info)
        {
            for (int i = _localFunctionScopes.Count - 1; i >= 0; i--)
            {
                if (_localFunctionScopes[i].TryGetValue(symbol, out info))
                    return true;
            }

            info = default;
            return false;
        }
    }
}
