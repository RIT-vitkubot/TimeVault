using System.Text;
using System.Text.RegularExpressions;

namespace TimeVault.Core.Engine;

/// <summary>
/// Exclude patterns. Paths are relative to the source root and use '/'.
/// <list type="bullet">
/// <item>Pattern without '/' (e.g. <c>node_modules</c>, <c>*.tmp</c>) matches any single file or folder name.</item>
/// <item>Pattern with '/' (e.g. <c>Projekty/*/bin</c>, <c>**/cache/**</c>) matches the relative path; a leading '/' is optional.</item>
/// <item><c>*</c> = anything except '/', <c>**</c> = anything including '/', <c>?</c> = one char. Case-insensitive.</item>
/// </list>
/// </summary>
public sealed class ExcludeMatcher
{
    private readonly List<Regex> _namePatterns = new();
    private readonly List<Regex> _pathPatterns = new();

    public ExcludeMatcher(IEnumerable<string>? patterns)
    {
        foreach (var raw in patterns ?? Enumerable.Empty<string>())
        {
            var p = raw.Trim().Replace('\\', '/');
            if (p.Length == 0 || p.StartsWith('#')) continue;
            p = p.TrimEnd('/');
            if (p.Contains('/'))
                _pathPatterns.Add(ToRegex(p.TrimStart('/')));
            else
                _namePatterns.Add(ToRegex(p));
        }
    }

    public bool IsEmpty => _namePatterns.Count == 0 && _pathPatterns.Count == 0;

    /// <param name="relativePath">Relative path with '/' separators.</param>
    public bool IsExcluded(string relativePath)
    {
        if (IsEmpty) return false;
        var name = relativePath;
        var slash = relativePath.LastIndexOf('/');
        if (slash >= 0) name = relativePath[(slash + 1)..];
        foreach (var r in _namePatterns) if (r.IsMatch(name)) return true;
        foreach (var r in _pathPatterns) if (r.IsMatch(relativePath)) return true;
        return false;
    }

    /// <summary>The path itself or any folder above it is excluded.</summary>
    public bool IsExcludedWithParents(string relativePath)
    {
        for (int i = relativePath.Length; i > 0; i = relativePath.LastIndexOf('/', i - 1))
            if (IsExcluded(relativePath[..i])) return true;
        return false;
    }

    private static Regex ToRegex(string glob)
    {
        var sb = new StringBuilder("^");
        for (int i = 0; i < glob.Length; i++)
        {
            char c = glob[i];
            if (c == '*')
            {
                if (i + 1 < glob.Length && glob[i + 1] == '*')
                {
                    i++;
                    // "**/" also matches zero folders
                    if (i + 1 < glob.Length && glob[i + 1] == '/') { i++; sb.Append("(?:.*/)?"); }
                    else sb.Append(".*");
                }
                else sb.Append("[^/]*");
            }
            else if (c == '?') sb.Append("[^/]");
            else sb.Append(Regex.Escape(c.ToString()));
        }
        sb.Append('$');
        return new Regex(sb.ToString(), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    }
}
