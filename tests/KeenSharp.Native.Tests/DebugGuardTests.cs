using System;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;

namespace KeenSharp.Native.Tests;

/// <summary>
/// The guards are fixed per process at first use, so these tests turn the switch on and load fresh copies of
/// KeenSharp.Native and KeenSharp.Core (which holds the switch) into their own load context, which reads it anew.
/// </summary>
public class DebugGuardTests
{
    private static readonly Lazy<Assembly> s_guarded = new(() =>
    {
        AppContext.SetSwitch(DebugGuards.SwitchName, true);
        return new GuardedContext().LoadFromAssemblyPath(typeof(NativePool<>).Assembly.Location);
    });

    [Fact]
    public void Disposing_A_Pool_With_Leases_Out_Throws()
    {
        // Through reflection on the guarded copy: the pool and lease are boxed, so calls mutate the boxes.
        var poolType = s_guarded.Value.GetType("KeenSharp.Native.NativePool`1", throwOnError: true)!.MakeGenericType(typeof(int));
        var pool = Activator.CreateInstance(poolType, 2, 1)!;
        var lease = poolType.GetMethod("New")!.Invoke(pool, null)!;
        Assert.NotNull(lease);

        var error = Assert.Throws<TargetInvocationException>(() => poolType.GetMethod("Dispose")!.Invoke(pool, null));
        var inner = Assert.IsType<InvalidOperationException>(error.InnerException);
        Assert.Contains("1 lease(s) still out", inner.Message);
    }

    /// <summary>Loads KeenSharp.* assemblies afresh from the test directory; everything else from the default context.</summary>
    private sealed class GuardedContext() : AssemblyLoadContext("guarded", isCollectible: true)
    {
        protected override Assembly? Load(AssemblyName name)
        {
            if (name.Name is not null && name.Name.StartsWith("KeenSharp.", StringComparison.Ordinal))
            {
                var path = Path.Combine(AppContext.BaseDirectory, name.Name + ".dll");
                if (File.Exists(path))
                {
                    return LoadFromAssemblyPath(path);
                }
            }

            return null;
        }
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
