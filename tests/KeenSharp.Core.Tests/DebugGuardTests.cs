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

    [Fact]
    public void Disposing_A_Pool_With_Leases_Out_Throws()
    {
        // Through reflection on the guarded copy: the pool and lease are boxed, so calls mutate the boxes.
        var poolType = s_guarded.Value.GetType("KeenSharp.Pool`1", throwOnError: true)!.MakeGenericType(typeof(int));
        var pool = Activator.CreateInstance(poolType, 2, 1)!;
        var lease = poolType.GetMethod("New", Type.EmptyTypes)!.Invoke(pool, null)!;
        Assert.NotNull(lease);

        var error = Assert.Throws<TargetInvocationException>(() => poolType.GetMethod("Dispose")!.Invoke(pool, null));
        var inner = Assert.IsType<InvalidOperationException>(error.InnerException);
        Assert.Contains("1 lease(s) still out", inner.Message);
    }

    [Fact]
    public void Returned_Buffers_Are_Poisoned()
    {
        var poolType = s_guarded.Value.GetType("KeenSharp.Pool`1", throwOnError: true)!.MakeGenericType(typeof(byte));
        var leaseType = s_guarded.Value.GetType("KeenSharp.Lease`1", throwOnError: true)!.MakeGenericType(typeof(byte));
        var pool = Activator.CreateInstance(poolType, 1, 4)!;
        var lease = poolType.GetMethod("New", Type.EmptyTypes)!.Invoke(pool, null)!;
        var memory = (Memory<byte>)leaseType.GetProperty("Memory")!.GetValue(lease)!;
        leaseType.GetMethod("Dispose")!.Invoke(lease, null);
        Assert.All(memory.ToArray(), value => Assert.Equal(DebugGuards.PoisonByte, value));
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
