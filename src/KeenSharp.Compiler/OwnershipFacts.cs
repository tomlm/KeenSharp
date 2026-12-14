using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace KeenSharp.Compiler;

/// <summary>
/// Which types and variables are owned in milestone 2:
/// <list type="bullet">
///   <item>Types: classes declared in <c>.keen</c> files; <c>.keen</c> structs holding an owned field (or an allocator);
///   and types carrying Patina's <c>[Owned]</c> (directly, or on a base type or interface) that are disposable, such as
///   <c>KeenSharp.Lease&lt;T&gt;</c>, <c>KeenSharp.Pool&lt;T&gt;</c> and <c>KeenSharp.Arena</c>.</item>
///   <item>Owned arrays: a <c>T[]</c> declared in <c>.keen</c> code (a field, parameter, return type or property), and
///   a local holding a <c>new T[n]</c>. They lower to <c>KeenSharp.OwnedArray&lt;T&gt;</c> or <c>OwnerArray&lt;T&gt;</c>.</item>
///   <item>Disposable values the code created: a <c>.keen</c> local or field of an <see cref="System.IDisposable"/> type
///   (a BCL type, <c>IMemoryOwner&lt;T&gt;</c>) holding a value from <c>new</c> or a call. Parameters of such types
///   borrow.</item>
/// </list>
/// </summary>
internal sealed class OwnershipFacts
{
    private readonly HashSet<SyntaxTree> _keenTrees;
    private readonly Compilation _compilation;
    private readonly Dictionary<ITypeSymbol, bool> _cache = new(SymbolEqualityComparer.Default);
    private readonly Dictionary<ISymbol, bool> _fieldCache = new(SymbolEqualityComparer.Default);
    private readonly HashSet<ITypeSymbol> _inProgress = new(SymbolEqualityComparer.Default);

    public OwnershipFacts(IEnumerable<SyntaxTree> keenTrees, Compilation compilation)
    {
        _keenTrees = [.. keenTrees];
        _compilation = compilation;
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

    /// <summary>A struct written in a <c>.keen</c> file that holds an owned field or an allocator: move-only, dropped.</summary>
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

    /// <summary>A <c>.keen</c> type that gets a compiler-written <c>Dispose</c>: an owned class or an owned struct.</summary>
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
    /// An instance field of a <c>.keen</c> type that holds an owned value: an owned type, an owned array, an allocator,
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

        owned = IsOwned(field.Type) || IsOwnedArray(field) || IsAllocatorField(field) || (IsDisposableValueType(field.Type) && IsCreatedInType(field));
        _fieldCache[field.OriginalDefinition] = owned;
        return owned;
    }

    /// <summary>A field declared with <c>using</c> in a class or struct body: an allocator, dropped after the owned fields.</summary>
    public static bool IsAllocatorField(IFieldSymbol field)
        => field.GetAttributes().Any(a => a.AttributeClass?.Name == Desugarer.AllocatorAttributeName + "Attribute");

    /// <summary>The element type an allocator of <paramref name="type"/> serves arrays of, or null: <c>KeenSharp.Pool&lt;E&gt;</c> serves <c>E[]</c>.</summary>
    public static ITypeSymbol? ServedElementType(ITypeSymbol? type)
        => type is INamedTypeSymbol { Name: "Pool", Arity: 1, ContainingNamespace: { Name: "KeenSharp", ContainingNamespace.IsGlobalNamespace: true } } pool
            ? pool.TypeArguments[0]
            : null;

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
    // Owned arrays
    // -----------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Whether <paramref name="symbol"/> (a field, parameter, method or property declared in <c>.keen</c> code) has an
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

    /// <summary>"Move", "Take" or "NewIn" for a desugared marker call, null for any other invocation.</summary>
    public static string? MarkerName(InvocationExpressionSyntax node)
        => node.Expression is MemberAccessExpressionSyntax
        {
            Expression: AliasQualifiedNameSyntax { Alias.Identifier.ValueText: "global", Name.Identifier.ValueText: Desugarer.MarkerTypeName },
            Name: SimpleNameSyntax { Identifier.ValueText: var name and ("Move" or "Take" or "NewIn") },
        } && node.ArgumentList.Arguments.Count == (name == "NewIn" ? 2 : 1)
            ? name
            : null;

    // -----------------------------------------------------------------------------------------------------------------
    // Parameters and methods
    // -----------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Whether passing an argument to <paramref name="parameter"/> hands ownership over: a by-value parameter marked
    /// Patina <c>[Owns]</c>, or an owned parameter declared in a <c>.keen</c> method (the lowering marks it <c>[Owns]</c>).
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
    /// a <c>.keen</c> file. The callee owns it: it is marked <c>[Owns]</c> and dropped when the method returns.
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
    /// Whether <paramref name="method"/> consumes its receiver: Patina's <c>[ConsumesThis]</c> on the method, a method
    /// it overrides, or an interface method it implements (Patina reads the contract the same way).
    /// </summary>
    public static bool IsConsuming(IMethodSymbol? method)
        => method is { IsStatic: false, MethodKind: MethodKind.Ordinary or MethodKind.ExplicitInterfaceImplementation }
            && HasReceiverContract(method, "ConsumesThisAttribute");

    /// <summary>Whether <paramref name="method"/> carries Patina's <c>[ReturnsThis]</c> itself.</summary>
    public static bool DeclaresReturnsThis(IMethodSymbol method) => HasPatinaAttribute(method, "ReturnsThisAttribute");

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
