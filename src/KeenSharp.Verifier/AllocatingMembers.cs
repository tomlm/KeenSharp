using System;
using System.Collections.Generic;
using System.IO;
using Mono.Cecil;

namespace KeenSharp.Verifier;

/// <summary>The BCL members KS004 rejects, read from the embedded <c>allocating-members.txt</c>.</summary>
internal sealed class AllocatingMembers
{
    private const string Wildcard = "*";

    // Allocate whenever they return a reference type, whatever type declares them.
    private static readonly HashSet<string> AllocatingByName = new(StringComparer.Ordinal) { "ToString", "ToArray", "ToList" };

    private readonly Dictionary<string, HashSet<string>> _members = new(StringComparer.Ordinal);

    private AllocatingMembers()
    {
    }

    public static AllocatingMembers Default { get; } = Load();

    /// <summary>Whether a call to <paramref name="method"/> allocates.</summary>
    public bool Allocates(MethodReference method, Func<TypeReference, bool?> isValueType)
    {
        var typeName = method.DeclaringType.GetElementType().FullName;
        if (_members.TryGetValue(typeName, out var names) && (names.Contains(Wildcard) || names.Contains(method.Name)))
        {
            return true;
        }

        return AllocatingByName.Contains(method.Name) && isValueType(method.ReturnType) == false;
    }

    internal static AllocatingMembers Parse(TextReader reader)
    {
        var result = new AllocatingMembers();
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            line = line.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
            {
                continue;
            }

            var separator = line.IndexOf("::", StringComparison.Ordinal);
            if (separator <= 0 || separator == line.Length - 2)
            {
                throw new InvalidDataException("Invalid allocating-members entry: " + line);
            }

            var type = line[..separator];
            if (!result._members.TryGetValue(type, out var names))
            {
                names = new HashSet<string>(StringComparer.Ordinal);
                result._members.Add(type, names);
            }

            names.Add(line[(separator + 2)..]);
        }

        return result;
    }

    private static AllocatingMembers Load()
    {
        using var stream = typeof(AllocatingMembers).Assembly.GetManifestResourceStream("KeenSharp.Verifier.allocating-members.txt")
            ?? throw new InvalidOperationException("Missing embedded allocating-members.txt.");
        using var reader = new StreamReader(stream);
        return Parse(reader);
    }
}
