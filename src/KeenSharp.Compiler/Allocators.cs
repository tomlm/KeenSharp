using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace KeenSharp.Compiler;

/// <summary>Where an allocator that serves objects (<c>new C(...)</c> of an owned class) comes from at a site.</summary>
internal enum ObjectAllocatorKind
{
    /// <summary>A block allocator: <c>using new Arena();</c> (or a named one) earlier in an enclosing block.</summary>
    Block,

    /// <summary>The caller's allocator, in a method declared <c>uses allocator</c>: its hidden <c>ref</c> parameter.</summary>
    Caller,

    /// <summary>A class allocator: <c>using new Arena();</c> in the type's body, from an instance member.</summary>
    Class,
}

/// <summary>Which backings an allocator serving objects has: managed objects (<c>Arena</c>), native structs (<c>NativeArena</c>), or both.</summary>
[System.Flags]
internal enum Backings
{
    None = 0,

    /// <summary>Reusable GC objects: <c>KeenSharp.Arena</c> (any <c>KeenSharp.IObjectAllocator</c>).</summary>
    Managed = 1,

    /// <summary>Native memory: <c>KeenSharp.Native.NativeArena</c>, which serves an owned class as a struct behind a pointer.</summary>
    Native = 2,
}

/// <summary>An allocator serving objects at a site: its kind, the name to pass by <c>ref</c>, and its type (null for <see cref="ObjectAllocatorKind.Caller"/>).</summary>
internal sealed record ObjectAllocator(ObjectAllocatorKind Kind, string Name, ITypeSymbol? Type)
{
    /// <summary>The expression that names it in the lowered code: <c>__keenAlloc0</c>, <c>__keenAlloc</c> or <c>this.scratch</c>.</summary>
    public string Expression => Kind == ObjectAllocatorKind.Class ? "this." + Allocators.Escape(Name) : Allocators.Escape(Name);

    /// <summary>The allocator's type as the lowered code spells it: the hidden type parameter, or the declared type.</summary>
    public string TypeText => Type is null ? Allocators.HiddenTypeParameter : Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
}

/// <summary>
/// Which allocators serve what, and where <c>new</c> finds one (milestone 2, rule 8 and phase 3). Shared by
/// <see cref="OwnershipFacts"/> (which classes are allocated from an arena anywhere) and the lowering.
/// </summary>
internal static class Allocators
{
    /// <summary>The hidden allocator parameter of a <c>uses allocator</c> method.</summary>
    public const string HiddenParameter = "__keenAlloc";

    /// <summary>The type parameter the hidden allocator parameter has.</summary>
    public const string HiddenTypeParameter = "__TKeenAlloc";

    /// <summary>The interface an allocator serving objects implements, and that constrains <see cref="HiddenTypeParameter"/>.</summary>
    public const string ObjectAllocatorInterface = "global::KeenSharp.IObjectAllocator";

    /// <summary>The interface a native allocator implements, and that constrains <see cref="HiddenTypeParameter"/> for native classes.</summary>
    public const string NativeAllocatorInterface = "global::KeenSharp.Native.IAllocator";

    /// <summary>The element type an allocator of <paramref name="type"/> serves arrays of, or null: <c>KeenSharp.Pool&lt;E&gt;</c> serves <c>E[]</c>.</summary>
    public static ITypeSymbol? ServedElementType(ITypeSymbol? type)
        => type is INamedTypeSymbol { Name: "Pool", Arity: 1, ContainingNamespace: { Name: "KeenSharp", ContainingNamespace.IsGlobalNamespace: true } } pool
            ? pool.TypeArguments[0]
            : null;

    /// <summary>
    /// Whether <paramref name="type"/> serves objects of owned classes: it implements <c>KeenSharp.IObjectAllocator</c>,
    /// as the managed <c>Arena</c> does, or it is KeenSharp.Native's <c>NativeArena</c>.
    /// </summary>
    public static bool ServesObjects(ITypeSymbol? type) => BackingOf(type) != Backings.None;

    /// <summary>What an allocator of <paramref name="type"/> serves objects as: managed objects, native structs, or nothing.</summary>
    public static Backings BackingOf(ITypeSymbol? type)
    {
        if (type is null)
        {
            return Backings.None;
        }

        if (type is INamedTypeSymbol { Name: "NativeArena", Arity: 0, ContainingNamespace: { Name: "Native", ContainingNamespace: { Name: "KeenSharp", ContainingNamespace.IsGlobalNamespace: true } } })
        {
            return Backings.Native;
        }

        return IsObjectAllocatorInterface(type) || type.AllInterfaces.Any(IsObjectAllocatorInterface) ? Backings.Managed : Backings.None;
    }

    private static bool IsObjectAllocatorInterface(ITypeSymbol type)
        => type is INamedTypeSymbol { Name: "IObjectAllocator", Arity: 0, ContainingNamespace: { Name: "KeenSharp", ContainingNamespace.IsGlobalNamespace: true } };

    /// <summary>Whether <paramref name="type"/> is an allocator for <c>new</c>: it serves arrays or objects.</summary>
    public static bool IsAllocatorType(ITypeSymbol? type) => ServedElementType(type) is not null || ServesObjects(type);

    /// <summary>Whether <paramref name="method"/> was declared <c>uses allocator</c>.</summary>
    public static bool UsesAllocator(IMethodSymbol? method)
    {
        method = method?.ReducedFrom ?? method;
        return method is not null && method.OriginalDefinition.GetAttributes().Any(a => a.AttributeClass?.Name == Desugarer.UsesAllocatorAttributeName + "Attribute");
    }

    /// <summary>Whether <paramref name="name"/> is the name of an unnamed allocator (<c>__keenAlloc0</c>).</summary>
    public static bool IsUnnamed(string name) => name.StartsWith(Desugarer.UnnamedAllocatorPrefix, System.StringComparison.Ordinal);

    /// <summary>
    /// A block allocator: a <c>using</c> local that an unnamed <c>using new A(...);</c> desugared to, or a named
    /// <c>using A name = ...;</c> of an allocator type. The compiler drops it (rule 3) instead of C#'s <c>using</c>.
    /// </summary>
    public static bool IsAllocatorDeclaration(LocalDeclarationStatementSyntax declaration, SemanticModel model)
        => !declaration.UsingKeyword.IsKind(SyntaxKind.None)
            && declaration.AwaitKeyword.IsKind(SyntaxKind.None)
            && (declaration.Declaration.Variables.All(v => IsUnnamed(v.Identifier.ValueText))
                || IsAllocatorType(model.GetTypeInfo(declaration.Declaration.Type).Type));

    /// <summary>
    /// The allocator serving objects at <paramref name="site"/> (rule 8's order, after an explicit <c>new(x)</c>): the
    /// innermost block allocator declared before it, then the caller's allocator in a <c>uses allocator</c> method, then
    /// the type's allocators (in an instance member). Null when none does.
    /// </summary>
    public static ObjectAllocator? ResolveObjectAllocator(SyntaxNode site, SemanticModel model)
    {
        // Block allocators: out to the enclosing method or local function (a lambda can capture its enclosing method's).
        for (SyntaxNode child = site, parent = site.Parent!; parent is not null; child = parent, parent = parent.Parent!)
        {
            if (parent is BaseMethodDeclarationSyntax or AccessorDeclarationSyntax or BaseTypeDeclarationSyntax or FieldDeclarationSyntax or PropertyDeclarationSyntax
                or LocalFunctionStatementSyntax)
            {
                break;
            }

            IReadOnlyList<StatementSyntax>? statements = parent switch
            {
                BlockSyntax block => block.Statements,
                SwitchSectionSyntax section => section.Statements,
                CompilationUnitSyntax unit => [.. unit.Members.OfType<GlobalStatementSyntax>().Select(g => g.Statement)],
                _ => null,
            };
            var statement = child is GlobalStatementSyntax global ? global.Statement : child as StatementSyntax;
            if (statements is null || statement is null)
            {
                continue;
            }

            for (var j = IndexOf(statements, statement) - 1; j >= 0; j--)
            {
                if (statements[j] is LocalDeclarationStatementSyntax declaration
                    && IsAllocatorDeclaration(declaration, model)
                    && model.GetTypeInfo(declaration.Declaration.Type).Type is { } type
                    && ServesObjects(type))
                {
                    return new ObjectAllocator(ObjectAllocatorKind.Block, declaration.Declaration.Variables[0].Identifier.ValueText, type);
                }
            }
        }

        // The caller's allocator: the function the site is in (not through a lambda, which can't use a ref parameter).
        for (var node = site.Parent; node is not null; node = node.Parent)
        {
            if (node is AnonymousFunctionExpressionSyntax)
            {
                break;
            }

            if (node is MethodDeclarationSyntax or LocalFunctionStatementSyntax)
            {
                if (model.GetDeclaredSymbol(node) is IMethodSymbol function && UsesAllocator(function))
                {
                    return new ObjectAllocator(ObjectAllocatorKind.Caller, HiddenParameter, null);
                }

                break;
            }

            if (node is BaseMethodDeclarationSyntax or AccessorDeclarationSyntax or BaseTypeDeclarationSyntax)
            {
                break;
            }
        }

        // Class allocators: only from an instance member's body. A field or property initializer can't use 'this'.
        var member = model.GetEnclosingSymbol(site.SpanStart);
        while (member is IMethodSymbol { MethodKind: MethodKind.LambdaMethod or MethodKind.AnonymousFunction or MethodKind.LocalFunction } function)
        {
            if (function.IsStatic)
            {
                return null;   // a static lambda or local function can't reach 'this'
            }

            member = member.ContainingSymbol;
        }

        if (member is null or IFieldSymbol or IPropertySymbol || member.IsStatic || member.ContainingType is not { } containing)
        {
            return null;
        }

        var field = containing.GetMembers().OfType<IFieldSymbol>().FirstOrDefault(f => OwnershipFacts.IsAllocatorField(f) && ServesObjects(f.Type));
        return field is null ? null : new ObjectAllocator(ObjectAllocatorKind.Class, field.Name, field.Type);
    }

    /// <summary>Whether <paramref name="type"/> is the marker <c>heap</c> in <c>new(heap)</c> desugars to: the GC heap.</summary>
    public static bool IsHeap(ITypeSymbol? type)
        => type is INamedTypeSymbol { Name: Desugarer.HeapAllocatorTypeName, ContainingType.Name: Desugarer.MarkerTypeName };

    /// <summary>Whether <paramref name="creation"/> is the object of an explicit <c>new(x) C(...)</c> (desugared to a marker call).</summary>
    public static bool IsInNewObjectIn(ExpressionSyntax creation)
        => creation.Parent is ArgumentSyntax { Parent.Parent: InvocationExpressionSyntax call } && OwnershipFacts.MarkerName(call) == "NewObjectIn";

    public static int IndexOf(IReadOnlyList<StatementSyntax> statements, StatementSyntax statement)
    {
        for (var i = 0; i < statements.Count; i++)
        {
            if (statements[i] == statement)
            {
                return i;
            }
        }

        return -1;
    }

    public static string Escape(string name)
        => SyntaxFacts.GetKeywordKind(name) != SyntaxKind.None
            ? "@" + name
            : name;
}
