using Microsoft.AspNetCore.Http;

namespace InfraOrgIt.Api.BuildingBlocks.Http;

/// <summary>
/// Response hardening headers shared by the request pipeline and the exception
/// handler. The exception handler writes its own response, so it must re-apply
/// them after the pipeline has been reset.
/// </summary>
public static class SecurityHeaders
{
    public const string PermissionsPolicy =
        "camera=(), microphone=(), geolocation=(), payment=(), usb=()";

    private const string SpaContentSecurityPolicy =
        "default-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; " +
        "font-src 'self' data:; connect-src 'self'; frame-ancestors 'none'; " +
        "base-uri 'self'; form-action 'self'";

    private const string ApiContentSecurityPolicy =
        "default-src 'none'; frame-ancestors 'none'; base-uri 'none'";

    public static void Apply(HttpResponse response, bool spa)
    {
        var headers = response.Headers;
        headers["X-Content-Type-Options"] = "nosniff";
        headers["Referrer-Policy"] = "no-referrer";
        headers["X-Frame-Options"] = "DENY";
        headers["Permissions-Policy"] = PermissionsPolicy;
        headers["Content-Security-Policy"] =
            spa ? SpaContentSecurityPolicy : ApiContentSecurityPolicy;
        if (response.HttpContext.Request.IsHttps)
            headers["Strict-Transport-Security"] =
                "max-age=31536000; includeSubDomains";
    }
}
