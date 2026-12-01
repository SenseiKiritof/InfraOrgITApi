using InfraOrgIt.Api.BuildingBlocks.Errors;
using InfraOrgIt.Api.Features.Certificates;
using Microsoft.AspNetCore.Http;

namespace InfraOrgIt.UnitTests;

public sealed class AcmeEndpointPolicyTests
{
    [Fact]
    public void Rejects_a_non_https_directory_unless_allowed()
    {
        var strict = new AcmeOptions();

        var error = Assert.Throws<ApiException>(
            () => AcmeEndpointPolicy.EnsureDirectoryUrl("http://acme.example/directory", strict));
        Assert.Equal(StatusCodes.Status422UnprocessableEntity, error.StatusCode);

        var lenient = new AcmeOptions { AllowInsecureDirectory = true };
        AcmeEndpointPolicy.EnsureDirectoryUrl("http://acme.example/directory", lenient);
        AcmeEndpointPolicy.EnsureDirectoryUrl("https://acme.example/directory", strict);
    }

    [Fact]
    public void Enforces_the_directory_host_allowlist()
    {
        var options = new AcmeOptions { AllowedDirectoryHosts = ["acme.example"] };

        AcmeEndpointPolicy.EnsureDirectoryUrl("https://acme.example/directory", options);
        Assert.Throws<ApiException>(
            () => AcmeEndpointPolicy.EnsureDirectoryUrl("https://other.example/directory", options));
    }

    [Fact]
    public void Rejects_a_non_https_webhook_unless_allowed()
    {
        var strict = new AcmeOptions();

        Assert.Throws<ApiException>(
            () => AcmeEndpointPolicy.EnsureWebhookUrl("http://hooks.example/publish", strict));

        var lenient = new AcmeOptions { AllowInsecureWebhook = true };
        AcmeEndpointPolicy.EnsureWebhookUrl("http://hooks.example/publish", lenient);
    }

    [Fact]
    public void Enforces_the_webhook_host_allowlist()
    {
        var options = new AcmeOptions { AllowedWebhookHosts = ["hooks.example"] };

        AcmeEndpointPolicy.EnsureWebhookUrl("https://hooks.example/publish", options);
        Assert.Throws<ApiException>(
            () => AcmeEndpointPolicy.EnsureWebhookUrl("https://other.example/publish", options));
    }

    [Theory]
    [InlineData("admin@example.com", true)]
    [InlineData("a@b.co", true)]
    [InlineData("admin.example.com", false)]
    [InlineData("admin@example", false)]
    [InlineData("a@b@example.com", false)]
    [InlineData("admin @example.com", false)]
    public void Validates_the_contact_email(string email, bool valid)
    {
        Assert.Equal(valid, AcmeOrderService.IsValidEmail(email));
    }
}
