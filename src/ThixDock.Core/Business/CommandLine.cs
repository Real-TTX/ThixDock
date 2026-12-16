using System.Text;

namespace ThixDock.Core.Business;

/// <summary>Splits a command the way a shell would ("nginx -g 'daemon off;'" → nginx, -g, daemon off;) and joins it back.</summary>
public static class CommandLine
{
    public static List<string> Split(string? line)
    {
        var parts = new List<string>();
        if (string.IsNullOrWhiteSpace(line))
        {
            return parts;
        }

        var current = new StringBuilder();
        var hasPart = false;
        char? quote = null;
        for (var index = 0; index < line.Length; index++)
        {
            var c = line[index];
            if (quote is { } open)
            {
                if (c == open)
                {
                    quote = null;
                }
                else if (c == '\\' && open == '"' && index + 1 < line.Length && line[index + 1] is '"' or '\\')
                {
                    current.Append(line[++index]);
                }
                else
                {
                    current.Append(c);
                }

                continue;
            }

            if (char.IsWhiteSpace(c))
            {
                if (hasPart)
                {
                    parts.Add(current.ToString());
                    current.Clear();
                    hasPart = false;
                }

                continue;
            }

            hasPart = true;
            if (c is '"' or '\'')
            {
                quote = c;
            }
            else if (c == '\\' && index + 1 < line.Length)
            {
                current.Append(line[++index]);
            }
            else
            {
                current.Append(c);
            }
        }

        if (quote is not null)
        {
            throw new Models.BusinessException(T("Ein Anführungszeichen ist nicht geschlossen.", "A quotation mark is not closed."));
        }

        if (hasPart)
        {
            parts.Add(current.ToString());
        }

        return parts;
    }

    public static string Join(IEnumerable<string> parts) =>
        string.Join(' ', parts.Select(part => part.Length == 0 || part.Any(c => char.IsWhiteSpace(c) || c is '"' or '\'') ? $"'{part.Replace("'", "'\\''")}'" : part));
}
