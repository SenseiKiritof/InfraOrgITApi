namespace InfraOrgIt.Api.Features.Haproxy;

/// <summary>
/// Replaces a single <c>listen &lt;name&gt;</c> block, keeping the rest of the
/// raw configuration untouched. Returns <c>null</c> when the block is missing.
/// </summary>
public static class HaproxyConfigPatch
{
    public static string? ReplaceListen(string raw, string name, string block)
    {
        var newline = raw.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var lines = raw.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var start = -1;
        for (var i = 0; i < lines.Length; i++)
        {
            if (!IsHeader(lines[i])) continue;
            var tokens = Tokens(lines[i]);
            if (tokens.Length >= 2 &&
                tokens[0] == "listen" &&
                string.Equals(tokens[1], name, StringComparison.Ordinal))
            {
                start = i;
                break;
            }
        }
        if (start < 0) return null;

        var end = lines.Length;
        for (var j = start + 1; j < lines.Length; j++)
        {
            if (!IsHeader(lines[j])) continue;
            end = j;
            break;
        }

        var blockLines = block.Replace("\r\n", "\n", StringComparison.Ordinal)
            .TrimEnd('\n')
            .Split('\n');
        var merged = new List<string>(lines.Length + blockLines.Length);
        merged.AddRange(lines[..start]);
        merged.AddRange(blockLines);
        merged.AddRange(lines[end..]);
        return string.Join(newline, merged);
    }

    private static bool IsHeader(string line) =>
        line.Length > 0 && !char.IsWhiteSpace(line[0]) && line[0] != '#';

    private static string[] Tokens(string line) =>
        line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
}
