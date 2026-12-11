namespace InfraOrgIt.Api.Features.Certificates;

/// <summary>Expiry thresholds shared by the certificate catalog and HAProxy view.</summary>
public static class CertificateExpiry
{
    public const int WarningDays = 30;
    public const int CriticalDays = 7;

    public static bool Within(DateTime? notAfter, DateTime now, int days) =>
        notAfter is DateTime value &&
        value <= now.AddDays(days);
}
