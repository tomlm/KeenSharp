using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace KeenSharp.Compiler;

/// <summary>
/// Which types and variables are owned in milestone 2:
/// <list type="bullet">
///   <item>Types: classes declared in <c>.ks</c> files; <c>.ks</c> structs holding an owned field (or an allocator);
///   and types carrying Patina's <c>[Owned]</c> (directly, or on a base type or interface) that are disposable, such as
///   <c>KeenSharp.Lease&lt;T&gt;</c>, <c>KeenSharp.Pool&lt;T&gt;</c> and <c>KeenSharp.Arena</c>.</item>
///   <item>Owned arrays: a <c>T[]</c> declared in <c>.ks</c> code (a field, parameter, return type or property), and
///   a local holding a <c>new T[n]</c>. They lower to <c>KeenSharp.OwnedArray&lt;T&gt;</c> or <c>OwnerArray&lt;T&gt;</c>.</item>
///   <item>Disposable values the code created: a <c>.ks</c> local or field of an <see cref="System.IDisposable"/> type
///   (a BCL type, <c>IMemoryOwner&lt;T&gt;</c>) holding a value from <c>new</c> or a call. Parameters of such types
///   borrow.</item>
///   <item>Arena classes (phase 3): an owned class allocated from an arena somewhere (<c>new(arena) C()</c>) whose drop
///   would do nothing is not lowered as owned at all. The arena frees its objects at once, so no value of the class is
///   dropped, wherever it came from; see <see cref="IsArenaClass"/>.</item>
///   <item>Pooled classes: an owned class allocated from an object pool somewhere (<c>new(pool) C()</c>) stays owned, and
///   its drop returns it to its pool; see <see cref="IsPooledClass"/>.</item>
/// </list>
/// </summary>
internal sealed class OwnershipFacts
{
    private readonly HashSet<SyntaxTree> _keenTrees;
    private readonly Compilation _compilation;
    private readonly Dictionary<ITypeSymbol, bool> _cache = new(SymbolEqualityComparer.Default);
    private readonly Dictionary<ISymbol, bool> _fieldCache = new(SymbolEqualityComparer.Default);
    private readonly HashSet<ITypeSymbol> _inProgress = new(SymbolEqualityComparer.Default);
    private HashSet<INamedTypeSymbol>? _arenaClasses;
    private readonly HashSet<INamedTypeSymbol> _nativeClasses = new(SymbolEqualityComparer.Default);
    private readonly Dictionary<ITypeParameterSymbol, Backings> _typeParameterBackings = new(SymbolEqualityComparer.Default);
    private readonly HashSet<INamedTypeSymbol> _pooledClasses = new(SymbolEqualityComparer.Default);
    private readonly Dictionary<INamedTypeSymbol, string> _notPooledClasses = new(SymbolEqualityComparer.Default);
    private readonly Dictionary<INamedTypeSymbol, string> _notArenaClasses = new(SymbolEqualityComparer.Default);
    private bool _computingArenaClasses;
    private RegionInference? _regions;

    public OwnershipFacts(IEnumerable<SyntaxTree> keenTrees, Compilation compilation)
    {
        _keenTrees = [.. keenTrees];
        _compilation = compilation;
    }

    /// <summary>The inferred <c>[Borrowed]</c>/<c>[StoredIn]</c> facts of <c>.ks</c> parameters (design.md, "Arena objects and their regions").</summary>
    public RegionInference Regions => _regions ??= new RegionInference(_keenTrees, _compilation, this);

    /// <summary>Whether <paramref name="symbol"/> is declared in a <c>.ks</c> file.</summary>
    public bool IsDeclaredInKeen(ISymbol symbol)
        => symbol.DeclaringSyntaxReferences.Any(r => _keenTrees.Contains(r.SyntaxTree));

    /// <summary>
    /// A class written in a <c>.ks</c> file that the compiler makes owned: not static, not a record, not an
    /// exception or attribute.
    /// </summary>
    /// <remarks>An arena class (<see cref="IsArenaClass"/>) is declared as one but isn't lowered as owned.</remarks>
    public bool IsKeenClass(ITypeSymbol? type) => IsKeenClassDeclaration(type) && !IsArenaClass(type);

    /// <summary>A class written in a <c>.ks</c> file that is an owned class in the language (arena classes included).</summary>
    public bool IsKeenClassDeclaration(ITypeSymbol? type)
        => type is INamedTypeSymbol { TypeKind: TypeKind.Class, IsStatic: false, IsRecord: false } named
            && IsDeclaredInKeen(named)
            && !DerivesFrom(named, "System.Exception")
            && !DerivesFrom(named, "System.Attribute");

    /// <summary>A struct written in a <c>.ks</c> file that holds an owned field or an allocator: move-only, dropped.</summary>
    public bool IsKeenOwnedStruct(ITypeSymbol? type)
    {
        if (type is not INamedTypeSymbol { TypeKind: TypeKind.Struct, IsRefLikeType: false, IsRecord: false } named || !IsDeclaredInKeen(named))
        {
            return false;
        }

        type = named.OriginalDefinition;
        if (_cache.TryGetValue(type, out var owned))
        {
            return owned;
        }

        if (!_inProgress.Add(type))
        {
            return false;
        }

        owned = named.OriginalDefinition.GetMembers().OfType<IFieldSymbol>().Any(f => !f.IsStatic && !f.IsConst && !f.IsImplicitlyDeclared && IsOwnedField(f));
        _inProgress.Remove(type);
        _cache[type] = owned;
        return owned;
    }

    /// <summary>A <c>.ks</c> type that gets a compiler-written <c>Dispose</c>: an owned class or an owned struct.</summary>
    public bool IsKeenOwnedType(ITypeSymbol? type) => IsKeenClass(type) || IsKeenOwnedStruct(type);

    /// <summary>Whether values of <paramref name="type"/> are owned: move-only and dropped at scope end.</summary>
    public bool IsOwned(ITypeSymbol? type)
    {
        if (type is null)
        {
            return false;
        }

        if (type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable)
        {
            return IsOwned(nullable.TypeArguments[0]);
        }

        if (type is not INamedTypeSymbol named || named.TypeKind is not (TypeKind.Class or TypeKind.Struct))
        {
            return false;
        }

        return IsKeenClass(named) || IsKeenOwnedStruct(named) || (HasOwnedAttribute(named) && IsDisposable(named));
    }

    /// <summary>Whether <paramref name="type"/> is owned, or is a rank-1 array (an owned array, once lowered).</summary>
    public bool IsOwnedOrArray(ITypeSymbol? type) => type is IArrayTypeSymbol { Rank: 1 } || IsOwned(type);

    /// <summary>Whether a drop of a value of <paramref name="type"/> needs a null check (<c>x?.Dispose()</c>), as lowered.</summary>
    public static bool IsNullable(ITypeSymbol type)
        => type is not IArrayTypeSymbol
            && (type.IsReferenceType || type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T });

    // -----------------------------------------------------------------------------------------------------------------
    // Fields
    // -----------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// An instance field of a <c>.ks</c> type that holds an owned value: an owned type, an owned array, an allocator,
    /// or a disposable value the type's code creates.
    /// </summary>
    public bool IsOwnedField(IFieldSymbol field)
    {
        if (field.IsStatic || field.IsConst || !IsDeclaredInKeen(field))
        {
            return false;
        }

        if (_fieldCache.TryGetValue(field.OriginalDefinition, out var owned))
        {
            return owned;
        }

        owned = IsOwned(field.Type) || IsOwnedArray(field) || (IsDisposableValueType(field.Type) && IsCreatedInType(field));
        _fieldCache[field.OriginalDefinition] = owned;
        return owned;
    }

    /// <summary>A field holding an allocator (an arena or a pool): dropped after the other owned fields, which may have come from it.</summary>
    public static bool IsAllocatorField(IFieldSymbol field) => Allocators.IsAllocatorType(field.Type);

    /// <summary>Whether some assignment in the field's type (or its initializer) stores a created value in it.</summary>
    private bool IsCreatedInType(IFieldSymbol field)
    {
        foreach (var reference in field.DeclaringSyntaxReferences)
        {
            if (reference.GetSyntax() is VariableDeclaratorSyntax { Initializer.Value: { } initializer } && IsCreation(initializer))
            {
                return true;
            }
        }

        foreach (var typeReference in field.ContainingType.DeclaringSyntaxReferences)
        {
            if (!_keenTrees.Contains(typeReference.SyntaxTree))
            {
                continue;
            }

            var model = _compilation.GetSemanticModel(typeReference.SyntaxTree);
            foreach (var assignment in typeReference.GetSyntax().DescendantNodes().OfType<AssignmentExpressionSyntax>())
            {
                if (assignment.IsKind(SyntaxKind.SimpleAssignmentExpression)
                    && IsCreation(assignment.Right)
                    && SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(assignment.Left).Symbol?.OriginalDefinition, field.OriginalDefinition))
                {
                    return true;
                }
            }
        }

        return false;
    }

    // -----------------------------------------------------------------------------------------------------------------
    // Arena classes (phase 3)
    // -----------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Whether <paramref name="type"/> is an arena class: an owned <c>.ks</c> class that some <c>new(arena) C(...)</c> in
    /// the compilation allocates from an arena, or that such a class owns through a field, and whose drop does nothing (it
    /// owns no resources, only other arena classes). The decision is per type: no value of an arena class is dropped,
    /// wherever it was allocated. Values from an arena are freed by the arena; a value from plain <c>new</c> is a GC
    /// object whose drop would have done nothing anyway. The class is lowered without <c>[Owned]</c>, <c>IDisposable</c>
    /// or drops, with what an arena needs to reuse its objects (<c>IArenaObject&lt;C&gt;</c>, <c>__KeenInit</c>,
    /// <c>__KeenNew</c>).
    /// </summary>
    public bool IsArenaClass(ITypeSymbol? type)
    {
        if (_computingArenaClasses || type is not INamedTypeSymbol { TypeKind: TypeKind.Class } named)
        {
            return false;
        }

        _arenaClasses ??= ComputeArenaClasses();
        return _arenaClasses.Contains(named.OriginalDefinition);
    }

    /// <summary>
    /// Whether <paramref name="type"/> is a native arena class: an arena class allocated from a <c>NativeArena</c>. It is
    /// lowered to an unmanaged struct in native memory, handled through <c>C*</c> pointers.
    /// </summary>
    public bool IsNativeClass(ITypeSymbol? type)
    {
        if (!IsArenaClass(type))
        {
            return false;
        }

        return _nativeClasses.Contains(((INamedTypeSymbol)type!).OriginalDefinition);
    }

    /// <summary>Whether the compilation has any native arena class (the lowered files then need unsafe code).</summary>
    public bool HasNativeClasses
    {
        get
        {
            _arenaClasses ??= ComputeArenaClasses();
            return _nativeClasses.Count > 0;
        }
    }

    /// <summary>
    /// Whether <paramref name="type"/> is a pooled class: an owned <c>.ks</c> class that some <c>new(pool) C(...)</c>
    /// allocates from an object pool (<c>InstancePool&lt;C&gt;</c>). It stays owned and move-checked; it gets what a pool
    /// needs to hand its objects out again (<c>IPoolObject&lt;C&gt;</c>, <c>__KeenInit</c>, <c>__KeenNew</c>), and its drop
    /// runs its cleanup and then returns it to the pool it came from (a heap object has none).
    /// </summary>
    public bool IsPooledClass(ITypeSymbol? type)
    {
        if (_computingArenaClasses || type is not INamedTypeSymbol { TypeKind: TypeKind.Class } named)
        {
            return false;
        }

        _arenaClasses ??= ComputeArenaClasses();
        return _pooledClasses.Contains(named.OriginalDefinition);
    }

    /// <summary>Why objects of <paramref name="type"/> can't come from an object pool, or null.</summary>
    public string? WhyNotPooledClass(ITypeSymbol? type)
    {
        if (type is not INamedTypeSymbol named)
        {
            return null;
        }

        _arenaClasses ??= ComputeArenaClasses();
        return _notPooledClasses.TryGetValue(named.OriginalDefinition, out var reason) ? reason : null;
    }

    /// <summary>
    /// What an arena of <paramref name="type"/> serves objects as. A concrete arena says itself; an arena type parameter
    /// (<c>ref TArena a</c>) gets whatever its callers give it, solved over the calls in the compilation.
    /// </summary>
    public Backings BackingOf(ITypeSymbol? type)
    {
        if (type is not ITypeParameterSymbol parameter)
        {
            return Allocators.BackingOf(type);
        }

        if (!_computingArenaClasses)
        {
            _arenaClasses ??= ComputeArenaClasses();
        }

        return _typeParameterBackings.TryGetValue(parameter.OriginalDefinition, out var backings) ? backings : Backings.None;
    }

    /// <summary>
    /// Why an owned class allocated from an arena can't be an arena class (its drop does something, or its objects can't
    /// be reused), or null when it is one or nothing allocates it from an arena.
    /// </summary>
    public string? WhyNotArenaClass(ITypeSymbol? type)
    {
        if (type is not INamedTypeSymbol named)
        {
            return null;
        }

        _arenaClasses ??= ComputeArenaClasses();
        return _notArenaClasses.TryGetValue(named.OriginalDefinition, out var reason) ? reason : null;
    }

    private HashSet<INamedTypeSymbol> ComputeArenaClasses()
    {
        _computingArenaClasses = true;
        try
        {
            var keenClasses = new List<INamedTypeSymbol>();
            var sites = new List<(INamedTypeSymbol Type, ITypeSymbol? Allocator)>();
            var typeArguments = new List<(ITypeParameterSymbol Parameter, ITypeSymbol Argument)>();
            foreach (var tree in _keenTrees)
            {
                var model = _compilation.GetSemanticModel(tree);
                foreach (var node in tree.GetRoot().DescendantNodes())
                {
                    if (node is ClassDeclarationSyntax declaration && model.GetDeclaredSymbol(declaration) is { } declared && IsKeenClassDeclaration(declared))
                    {
                        keenClasses.Add(declared);
                    }
                    else if (node is BaseObjectCreationExpressionSyntax creation
                        && Allocators.NewObjectInMarker(creation) is { } marker
                        && model.GetTypeInfo(creation).Type is INamedTypeSymbol created
                        && IsKeenClassDeclaration(created))
                    {
                        sites.Add((created.OriginalDefinition, model.GetTypeInfo(Allocators.AllocatorOf(marker)).Type));
                    }
                    else if (node is InvocationExpressionSyntax call
                        && model.GetSymbolInfo(call).Symbol is IMethodSymbol { IsGenericMethod: true } callee
                        && IsDeclaredInKeen(callee.OriginalDefinition))
                    {
                        var original = (callee.ReducedFrom ?? callee).OriginalDefinition;
                        var arguments = (callee.ReducedFrom is null ? callee : callee.GetConstructedReducedFrom() ?? callee).TypeArguments;
                        for (var k = 0; k < original.TypeParameters.Length && k < arguments.Length; k++)
                        {
                            typeArguments.Add((original.TypeParameters[k], arguments[k]));
                        }
                    }
                }
            }

            // What each arena type parameter is given: the arenas its callers pass, through callers that pass theirs on.
            for (var changed = true; changed;)
            {
                changed = false;
                foreach (var (parameter, argument) in typeArguments)
                {
                    var given = BackingOf(argument);
                    var known = _typeParameterBackings.TryGetValue(parameter, out var b) ? b : Backings.None;
                    if ((known | given) != known)
                    {
                        _typeParameterBackings[parameter] = known | given;
                        changed = true;
                    }
                }
            }

            // Which backing each class is allocated with, and which classes come from object pools.
            var allocated = new Dictionary<INamedTypeSymbol, Backings>(SymbolEqualityComparer.Default);
            var pooled = new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);
            foreach (var (type, allocator) in sites)
            {
                switch (Allocators.KindOf(allocator))
                {
                    case AllocatorKind.Arena:
                        allocated[type] = (allocated.TryGetValue(type, out var known) ? known : Backings.None) | BackingOf(allocator);
                        break;
                    case AllocatorKind.InstancePool:
                        pooled.Add(type);
                        break;
                }
            }

            foreach (var type in pooled)
            {
                var reason = allocated.ContainsKey(type)
                    ? $"'{type.Name}' is also allocated from an arena, and a class is either pooled (owned, returned when dropped) or an arena class (freed with its arena)"
                    : ReuseIneligibility(type, keenClasses);
                if (reason is null)
                {
                    _pooledClasses.Add(type);
                }
                else
                {
                    _notPooledClasses[type] = reason;
                }
            }

            // Each candidate with every class it owns through a field: all of them must be arena classes, or none is.
            var result = new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);
            foreach (var (candidate, backings) in allocated)
            {
                if (backings == (Backings.Managed | Backings.Native))
                {
                    _notArenaClasses[candidate] = $"'{candidate.Name}' is allocated from both an Arena and a NativeArena, and a class has one representation: an object or a native struct";
                    continue;
                }

                if (pooled.Contains(candidate))
                {
                    _notArenaClasses[candidate] = $"'{candidate.Name}' is also allocated from an InstancePool, and a class is either pooled (owned, returned when dropped) or an arena class (freed with its arena)";
                    continue;
                }

                var closure = new List<INamedTypeSymbol>();
                var seen = new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default) { candidate };
                var queue = new Queue<INamedTypeSymbol>([candidate]);
                string? reason = null;
                while (queue.Count > 0 && reason is null)
                {
                    var type = queue.Dequeue();
                    closure.Add(type);
                    reason = ArenaIneligibility(type, keenClasses, backings == Backings.Native, out var owned);
                    if (reason is not null && !SymbolEqualityComparer.Default.Equals(type, candidate))
                    {
                        reason = $"it owns a '{type.Name}', and {reason}";
                    }

                    foreach (var next in owned.Where(seen.Add))
                    {
                        queue.Enqueue(next);
                    }
                }

                if (reason is null)
                {
                    result.UnionWith(closure);
                    if (backings == Backings.Native)
                    {
                        _nativeClasses.UnionWith(closure);
                    }
                }
                else
                {
                    _notArenaClasses[candidate] = reason;
                }
            }

            foreach (var type in result)
            {
                _notArenaClasses.Remove(type);
            }

            // A class can't be an object for one arena and a native struct for another.
            foreach (var type in _nativeClasses.Where(t => allocated.TryGetValue(t, out var b) && b == Backings.Managed).ToList())
            {
                _notArenaClasses[type] = $"'{type.Name}' is owned by a class allocated from a NativeArena, so it is a native struct, but it is also allocated from an Arena";
                result.Remove(type);
                _nativeClasses.Remove(type);
            }

            return result;
        }
        finally
        {
            _computingArenaClasses = false;
            _cache.Clear();
            _fieldCache.Clear();
        }
    }

    /// <summary>
    /// Why objects of <paramref name="type"/> can't be handed out again by an arena or a pool (a constructor run on a
    /// recycled object must be able to reset everything), or null when they can.
    /// </summary>
    private static string? ReuseIneligibility(INamedTypeSymbol type, List<INamedTypeSymbol> keenClasses)
    {
        if (type.IsAbstract)
        {
            return $"'{type.Name}' is abstract";
        }

        if (type.BaseType is { SpecialType: not SpecialType.System_Object } baseType)
        {
            return $"'{type.Name}' derives from '{baseType.Name}'";
        }

        if (keenClasses.FirstOrDefault(k => SymbolEqualityComparer.Default.Equals(k.BaseType?.OriginalDefinition, type)) is { } derived)
        {
            return $"'{derived.Name}' derives from '{type.Name}'";
        }

        if (type.DeclaringSyntaxReferences.Any(r => r.GetSyntax() is TypeDeclarationSyntax { ParameterList: not null }))
        {
            return $"'{type.Name}' has a primary constructor";
        }

        foreach (var member in type.GetMembers())
        {
            switch (member)
            {
                case IEventSymbol { IsStatic: false } e when type.GetMembers().OfType<IFieldSymbol>().Any(f => SymbolEqualityComparer.Default.Equals(f.AssociatedSymbol, e)):
                    return $"'{type.Name}' has the event '{e.Name}', whose handlers a reused object would keep";
                case IPropertySymbol { IsStatic: false } p when type.GetMembers().OfType<IFieldSymbol>().Any(f => SymbolEqualityComparer.Default.Equals(f.AssociatedSymbol, p))
                    && (p.SetMethod is null || p.SetMethod.IsInitOnly):
                    return $"'{type.Name}' has the get-only auto-property '{p.Name}', which a reused object couldn't reset";
            }
        }

        return null;
    }

    /// <summary>
    /// Why objects of <paramref name="type"/> can't come from an arena, or null when they can. <paramref name="owned"/> gets
    /// the <c>.ks</c> classes its fields own, which must be arena classes too.
    /// </summary>
    private string? ArenaIneligibility(INamedTypeSymbol type, List<INamedTypeSymbol> keenClasses, bool native, out List<INamedTypeSymbol> owned)
    {
        owned = [];
        if (native && type.IsGenericType)
        {
            return $"'{type.Name}' is generic, and a native class can't be (yet)";
        }

        if (ReuseIneligibility(type, keenClasses) is { } notReusable)
        {
            return notReusable;
        }

        if (type.GetMembers("Dispose").OfType<IMethodSymbol>().Any(m => !m.IsStatic && m.Parameters.Length == 0))
        {
            return $"'{type.Name}' has a Dispose method, which an arena would never call";
        }

        foreach (var member in type.GetMembers())
        {
            switch (member)
            {
                case IFieldSymbol { IsStatic: false, IsConst: false } field:
                    var fieldType = field.Type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable
                        ? nullable.TypeArguments[0]
                        : field.Type;
                    var name = field.AssociatedSymbol?.Name ?? field.Name;
                    if (IsAllocatorField(field))
                    {
                        return $"'{type.Name}' owns the allocator '{name}'";
                    }

                    if (IsKeenClassDeclaration(fieldType))
                    {
                        owned.Add(((INamedTypeSymbol)fieldType).OriginalDefinition);
                    }
                    else if (native && !field.Type.IsUnmanagedType)
                    {
                        return $"'{type.Name}' has the field '{name}' of a managed type ('{field.Type.ToDisplayString()}'), which native memory can't hold";
                    }
                    else if (field.Type is IArrayTypeSymbol && IsOwnedArray(field.AssociatedSymbol ?? field))
                    {
                        return $"'{type.Name}' owns the array '{name}'";
                    }
                    else if (IsOwned(fieldType) || (IsDisposableValueType(field.Type) && IsCreatedInType(field)))
                    {
                        return $"'{type.Name}' owns '{name}', whose drop an arena would never run";
                    }

                    break;
            }
        }

        return null;
    }

    // -----------------------------------------------------------------------------------------------------------------
    // Owned arrays
    // -----------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Whether <paramref name="symbol"/> (a field, parameter, method or property declared in <c>.ks</c> code) has an
    /// owned array type: a rank-1 <c>T[]</c> written in the declaration. Not owned arrays: <c>params</c> parameters,
    /// <c>Main</c>'s arguments, static fields, and a field initialized with a GC array (<c>{ 1, 2 }</c>).
    /// Locals are decided by <see cref="IsOwnedArrayLocal"/>.
    /// </summary>
    public bool IsOwnedArray(ISymbol? symbol)
    {
        switch (symbol)
        {
            case IFieldSymbol field:
                if (field.IsStatic || field.IsConst || field.Type is not IArrayTypeSymbol { Rank: 1 } || !IsDeclaredInKeen(field))
                {
                    return false;
                }

                return !field.DeclaringSyntaxReferences.Any(r => r.GetSyntax() is VariableDeclaratorSyntax { Initializer.Value: { } value } && !IsOwnedArrayValue(value, null));
            case IParameterSymbol parameter:
                return parameter.Type is IArrayTypeSymbol { Rank: 1 }
                    && !parameter.IsParams
                    && parameter.ContainingSymbol is IMethodSymbol { MethodKind: not (MethodKind.AnonymousFunction or MethodKind.LambdaMethod) } declaring
                    && !(declaring.IsStatic && declaring.Name == "Main")
                    && IsDeclaredInKeen(parameter);
            case IMethodSymbol method:
                return method.ReturnType is IArrayTypeSymbol { Rank: 1 } && method.MethodKind is MethodKind.Ordinary or MethodKind.LocalFunction && IsDeclaredInKeen(method);
            case IPropertySymbol property:
                return property.Type is IArrayTypeSymbol { Rank: 1 } && IsDeclaredInKeen(property);
            case ILocalSymbol local:
                return local.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is VariableDeclaratorSyntax declarator
                    && _keenTrees.Contains(declarator.SyntaxTree)
                    && IsOwnedArrayLocal(declarator, _compilation.GetSemanticModel(declarator.SyntaxTree));
            default:
                return false;
        }
    }

    /// <summary>
    /// Whether a local declared by <paramref name="declarator"/> is an owned array: <c>T[] a;</c>, <c>T[] a = new T[n];</c> or
    /// <c>var a = new T[n];</c> (or a call returning an owned array, or a move of one). <c>var parts = s.Split(',');</c>
    /// and <c>int[] a = { 1, 2 };</c> are GC arrays.
    /// </summary>
    public bool IsOwnedArrayLocal(VariableDeclaratorSyntax declarator, SemanticModel model)
    {
        if (declarator.Parent is not VariableDeclarationSyntax declaration || declaration.Parent is not LocalDeclarationStatementSyntax { IsConst: false })
        {
            return false;
        }

        var type = declaration.Type is RefTypeSyntax refType ? refType.Type : declaration.Type;
        if (type is ArrayTypeSyntax { RankSpecifiers.Count: > 0 } array && array.RankSpecifiers[0].Rank == 1)
        {
            return declarator.Initializer is null || IsOwnedArrayValue(declarator.Initializer.Value, model);
        }

        return type.IsVar && declarator.Initializer is { } initializer && IsOwnedArrayValue(initializer.Value, model);
    }

    /// <summary>
    /// Whether <paramref name="expression"/> makes or hands over an owned array: <c>new T[n]</c>, <c>new(x) T[n]</c>, a
    /// call returning an owned array, or a <c>move</c>/<c>take</c> of one.
    /// </summary>
    public bool IsOwnedArrayValue(ExpressionSyntax expression, SemanticModel? model)
    {
        expression = Strip(expression);
        switch (expression)
        {
            case ArrayCreationExpressionSyntax { Initializer: null } creation:
                return creation.Type.RankSpecifiers.Count > 0 && creation.Type.RankSpecifiers[0].Sizes.Count == 1
                    && creation.Type.RankSpecifiers[0].Sizes[0] is not OmittedArraySizeExpressionSyntax;
            case ConditionalExpressionSyntax conditional:
                return IsOwnedArrayValue(conditional.WhenTrue, model) && IsOwnedArrayValue(conditional.WhenFalse, model);
            case InvocationExpressionSyntax invocation:
                if (MarkerName(invocation) is { } marker)
                {
                    if (marker == "NewIn")
                    {
                        return true;
                    }

                    model ??= _compilation.GetSemanticModel(invocation.SyntaxTree);
                    var operand = invocation.ArgumentList.Arguments[0].Expression;
                    return IsOwnedArrayLocation(operand, model);
                }

                model ??= _compilation.GetSemanticModel(invocation.SyntaxTree);
                return model.GetSymbolInfo(invocation).Symbol is IMethodSymbol method && IsOwnedArray(method.OriginalDefinition);
            default:
                return false;
        }
    }

    /// <summary>
    /// Whether <paramref name="expression"/> names a location holding an owned array: an owned-array variable, field or
    /// property, or an element of an owned array of arrays.
    /// </summary>
    public bool IsOwnedArrayLocation(ExpressionSyntax expression, SemanticModel model)
    {
        expression = Strip(expression);
        if (expression is ElementAccessExpressionSyntax element)
        {
            return model.GetTypeInfo(element).Type is IArrayTypeSymbol { Rank: 1 } && IsOwnedArrayLocation(element.Expression, model);
        }

        if (expression is InvocationExpressionSyntax call)
        {
            return model.GetSymbolInfo(call).Symbol is IMethodSymbol method && IsOwnedArray(method.OriginalDefinition);
        }

        var symbol = model.GetSymbolInfo(expression).Symbol;
        return symbol is not null && IsOwnedArray(symbol is ILocalSymbol ? symbol : symbol.OriginalDefinition);
    }

    // -----------------------------------------------------------------------------------------------------------------
    // Disposable values the code created
    // -----------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// A type that isn't owned by declaration but whose values are owned when the code creates them: it implements
    /// <see cref="System.IDisposable"/> (or is it), and isn't a task (disposing a running task throws).
    /// </summary>
    public bool IsDisposableValueType(ITypeSymbol? type)
    {
        if (type is null || type is IArrayTypeSymbol || IsOwned(type) || type.IsRefLikeType || type is ITypeParameterSymbol)
        {
            return false;
        }

        if (type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable)
        {
            return IsDisposableValueType(nullable.TypeArguments[0]);
        }

        if (type.SpecialType == SpecialType.System_IDisposable)
        {
            return true;
        }

        if (!type.AllInterfaces.Any(i => i.SpecialType == SpecialType.System_IDisposable))
        {
            return false;
        }

        for (var current = type as INamedTypeSymbol; current is not null; current = current.BaseType)
        {
            if (current.Name is "Task" && current.ContainingNamespace?.ToDisplayString() == "System.Threading.Tasks")
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Whether <paramref name="expression"/> creates a value its holder owns: <c>new</c>, a call (other than a property
    /// read), or a <c>move</c>/<c>take</c>. A variable, field or property read only borrows.
    /// </summary>
    public static bool IsCreation(ExpressionSyntax expression)
    {
        expression = Strip(expression);
        return expression switch
        {
            BaseObjectCreationExpressionSyntax => true,
            ArrayCreationExpressionSyntax => true,
            InvocationExpressionSyntax => true,
            ConditionalExpressionSyntax conditional => IsCreation(conditional.WhenTrue) && IsCreation(conditional.WhenFalse),
            _ => false,
        };
    }

    /// <summary>Strips parentheses, casts, <c>!</c> and <c>await</c>.</summary>
    public static ExpressionSyntax Strip(ExpressionSyntax expression)
    {
        while (true)
        {
            switch (expression)
            {
                case ParenthesizedExpressionSyntax parenthesized:
                    expression = parenthesized.Expression;
                    break;
                case CastExpressionSyntax cast:
                    expression = cast.Expression;
                    break;
                case PostfixUnaryExpressionSyntax postfix when postfix.IsKind(SyntaxKind.SuppressNullableWarningExpression):
                    expression = postfix.Operand;
                    break;
                case AwaitExpressionSyntax awaited:
                    expression = awaited.Expression;
                    break;
                default:
                    return expression;
            }
        }
    }

    /// <summary>"Move", "Take", "NewIn" or "NewObjectIn" for a desugared marker call, null for any other invocation.</summary>
    public static string? MarkerName(InvocationExpressionSyntax node)
        => node.Expression is MemberAccessExpressionSyntax
        {
            Expression: AliasQualifiedNameSyntax { Alias.Identifier.ValueText: "global", Name.Identifier.ValueText: Desugarer.MarkerTypeName },
            Name: SimpleNameSyntax { Identifier.ValueText: var name and ("Move" or "Take" or "NewIn" or "NewObjectIn") },
        } && node.ArgumentList.Arguments.Count == (name is "NewIn" or "NewObjectIn" ? 2 : 1)
            ? name
            : null;

    // -----------------------------------------------------------------------------------------------------------------
    // Parameters and methods
    // -----------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Whether passing an argument to <paramref name="parameter"/> hands ownership over: a by-value parameter marked
    /// Patina <c>[Owns]</c>, or an owned parameter declared in a <c>.ks</c> method (the lowering marks it <c>[Owns]</c>).
    /// </summary>
    public bool TakesOwnership(IParameterSymbol parameter)
    {
        if (parameter.RefKind != RefKind.None)
        {
            return false;
        }

        return HasPatinaAttribute(parameter, "OwnsAttribute") || IsOwnedKeenParameter(parameter);
    }

    /// <summary>
    /// A by-value parameter of an owned type or an owned array, declared on a method, constructor or local function in
    /// a <c>.ks</c> file. The callee owns it: it is marked <c>[Owns]</c> and dropped when the method returns.
    /// </summary>
    public bool IsOwnedKeenParameter(IParameterSymbol parameter)
        => parameter.RefKind == RefKind.None
            && !parameter.IsParams
            && parameter.ContainingSymbol is IMethodSymbol { MethodKind: MethodKind.Ordinary or MethodKind.Constructor or MethodKind.LocalFunction }
            && (IsOwned(parameter.Type) || IsOwnedArray(parameter))
            && IsDeclaredInKeen(parameter);

    /// <summary>Whether <paramref name="parameter"/> only borrows what is passed by value (no ownership attribute, not generic).</summary>
    public bool OnlyBorrows(IParameterSymbol parameter)
        => parameter.RefKind == RefKind.None
            && !TakesOwnership(parameter)
            && !HasPatinaAttribute(parameter, "OwnsWhenAttribute")
            && !HasPatinaAttribute(parameter, "ReleasesAttribute")
            && parameter.OriginalDefinition.Type is not ITypeParameterSymbol
            && !(parameter.ContainingSymbol is IMethodSymbol method && HasReleasesFor(method, parameter));

    /// <summary>
    /// Whether <paramref name="method"/> consumes its receiver: Patina's <c>[Consuming]</c> on the method, a method
    /// it overrides, or an interface method it implements (Patina reads the contract the same way).
    /// </summary>
    public static bool IsConsuming(IMethodSymbol? method)
        => method is { IsStatic: false, MethodKind: MethodKind.Ordinary or MethodKind.ExplicitInterfaceImplementation }
            && HasReceiverContract(method, "ConsumingAttribute");

    /// <summary>Whether <paramref name="method"/> carries Patina's <c>[return: This]</c> itself (on its return value).</summary>
    public static bool DeclaresReturnsThis(IMethodSymbol method)
        => method.GetReturnTypeAttributes().Any(a => IsPatina(a.AttributeClass, "ThisAttribute"));

    private static bool HasReceiverContract(IMethodSymbol method, string attribute)
    {
        for (var current = method; current is not null; current = current.OverriddenMethod)
        {
            if (HasPatinaAttribute(current, attribute))
            {
                return true;
            }
        }

        var type = method.ContainingType;
        foreach (var implemented in type.AllInterfaces.SelectMany(i => i.GetMembers().OfType<IMethodSymbol>()))
        {
            if (SymbolEqualityComparer.Default.Equals(type.FindImplementationForInterfaceMember(implemented), method)
                && HasPatinaAttribute(implemented, attribute))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasReleasesFor(IMethodSymbol method, IParameterSymbol parameter)
        => method.GetAttributes().Any(a => IsPatina(a.AttributeClass, "ReleasesAttribute")
            && a.ConstructorArguments.Any(c => c.Value is string name && name == parameter.Name));

    private static bool HasOwnedAttribute(INamedTypeSymbol type)
    {
        for (var current = type; current is not null; current = current.BaseType)
        {
            if (current.GetAttributes().Any(a => IsPatina(a.AttributeClass, "OwnedAttribute")))
            {
                return true;
            }
        }

        return type.AllInterfaces.Any(i => i.GetAttributes().Any(a => IsPatina(a.AttributeClass, "OwnedAttribute")));
    }

    private static bool IsDisposable(INamedTypeSymbol type)
        => type.AllInterfaces.Any(i => i.SpecialType == SpecialType.System_IDisposable);

    private static bool HasPatinaAttribute(ISymbol symbol, string name)
        => symbol.GetAttributes().Any(a => IsPatina(a.AttributeClass, name));

    private static bool IsPatina(INamedTypeSymbol? attribute, string name)
        => attribute is { } a && a.Name == name && a.ContainingNamespace is { Name: "Patina", ContainingNamespace.IsGlobalNamespace: true };

    private static bool DerivesFrom(INamedTypeSymbol type, string fullName)
    {
        for (var current = type.BaseType; current is not null; current = current.BaseType)
        {
            if (current.ToDisplayString() == fullName)
            {
                return true;
            }
        }

        return false;
    }
}
