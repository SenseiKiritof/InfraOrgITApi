using InfraOrgIt.Api.BuildingBlocks.Validation;

namespace InfraOrgIt.Api.Features.Certificates;

/// <summary>
/// Display name of a certificate: optional, bounded and free of the characters
/// used to break out of HTML attributes.
/// </summary>
public static class CertificateNames
{
    public static string? Optional(string? value)
    {
        var text = Guard.OptionalText(value, "name", 200);
        if (text is null)
            return null;
        if (text.Any(x => char.IsControl(x) || x is '<' or '>' or '"' or '\'' or '`' or '\\'))
            throw Guard.Unprocessable("Il nome contiene caratteri non consentiti.");
        return text;
    }

    /// <summary>
    /// Best-effort display name derived from the subject: control characters and
    /// the characters that break an HTML attribute are stripped instead of
    /// rejected. Bounded to 200 characters, null when nothing usable remains.
    /// </summary>
    public static string? Sanitized(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        var text = new string(value.Trim()
            .Where(x => !char.IsControl(x) && x is not ('<' or '>' or '"' or '\'' or '`' or '\\'))
            .ToArray())
            .Trim();
        if (text.Length == 0)
            return null;
        return text.Length > 200 ? text[..200] : text;
    }
}
