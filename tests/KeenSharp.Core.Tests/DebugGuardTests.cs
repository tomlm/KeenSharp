using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;

namespace KeenSharp.Core.Tests;

/// <summary>
/// The guards are fixed per process at first use, so these tests turn the switch on and load a fresh copy of
/// KeenSharp.Core into its own load context, which reads the switch anew.
/// </summary>
public class DebugGuardTests
{
    private static readonly Lazy<Assembly> s_guarded = new(() =>
    {
        AppContext.SetSwitch(DebugGuards.SwitchName, true);
        var context = new AssemblyLoadContext("guarded", isCollectible: true);
        return context.LoadFromAssemblyPath(typeof(DebugGuards).Assembly.Location);
    });

    [Fact]
    public void Guards_Are_Off_Unless_Switched_On()
    {
        Assert.False(DebugGuards.IsEnabled);
        var guarded = s_guarded.Value.GetType("KeenSharp.DebugGuards")!.GetProperty("IsEnabled")!;
        Assert.True((bool)guarded.GetValue(null)!);
    }
}

internal static class GuardsOff
{
    /// <summary>
    /// The guards are fixed at first use. Read them before any test runs, so this assembly's copy of KeenSharp.Core
    /// runs with them off even after <see cref="DebugGuardTests"/> turns the process-wide switch on.
    /// </summary>
    [ModuleInitializer]
    internal static void Initialize() => _ = DebugGuards.IsEnabled;
}
