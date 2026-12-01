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
}
