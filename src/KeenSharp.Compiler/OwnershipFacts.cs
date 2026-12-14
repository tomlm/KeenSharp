using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;

namespace KeenSharp.Compiler;

/// <summary>
/// Which types are owned in milestone 2, phase 1: classes declared in <c>.keen</c> files, and types carrying Patina's
/// <c>[Owned]</c> (directly, or on a base type or interface) that are disposable, such as <c>KeenSharp.Lease&lt;T&gt;</c>,
/// <c>KeenSharp.Pool&lt;T&gt;</c> and <c>KeenSharp.Arena</c>. BCL disposables are not owned: they stay plain C#.
/// </summary>
internal sealed class OwnershipFacts
{
    private readonly HashSet<SyntaxTree> _keenTrees;
    private readonly Dictionary<ITypeSymbol, bool> _cache = new(SymbolEqualityComparer.Default);

    public OwnershipFacts(IEnumerable<SyntaxTree> keenTrees)
    {
        _keenTrees = [.. keenTrees];
    }

    /// <summary>Whether <paramref name="symbol"/> is declared in a <c>.keen</c> file.</summary>
    public bool IsDeclaredInKeen(ISymbol symbol)
        => symbol.DeclaringSyntaxReferences.Any(r => _keenTrees.Contains(r.SyntaxTree));

    /// <summary>
    /// A class written in a <c>.keen</c> file that the compiler makes owned: not static, not a record, not an
    /// exception or attribute.
    /// </summary>
    public bool IsKeenClass(ITypeSymbol? type)
        => type is INamedTypeSymbol { TypeKind: TypeKind.Class, IsStatic: false, IsRecord: false } named
            && IsDeclaredInKeen(named)
            && !DerivesFrom(named, "System.Exception")
            && !DerivesFrom(named, "System.Attribute");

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

        type = type.WithNullableAnnotation(NullableAnnotation.None);
        if (_cache.TryGetValue(type, out var owned))
        {
            return owned;
        }

        owned = IsKeenClass(named) || (HasOwnedAttribute(named) && IsDisposable(named));
        _cache[type] = owned;
        return owned;
    }

    /// <summary>Whether dropping a value of <paramref name="type"/> needs a null check (<c>x?.Dispose()</c>).</summary>
    public static bool IsNullable(ITypeSymbol type)
        => type.IsReferenceType || type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T };

    /// <summary>
    /// Whether passing an argument to <paramref name="parameter"/> hands ownership over: a by-value parameter marked
    /// Patina <c>[Owns]</c>, or one of an owned type declared in a <c>.keen</c> method (the lowering marks it <c>[Owns]</c>).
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
    /// A by-value parameter of an owned type, declared on a method, constructor or local function in a <c>.keen</c>
    /// file. The callee owns it: it is marked <c>[Owns]</c> and dropped when the method returns.
    /// </summary>
    public bool IsOwnedKeenParameter(IParameterSymbol parameter)
        => parameter.RefKind == RefKind.None
            && !parameter.IsParams
            && parameter.ContainingSymbol is IMethodSymbol { MethodKind: MethodKind.Ordinary or MethodKind.Constructor or MethodKind.LocalFunction }
            && IsOwned(parameter.Type)
            && IsDeclaredInKeen(parameter);

    /// <summary>Whether <paramref name="parameter"/> only borrows what is passed by value (no ownership attribute, not generic).</summary>
    public bool OnlyBorrows(IParameterSymbol parameter)
        => parameter.RefKind == RefKind.None
            && !TakesOwnership(parameter)
            && !HasPatinaAttribute(parameter, "OwnsWhenAttribute")
            && !HasPatinaAttribute(parameter, "ReleasesAttribute")
            && parameter.OriginalDefinition.Type is not ITypeParameterSymbol
            && !(parameter.ContainingSymbol is IMethodSymbol method && HasReleasesFor(method, parameter));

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
