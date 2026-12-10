using InfraOrgIt.Api.Features.Haproxy;

namespace InfraOrgIt.UnitTests;

public sealed class HaproxyConfigWarningsTests
{
    [Fact]
    public void Reports_multiple_defaults_without_from()
    {
        const string raw = """
            defaults
              mode http
            defaults
              mode tcp
            frontend fe
              default_backend be
            backend be
              server s1 127.0.0.1:80
            """;
        var warnings = HaproxyConfigWarnings.Analyze(raw, raw, [], DateTime.UtcNow);
        Assert.Contains("multiple-defaults", warnings);
    }

    [Fact]
    public void Reports_unused_backends_and_missing_servers()
    {
        const string raw = """
            frontend fe
              default_backend be_used
            backend be_used
              server s1 127.0.0.1:80
            backend be_unused
              balance roundrobin
            """;
        var warnings = HaproxyConfigWarnings.Analyze(raw, raw, [], DateTime.UtcNow);
        Assert.Contains("unused-backends", warnings);
        Assert.Contains("missing-servers", warnings);
    }

    [Fact]
    public void Reports_changed_binds_and_expiring_certificates()
    {
        const string before = """
            frontend fe
              bind :443 ssl crt /etc/a.pem
            """;
        const string after = """
            frontend fe
              bind :8443 ssl crt /etc/a.pem
            """;
        var warnings = HaproxyConfigWarnings.Analyze(
            before, after, [DateTime.UtcNow.AddDays(5)], DateTime.UtcNow);
        Assert.Contains("changed-binds", warnings);
        Assert.Contains("certificate-expiring-7", warnings);
        Assert.Contains("certificate-expiring-30", warnings);
        Assert.Contains("reload", warnings);
    }

    [Fact]
    public void No_warning_for_identical_raw_without_certificates()
    {
        const string raw = """
            frontend fe
              default_backend be
            backend be
              server s1 127.0.0.1:80
            """;
        Assert.Empty(HaproxyConfigWarnings.Analyze(raw, raw, [], DateTime.UtcNow));
    }
}
