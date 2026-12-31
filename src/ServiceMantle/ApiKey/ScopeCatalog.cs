using System.Collections.Frozen;

namespace ServiceMantle.ApiKey;

/// <summary>The exact set of capabilities supported by this host.</summary>
public sealed class ScopeCatalog
{
    public FrozenSet<string> Names { get; }

    public ScopeCatalog(IEnumerable<string> scopes)
    {
        Names = scopes.ToFrozenSet(StringComparer.Ordinal);
        // ASP.NET Core policy names share a case-insensitive dictionary.
        if (Names.Distinct(StringComparer.OrdinalIgnoreCase).Count() != Names.Count)
            throw new ArgumentException("Ambiguous scope names.", nameof(scopes));
        if (Names.Any(name => string.IsNullOrWhiteSpace(name) || name.Any(c =>
            !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '-' or '_'))))
            throw new ArgumentException("Invalid API scope name.", nameof(scopes));
    }

    public string[] Validate(IEnumerable<string> scopes)
    {
        var names = scopes.Distinct(StringComparer.Ordinal).ToArray();
        if (!names.All(Names.Contains))
            throw new ArgumentException("Undeclared API scope.", nameof(scopes));
        return names;
    }
}
