using System.Text.RegularExpressions;
using InfraOrgIt.Api.BuildingBlocks.Validation;
using InfraOrgIt.Api.Infrastructure.Files;

namespace InfraOrgIt.Api.Features.Certificates;

/// <summary>
/// Allowlist dei percorsi di deploy: un file scritto sul server deve stare
/// sotto una delle radici configurate in <see cref="CertificateOptions"/>.
/// </summary>
public static partial class CertificateDeploymentPaths
{
    public static string EnsureAllowed(string? path, string[] roots)
    {
        var raw = path?.Trim() ?? "";
        if (raw.Length == 0)
            throw Guard.Unprocessable("Il percorso di deploy è obbligatorio.");
        if (raw.Contains("..", StringComparison.Ordinal))
            throw Guard.Unprocessable(
                "Il percorso di deploy non può contenere \"..\".");
        if (!raw.StartsWith('/'))
            throw Guard.Unprocessable(
                "Il percorso di deploy deve essere un percorso assoluto.");

        var normalized = RemotePath.Normalize(raw);
        if (!SafePath().IsMatch(normalized))
            throw Guard.Unprocessable(
                "Il percorso di deploy contiene caratteri non consentiti.");

        foreach (var root in roots)
        {
            if (string.IsNullOrWhiteSpace(root)) continue;
            var prefix = RemotePath.Normalize(root).TrimEnd('/') + "/";
            if (normalized.StartsWith(prefix, StringComparison.Ordinal))
                return normalized;
        }

        throw Guard.Unprocessable(
            $"Il percorso {normalized} non è sotto una radice di deploy consentita.");
    }

    [GeneratedRegex(@"^/[A-Za-z0-9._/-]+$")]
    private static partial Regex SafePath();
}
