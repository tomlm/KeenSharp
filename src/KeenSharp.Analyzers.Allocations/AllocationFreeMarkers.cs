using System;
using System.Collections.Generic;
using System.Linq;
using Mono.Cecil;

namespace KeenSharp.Analyzers.Allocations;

/// <summary>
/// Decides which method bodies <c>[AllocationFree]</c> covers, and maps compiler-generated code back to the member a
/// user wrote, for both the decision and the name in messages.
/// </summary>
/// <remarks>
/// The nearest marker wins: the member (or the property or event that owns an accessor), then each containing type from
/// the innermost out, then <c>[assembly: AllocationFree]</c>. <c>[AllocationFree(false)]</c> leaves a member or type out.
/// Roslyn names generated code after the method that declares it: lambdas <c>&lt;M&gt;b__0_0</c>, local functions
/// <c>&lt;M&gt;g__Local|0_0</c>, state machines <c>&lt;M&gt;d__0</c> (also linked from <c>M</c> by a
/// <c>*StateMachineAttribute</c>). Overloads share a name, so a lambda is left out when any overload of its declaring
/// method is <c>[AllocationFree(false)]</c>.
/// </remarks>
internal static class AllocationFreeMarkers
{
    private const string AllocationFreeAttributeName = "KeenSharp.AllocationFreeAttribute";

    private static readonly string[] StateMachineAttributes =
    [
        "System.Runtime.CompilerServices.AsyncStateMachineAttribute",
        "System.Runtime.CompilerServices.IteratorStateMachineAttribute",
        "System.Runtime.CompilerServices.AsyncIteratorStateMachineAttribute",
    ];

    /// <summary>
    /// The marker on <paramref name="provider"/>: true for <c>[AllocationFree]</c>, false for
    /// <c>[AllocationFree(false)]</c>, null for none.
    /// </summary>
    public static bool? Marker(ICustomAttributeProvider provider)
    {
        if (!provider.HasCustomAttributes)
        {
            return null;
        }

        foreach (var attribute in provider.CustomAttributes)
        {
            if (attribute.AttributeType.FullName == AllocationFreeAttributeName)
            {
                return attribute.ConstructorArguments.Count == 1 && attribute.ConstructorArguments[0].Value is bool value ? value : true;
            }
        }

        return null;
    }

    /// <summary>
    /// Whether the body of <paramref name="method"/> is checked. <paramref name="assemblyMarker"/> is the assembly's
    /// marker, or true to check everything that isn't left out.
    /// </summary>
    public static bool IsMarked(MethodDefinition method, bool assemblyMarker)
    {
        var marked = false;
        foreach (var source in SourceMethods(method))
        {
            switch (Marker(source) ?? OwnerMarker(source))
            {
                case false:
                    return false;
                case true:
                    marked = true;
                    break;
            }
        }

        if (marked)
        {
            return true;
        }

        for (var type = method.DeclaringType; type is not null; type = type.DeclaringType)
        {
            if (Marker(type) is { } typeMarker)
            {
                return typeMarker;
            }
        }

        return assemblyMarker;
    }

    /// <summary>The name to show for the member that contains <paramref name="method"/>'s body.</summary>
    public static string DisplayName(MethodDefinition method)
    {
        var source = SourceMethods(method).FirstOrDefault(IsUserCode) ?? method;
        return TypeName(source.DeclaringType) + "." + source.Name;
    }

    /// <summary>Whether <paramref name="type"/> is generated code that belongs to no single user method.</summary>
    public static bool IsGeneratedHelperType(TypeDefinition type)
        => type.Name is "<Module>" || type.Name.StartsWith("<PrivateImplementationDetails>", StringComparison.Ordinal);

    /// <summary>
    /// The static constructor of a lambda cache class (<c>&lt;&gt;c</c>) allocates the cache singleton. That
    /// allocation exists only because some method converts a lambda to a delegate, which KS001 already reports
    /// in that method, so it is not reported twice.
    /// </summary>
    public static bool IsLambdaCacheConstructor(MethodDefinition method)
        => method.IsConstructor && method.IsStatic && method.DeclaringType.Name == "<>c" && IsGenerated(method.DeclaringType);

    /// <summary>
    /// The members of an iterator or async state machine other than <c>MoveNext</c> (<c>GetEnumerator</c>, the
    /// non-generic <c>Current</c>, <c>Reset</c>, <c>Dispose</c>) hold no user code. Their allocations come from
    /// using an iterator at all, which KS001 already reports where the state machine is created.
    /// </summary>
    public static bool IsStateMachineHelper(MethodDefinition method)
        => method.Name != "MoveNext" && IsGenerated(method.DeclaringType) && method.DeclaringType.Name.Contains(">d__", StringComparison.Ordinal);

    private static bool IsGenerated(IMemberDefinition member) => member.Name.StartsWith('<');

    /// <summary>A member a user wrote: neither it nor any type containing it is compiler-generated.</summary>
    private static bool IsUserCode(MethodDefinition method)
    {
        if (IsGenerated(method))
        {
            return false;
        }

        for (var type = method.DeclaringType; type is not null; type = type.DeclaringType)
        {
            if (IsGenerated(type))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// <paramref name="method"/> itself, then, for generated code, the user methods it was generated from
    /// (more than one when the declaring method is overloaded).
    /// </summary>
    private static IEnumerable<MethodDefinition> SourceMethods(MethodDefinition method)
    {
        yield return method;

        // State machine: the user method points at the generated type through an attribute.
        var stateMachineOwner = FindStateMachineOwner(method.DeclaringType);
        if (stateMachineOwner is not null)
        {
            yield return stateMachineOwner;
            yield break;
        }

        var declaringName = GeneratedFromName(method.Name) ?? GeneratedFromName(method.DeclaringType.Name);
        if (declaringName is null)
        {
            yield break;
        }

        var userType = method.DeclaringType;
        while (userType is not null && IsGenerated(userType))
        {
            userType = userType.DeclaringType;
        }

        if (userType is null)
        {
            yield break;
        }

        foreach (var candidate in userType.Methods.Where(m => m.Name == declaringName))
        {
            yield return candidate;
        }
    }

    private static MethodDefinition? FindStateMachineOwner(TypeDefinition type)
    {
        if (!IsGenerated(type) || type.DeclaringType is null)
        {
            return null;
        }

        foreach (var candidate in type.DeclaringType.Methods)
        {
            foreach (var attribute in candidate.CustomAttributes)
            {
                if (Array.IndexOf(StateMachineAttributes, attribute.AttributeType.FullName) >= 0
                    && attribute.ConstructorArguments.Count == 1
                    && attribute.ConstructorArguments[0].Value is TypeReference target
                    && target.Resolve() == type)
                {
                    return candidate;
                }
            }
        }

        return null;
    }

    /// <summary>For <c>&lt;M&gt;b__0_0</c> returns <c>M</c>; null for a name that isn't generated from a method.</summary>
    private static string? GeneratedFromName(string name)
    {
        if (!name.StartsWith('<'))
        {
            return null;
        }

        var close = name.IndexOf('>', StringComparison.Ordinal);
        return close > 1 ? name[1..close] : null;
    }

    /// <summary>The marker on the property or event that owns an accessor.</summary>
    private static bool? OwnerMarker(MethodDefinition method)
    {
        if (!method.IsSpecialName)
        {
            return null;
        }

        var type = method.DeclaringType;
        foreach (var property in type.Properties)
        {
            if (property.GetMethod == method || property.SetMethod == method)
            {
                return Marker(property);
            }
        }

        foreach (var @event in type.Events)
        {
            if (@event.AddMethod == method || @event.RemoveMethod == method || @event.InvokeMethod == method)
            {
                return Marker(@event);
            }
        }

        return null;
    }

    private static string TypeName(TypeReference type) => type.FullName.Replace('/', '.');
}
