using InfraOrgIt.Api.BuildingBlocks.Errors;
using InfraOrgIt.Api.Features.Certificates;
using Microsoft.AspNetCore.Http;

namespace InfraOrgIt.UnitTests;

/// <summary>
/// Certificate display name: bounded, trimmed and free of the characters that
/// would break an HTML attribute or inject a control sequence.
/// </summary>
public sealed class CertificateNamesTests
{
    [Fact]
    public void Plain_name_is_trimmed_and_kept()
    {
        Assert.Equal("Test wildcard *.example",
            CertificateNames.Optional("  Test wildcard *.example  "));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Missing_name_is_null(string? value)
    {
        Assert.Null(CertificateNames.Optional(value));
    }

    [Theory]
    [InlineData("<img src=x onerror=alert(1)>")]
    [InlineData("Nome \"quotato\"")]
    [InlineData("Nome 'apice'")]
    [InlineData("back\\slash")]
    [InlineData("back`tick")]
    [InlineData("riga\nnuova")]
    [InlineData("tab\tqui")]
    [InlineData("controllo\u0007bell")]
    [InlineData("escape\u001b[31m")]
    public void Dangerous_characters_are_rejected(string value)
    {
        var exception = Assert.Throws<ApiException>(
            () => CertificateNames.Optional(value));
        Assert.Equal(StatusCodes.Status422UnprocessableEntity, exception.StatusCode);
        Assert.Equal("Il nome contiene caratteri non consentiti.", exception.Message);
    }

    [Fact]
    public void Name_over_two_hundred_characters_is_rejected()
    {
        var exception = Assert.Throws<ApiException>(
            () => CertificateNames.Optional(new string('a', 201)));
        Assert.Equal(StatusCodes.Status422UnprocessableEntity, exception.StatusCode);
    }

    [Fact]
    public void Sanitized_strips_the_forbidden_characters()
    {
        Assert.Equal("img src=x onerror=1host",
            CertificateNames.Sanitized("<img src=x onerror=1>host"));
    }

    [Fact]
    public void Sanitized_returns_null_when_only_forbidden_characters_remain()
    {
        Assert.Null(CertificateNames.Sanitized("< > \" ' ` \\"));
        Assert.Null(CertificateNames.Sanitized("   "));
        Assert.Null(CertificateNames.Sanitized(null));
    }

    [Fact]
    public void Sanitized_truncates_to_two_hundred_characters()
    {
        Assert.Equal(200, CertificateNames.Sanitized(new string('a', 250))!.Length);
    }

    [Fact]
    public void Sanitized_keeps_plain_text_unchanged()
    {
        Assert.Equal("Test wildcard *.example",
            CertificateNames.Sanitized("Test wildcard *.example"));
    }
}
