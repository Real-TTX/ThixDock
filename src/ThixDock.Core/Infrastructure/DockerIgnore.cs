using System.Formats.Tar;
using System.Text.RegularExpressions;
using ThixDock.Core.Business;
using ThixDock.Core.Models;

namespace ThixDock.Core.Infrastructure;

/// <summary>The rules of a .dockerignore (globs with *, ** and ?, "!" to take a file back in; the last matching rule wins).</summary>
internal sealed class DockerIgnore
{
    private readonly List<(Regex Pattern, bool Exclude)> _rules = [];

    public static DockerIgnore Read(string path)
    {
        var ignore = new DockerIgnore();
        if (File.Exists(path))
        {
            foreach (var raw in File.ReadAllLines(path))
            {
                ignore.Add(raw);
            }
        }

        return ignore;
    }

    public void Add(string line)
    {
        line = line.Trim();
        if (line.Length == 0 || line.StartsWith('#'))
        {
            return;
        }

        var exclude = !line.StartsWith('!');
        var pattern = (exclude ? line : line[1..]).Trim().Replace('\\', '/').TrimStart('/').TrimEnd('/');
        if (pattern.StartsWith("./", StringComparison.Ordinal))
        {
            pattern = pattern[2..];
        }

        var regex = "^" + Regex.Escape(pattern).Replace(@"\*\*/", "(.*/)?").Replace(@"\*\*", ".*").Replace(@"\*", "[^/]*").Replace(@"\?", "[^/]") + "(/.*)?$";
        _rules.Add((new Regex(regex, RegexOptions.CultureInvariant), exclude));
    }

    public bool IsIgnored(string relativePath)
    {
        var ignored = false;
        foreach (var (pattern, exclude) in _rules)
        {
            if (pattern.IsMatch(relativePath))
            {
                ignored = exclude;
            }
        }

        return ignored;
    }
}
