using InfraOrgIt.Api.Features.Certificates;

namespace InfraOrgIt.Api.Features.Haproxy;

/// <summary>
/// Pure §8.1 checks over a raw HAProxy configuration. Returns stable warning
/// codes so the frontend maps them to localized text.
/// </summary>
public static class HaproxyConfigWarnings
{
    public static IReadOnlyList<string> Analyze(
        string beforeRaw,
        string afterRaw,
        IReadOnlyList<DateTime?> certificates,
        DateTime now)
    {
        var warnings = new List<string>();
        var sections = Sections(afterRaw);

        var defaults = sections.Where(x => x.Keyword == "defaults").ToList();
        if (defaults.Count > 1 &&
            defaults.Any(x => !x.Lines.Any(l => FirstToken(l) == "from")))
            warnings.Add("multiple-defaults");

        var referenced = ReferencedBackends(afterRaw);
        var backends = sections.Where(x => x.Keyword == "backend").ToList();
        if (backends.Any(x => !referenced.Contains(x.Name)))
            warnings.Add("unused-backends");
        if (backends.Any(x => !x.Lines.Any(l => FirstToken(l) == "server")))
            warnings.Add("missing-servers");

        if (!Binds(beforeRaw).SequenceEqual(Binds(afterRaw)))
            warnings.Add("changed-binds");

        if (certificates.Any(c =>
                CertificateExpiry.Within(c, now, CertificateExpiry.CriticalDays)))
            warnings.Add("certificate-expiring-7");
        if (certificates.Any(c =>
                CertificateExpiry.Within(c, now, CertificateExpiry.WarningDays)))
            warnings.Add("certificate-expiring-30");

        if (!string.Equals(beforeRaw, afterRaw, StringComparison.Ordinal))
            warnings.Add("reload");
        return warnings;
    }

    private static List<Section> Sections(string raw)
    {
        var result = new List<Section>();
        Section? current = null;
        foreach (var line in raw.Replace("\r\n", "\n", StringComparison.Ordinal)
                     .Split('\n'))
        {
            if (!IsHeader(line))
            {
                current?.Lines.Add(line);
                continue;
            }
            var tokens = Tokens(line);
            current = new Section(
                tokens.Length > 0 ? tokens[0] : "",
                tokens.Length > 1 ? tokens[1] : "");
            result.Add(current);
        }
        return result;
    }


    private static HashSet<string> ReferencedBackends(string raw)
    {
        var referenced = new HashSet<string>(StringComparer.Ordinal);
        foreach (var line in raw.Replace("\r\n", "\n", StringComparison.Ordinal)
                     .Split('\n'))
        {
            var tokens = Tokens(line);
            if (tokens.Length >= 2 &&
                (tokens[0] == "default_backend" || tokens[0] == "use_backend"))
                referenced.Add(tokens[1]);
        }
        return referenced;
    }

    private static List<string> Binds(string raw) =>
        raw.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Split('\n')
            .Where(line => FirstToken(line) == "bind")
            .Select(line => line.Trim())
            .OrderBy(line => line, StringComparer.Ordinal)
            .ToList();

    private static bool IsHeader(string line) =>
        line.Length > 0 && !char.IsWhiteSpace(line[0]) && line[0] != '#';

    private static string FirstToken(string line)
    {
        var tokens = Tokens(line);
        return tokens.Length > 0 ? tokens[0] : "";
    }

    private static string[] Tokens(string line) =>
        line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

    private sealed record Section(string Keyword, string Name)
    {
        public List<string> Lines { get; } = [];
    }
}
