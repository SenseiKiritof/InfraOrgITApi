using System.Text;
using InfraOrgIt.Api.BuildingBlocks.Validation;

namespace InfraOrgIt.Api.Features.Haproxy;

/// <summary>
/// Masks and restores the password hashes of <c>userlist</c> entries in the raw
/// HAProxy configuration. Nothing outside the userlist sections is touched.
/// </summary>
public static class HaproxyUserlists
{
    private const string Masked = "********";

    /// <summary>
    /// Replaces the hash of every <c>user ... password</c> and
    /// <c>user ... insecure-password</c> line inside a userlist with a fixed
    /// marker, keeping indentation, trailing tokens and comments.
    /// </summary>
    public static string Mask(string raw) =>
        Rewrite(raw, (content, list) =>
        {
            if (list is null ||
                !TryParseUser(content, out _, out _, out var start, out var end))
                return content;
            return content[..start] + Masked + content[end..];
        });

    /// <summary>
    /// Replaces the masking marker with the value currently on the node. A
    /// masked value without a matching entry in <paramref name="currentRaw"/>
    /// is rejected before anything is written. Plain values are left alone.
    /// </summary>
    public static string Restore(string raw, string currentRaw)
    {
        var known = new Dictionary<(string List, string User, string Keyword),
            string>();
        foreach (var (list, user, keyword, value) in Entries(currentRaw))
            known.TryAdd((list, user, keyword), value);

        return Rewrite(raw, (content, list) =>
        {
            if (list is null ||
                !TryParseUser(content, out var user, out var keyword,
                    out var start, out var end) ||
                content[start..end] != Masked)
                return content;
            if (!known.TryGetValue((list, user, keyword), out var value))
                throw Guard.Unprocessable(
                    "Password mascherata senza corrispondenza sul nodo.");
            return content[..start] + value + content[end..];
        });
    }

    private static string Rewrite(
        string raw, Func<string, string?, string> rewrite)
    {
        if (string.IsNullOrEmpty(raw)) return raw;
        var builder = new StringBuilder(raw.Length);
        foreach (var (content, terminator, list) in Lines(raw))
        {
            builder.Append(rewrite(content, list));
            builder.Append(terminator);
        }
        return builder.ToString();
    }

    private static IEnumerable<(string List, string User, string Keyword,
        string Value)> Entries(string raw)
    {
        if (string.IsNullOrEmpty(raw)) yield break;
        foreach (var (content, _, list) in Lines(raw))
            if (list is not null &&
                TryParseUser(content, out var user, out var keyword,
                    out var start, out var end))
                yield return (list, user, keyword, content[start..end]);
    }

    /// <summary>
    /// Splits the configuration keeping the line terminators and tracking the
    /// name of the top-level userlist section each line belongs to.
    /// </summary>
    private static IEnumerable<(string Content, string Terminator,
        string? List)> Lines(string raw)
    {
        string? list = null;
        var index = 0;
        while (index < raw.Length)
        {
            var newline = raw.IndexOf('\n', index);
            var end = newline < 0 ? raw.Length : newline;
            var contentEnd = end > index && raw[end - 1] == '\r' ? end - 1 : end;
            var content = raw[index..contentEnd];
            var endWithBreak = newline < 0 ? raw.Length : newline + 1;
            list = SectionOf(content, list);
            yield return (content, raw[contentEnd..endWithBreak], list);
            index = newline < 0 ? raw.Length : newline + 1;
        }
    }

    private static string? SectionOf(string content, string? current)
    {
        if (content.Length == 0 || char.IsWhiteSpace(content[0]))
            return current;
        var trimmed = content.TrimEnd();
        if (trimmed.StartsWith('#')) return current;
        return UserlistName(trimmed, out var name) ? name : null;
    }

    private static bool UserlistName(string line, out string name)
    {
        name = "";
        var tokens = Tokens(line, 2);
        if (tokens.Count < 2 ||
            !line.AsSpan(tokens[0].Start, tokens[0].Length).SequenceEqual("userlist"))
            return false;
        name = line.Substring(tokens[1].Start, tokens[1].Length);
        return true;
    }

    /// <summary>
    /// Parses a <c>user &lt;name&gt; password|insecure-password &lt;value&gt;</c>
    /// line and returns the offset of the value token.
    /// </summary>
    private static bool TryParseUser(string content, out string user,
        out string keyword, out int valueStart, out int valueEnd)
    {
        user = keyword = "";
        valueStart = valueEnd = 0;
        var tokens = Tokens(content, 4);
        if (tokens.Count < 4 ||
            !content.AsSpan(tokens[0].Start, tokens[0].Length).SequenceEqual("user"))
            return false;
        var key = content.AsSpan(tokens[2].Start, tokens[2].Length);
        var insecure = key.SequenceEqual("insecure-password");
        if (!insecure && !key.SequenceEqual("password")) return false;
        var value = tokens[3];
        if (content[value.Start] == '#') return false;
        user = content.Substring(tokens[1].Start, tokens[1].Length);
        keyword = key.ToString();
        valueStart = value.Start;
        valueEnd = value.Start + value.Length;
        return true;
    }

    private static List<(int Start, int Length)> Tokens(string line, int max)
    {
        var tokens = new List<(int Start, int Length)>(max);
        var index = 0;
        while (index < line.Length && tokens.Count < max)
        {
            if (char.IsWhiteSpace(line[index]))
            {
                index++;
                continue;
            }
            var start = index;
            while (index < line.Length && !char.IsWhiteSpace(line[index])) index++;
            tokens.Add((start, index - start));
        }
        return tokens;
    }
}
