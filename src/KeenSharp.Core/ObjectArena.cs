using System;
using System.Runtime.CompilerServices;

namespace KeenSharp;

/// <summary>
/// The objects of one class an <see cref="Arena"/> holds, without the element type, so a reset can walk every class's
/// list. <see cref="ObjectArena{T}"/> is the typed list.
/// </summary>
/// <remarks>
/// The CLR can't place a managed object in an arena's raw bytes (the GC must see its references, and only it allocates
/// objects), so an arena serves classes by recycling instances: one list per class, created with the first object of
/// that class. <see cref="Arena"/> is the user-facing arena; these lists are its building block, not something code picks.
/// </remarks>
internal abstract class ObjectArena
{
    /// <summary>The objects handed out since creation or the last reset: [0, <see cref="Used"/>) of the list.</summary>
    public int Used;

    /// <summary>The objects that exist: [0, <see cref="Created"/>) of the list.</summary>
    public int Created;
}

/// <summary>
/// An arena's objects of class <typeparamref name="T"/>: <see cref="Items"/>[0, <see cref="ObjectArena.Created"/>) exist,
/// and [0, <see cref="ObjectArena.Used"/>) are handed out. A reset sets <c>Used</c> back to 0, making every object
/// available again; after warm-up a build-and-reset cycle creates nothing.
/// </summary>
/// <remarks>
/// <see cref="Arena.NewObject{T}"/> hands out the next held object as its last user left it (or a new one from
/// <see cref="IArenaObject{TSelf}.CreateForArena"/> while the list grows); the Keen# compiler's <c>__KeenInit</c> then sets
/// every field, the way a constructor run on recycled memory would. References a recycled object still holds keep their
/// targets alive until they are overwritten or the arena is disposed.
/// </remarks>
internal sealed class ObjectArena<T> : ObjectArena
    where T : class, IArenaObject<T>
{
    public const int InitialCapacity = 64;

    public T[] Items = new T[InitialCapacity];

    /// <summary>Every held object is in use: create one more (doubling the list when it is full) and hand it out.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public T Grow()
    {
        if (Created == Items.Length)
        {
            var larger = new T[checked(Items.Length * 2)];
            Items.AsSpan().CopyTo(larger);
            Items = larger;
        }

        var item = T.CreateForArena();
        Items[Created++] = item;
        Used = Created;
        return item;
    }
}
