using System;
using System.Runtime.CompilerServices;

namespace KeenSharp;

/// <summary>
/// Run-time checks behind the allocators, for what static analysis can't see: memory going back to a pool or an
/// arena is poisoned, and disposing a pool with leases still out throws. One switch covers the managed allocators here
/// (<c>Pool&lt;T&gt;</c>, <c>Arena</c>) and the native ones in KeenSharp.Native (<c>NativePool&lt;T&gt;</c>,
/// <c>NativeArena</c>).
/// </summary>
/// <remarks>
/// Off unless the <see cref="SwitchName"/> AppContext switch is set (for example
/// <c>&lt;RuntimeHostConfigurationOption Include="KeenSharp.DebugGuards" Value="true" /&gt;</c> in Debug builds). The
/// value is read once, so the JIT folds the checks away when they are off.
/// </remarks>
public static class DebugGuards
{
    /// <summary>The AppContext switch that turns the guards on.</summary>
    public const string SwitchName = "KeenSharp.DebugGuards";

    /// <summary>The byte freed memory is filled with, so a stale read shows up as obvious garbage.</summary>
    public const byte PoisonByte = 0xDD;

    private static readonly bool s_enabled = ReadSwitch();

    /// <summary>Whether the guards are on.</summary>
    public static bool IsEnabled
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => s_enabled;
    }

    // AppContext switches are named by System.String; read once, at type initialization.
    [AllowGC("AppContext switch name")]
    private static bool ReadSwitch() => AppContext.TryGetSwitch(SwitchName, out var enabled) && enabled;
}
