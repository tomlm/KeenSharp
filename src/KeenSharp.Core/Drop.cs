using System;
using System.Diagnostics.CodeAnalysis;
using Patina;

namespace KeenSharp;

/// <summary>
/// Drops owned values. The Keen# compiler lowers an assignment to an owned field to <see cref="Replace{T}"/>, so the
/// value the field held is dropped rather than leaked. Plain C# can call it too.
/// </summary>
public static class Drop
{
    /// <summary>
    /// Stores <paramref name="value"/> in <paramref name="slot"/>, then drops the value the slot held before (if any).
    /// </summary>
    /// <remarks>
    /// The new value is stored first, so the slot holds it even if dropping the old one throws. Dropping is a
    /// constrained <see cref="IDisposable.Dispose"/> call: an owned struct (a <see cref="Lease{T}"/>) is not boxed, and
    /// an empty slot (<see langword="null"/>, or a <see langword="default"/> struct) drops nothing.
    /// </remarks>
    /// <typeparam name="T">The owned type. Never copied, only moved, hence <see cref="MoveSafeAttribute"/>.</typeparam>
    /// <param name="slot">The field (or array element) to overwrite. It may be empty, as it is in a constructor.</param>
    /// <param name="value">The new value, moved into the slot.</param>
    public static void Replace<[MoveSafe] T>([AllowNull, NotNullIfNotNull(nameof(value))] ref T slot, [Owns] T value)
        where T : IDisposable?
    {
        var old = slot;
        slot = value;
        old?.Dispose();
    }
}
