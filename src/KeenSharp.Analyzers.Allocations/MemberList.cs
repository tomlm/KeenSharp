using System;
using System.Collections.Generic;
using System.IO;

namespace KeenSharp.Analyzers.Allocations;

/// <summary>
/// A list of members read from an embedded text file: one <c>Type::Member</c> entry per line, <c>Type::*</c> for every
/// member of a type, <c>#</c> for comments. Types are full metadata names (generic arity as <c>`N</c>); a member name
/// matches every overload.
/// </summary>
internal sealed class MemberList
{
    public const string Wildcard = "*";

    private readonly Dictionary<string, HashSet<string>> _members = new(StringComparer.Ordinal);

    private MemberList()
    {
    }

    /// <summary>Whether the list names <paramref name="memberName"/> on the type <paramref name="typeFullName"/>.</summary>
    public bool Contains(string typeFullName, string memberName)
        => _members.TryGetValue(typeFullName, out var names) && (names.Contains(Wildcard) || names.Contains(memberName));

    public static MemberList Parse(TextReader reader)
    {
        var result = new MemberList();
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
                throw new InvalidDataException("Invalid member list entry: " + line);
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

    /// <summary>Reads the embedded resource <c>KeenSharp.Analyzers.Allocations.<paramref name="fileName"/></c>.</summary>
    public static MemberList Load(string fileName)
    {
        using var stream = typeof(MemberList).Assembly.GetManifestResourceStream("KeenSharp.Analyzers.Allocations." + fileName)
            ?? throw new InvalidOperationException("Missing embedded " + fileName + ".");
        using var reader = new StreamReader(stream);
        return Parse(reader);
    }
}
