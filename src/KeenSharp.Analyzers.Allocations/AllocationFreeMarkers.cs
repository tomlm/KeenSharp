using System;
using System.Collections.Generic;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace KeenSharp.Analyzers.Allocations;

/// <summary>
/// Decides which method bodies <c>[AllowGC]</c> covers, and maps compiler-generated code back to the member a user
/// wrote, for both the exemption and the name in messages.
/// </summary>
/// <remarks>
/// Roslyn names generated code after the method that declares it: lambdas <c>&lt;M&gt;b__0_0</c>, local functions
/// <c>&lt;M&gt;g__Local|0_0</c>, state machines <c>&lt;M&gt;d__0</c> (also linked from <c>M</c> by a
/// <c>*StateMachineAttribute</c>). Overloads share a name, so a lambda counts as covered when any overload of its
/// declaring method is <c>[AllowGC]</c>.
/// </remarks>
internal static class GcAllowance
{
    private const string AllowGCAttributeName = "KeenSharp.AllowGCAttribute";
    private const string GcMarkerTypeName = "KeenSharp.Gc";

    private static readonly string[] StateMachineAttributes =
    [
        "System.Runtime.CompilerServices.AsyncStateMachineAttribute",
        "System.Runtime.CompilerServices.IteratorStateMachineAttribute",
        "System.Runtime.CompilerServices.AsyncIteratorStateMachineAttribute",
    ];

    public static bool HasAllowGC(ICustomAttributeProvider provider)
        => provider.HasCustomAttributes && provider.CustomAttributes.Any(a => a.AttributeType.FullName == AllowGCAttributeName);

    /// <summary>Whether the body of <paramref name="method"/> may allocate.</summary>
    public static bool IsAllowed(MethodDefinition method)
    {
        foreach (var source in SourceMethods(method))
        {
            if (HasAllowGC(source) || OwnerHasAllowGC(source))
            {
                return true;
            }
        }

        for (var type = method.DeclaringType; type is not null; type = type.DeclaringType)
        {
            if (HasAllowGC(type))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>The name to show for the member that contains <paramref name="method"/>'s body.</summary>
    public static string DisplayName(MethodDefinition method)
    {
        var source = SourceMethods(method).FirstOrDefault(IsUserCode) ?? method;
        return TypeName(source.DeclaringType) + "." + source.Name;
    }

    /// <summary>
    /// Every <c>[AllowGC]</c> member and type in the module, and every <c>gc { }</c> region (a call to
    /// <c>KeenSharp.Gc.Begin()</c>), for the summary count.
    /// </summary>
    public static IEnumerable<string> Sites(ModuleDefinition module)
    {
        foreach (var type in module.GetTypes())
        {
            if (HasAllowGC(type))
            {
                yield return TypeName(type);
            }

            foreach (var member in type.Methods.Cast<IMemberDefinition>().Concat(type.Properties).Concat(type.Events))
            {
                if (HasAllowGC(member))
                {
                    yield return TypeName(type) + "." + member.Name;
                }
            }

            foreach (var method in type.Methods)
            {
                if (!method.HasBody || IsGeneratedHelperType(type))
                {
                    continue;
                }

                foreach (var instruction in method.Body.Instructions)
                {
                    if (GcRegionMarker(instruction) == 1)
                    {
                        yield return DisplayName(method) + ": gc { } block" + SourceSuffix(method, instruction);
                    }
                }
            }
        }
    }

    /// <summary>
    /// 1 for a call to <c>KeenSharp.Gc.Begin()</c>, -1 for <c>KeenSharp.Gc.End()</c>, 0 for anything else. The Keen#
    /// compiler lowers <c>gc { ... }</c> to its statements between the two calls.
    /// </summary>
    public static int GcRegionMarker(Instruction instruction)
    {
        if (instruction.OpCode.Code is not (Code.Call or Code.Callvirt)
            || instruction.Operand is not MethodReference { Parameters.Count: 0 } callee
            || callee.DeclaringType.FullName != GcMarkerTypeName)
        {
            return 0;
        }

        return callee.Name switch
        {
            "Begin" => 1,
            "End" => -1,
            _ => 0,
        };
    }

    /// <summary>" (file:line)" for the instruction's source location, when the PDB has one.</summary>
    private static string SourceSuffix(MethodDefinition method, Instruction instruction)
    {
        if (!method.DebugInformation.HasSequencePoints)
        {
            return string.Empty;
        }

        var points = method.DebugInformation.GetSequencePointMapping();
        for (var current = instruction; current is not null; current = current.Previous)
        {
            if (points.TryGetValue(current, out var point) && !point.IsHidden)
            {
                return $" ({System.IO.Path.GetFileName(point.Document.Url)}:{point.StartLine})";
            }
        }

        return string.Empty;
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

    /// <summary>Whether the property or event that owns an accessor is <c>[AllowGC]</c>.</summary>
    private static bool OwnerHasAllowGC(MethodDefinition method)
    {
        if (!method.IsSpecialName)
        {
            return false;
        }

        var type = method.DeclaringType;
        return type.Properties.Any(p => (p.GetMethod == method || p.SetMethod == method) && HasAllowGC(p))
            || type.Events.Any(e => (e.AddMethod == method || e.RemoveMethod == method || e.InvokeMethod == method) && HasAllowGC(e));
    }

    private static string TypeName(TypeReference type) => type.FullName.Replace('/', '.');
}
