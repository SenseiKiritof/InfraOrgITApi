using System.Net;
using System.Text;
using InfraOrgIt.Api.Features.Haproxy;
using InfraOrgIt.Api.Infrastructure.Persistence.Entities;

namespace InfraOrgIt.UnitTests;

/// <summary>
/// A bind may point at a certificate file that lives outside the directory the
/// Data Plane API manages. The storage endpoints can only act on their own
/// directory, so telling the two apart is what lets the tab answer with a real
/// reason instead of a 404 or a 500.
/// </summary>
public sealed class HaproxyCertificateStorageTests
{
    [Fact]
    public async Task Lists_only_the_files_the_data_plane_api_manages()
    {
        var handler = new Handler(new Dictionary<string, string>
        {
            ["/v3/info"] = """{"api":{"version":"v3.0"}}""",
            ["/v3/services/haproxy/storage/ssl_certificates"] = """
                [
                  {"storage_name":"managed.pem","file":"/etc/haproxy/ssl/managed.pem"},
                  {"storage_name":"other.pem","file":"/etc/haproxy/ssl/other.pem"}
                ]
                """
        });
        using var http = new HttpClient(handler)
        {
            BaseAddress = new Uri("http://haproxy.local/")
        };
        var instance = new HaproxyInstance
        {
            BaseUrl = "http://haproxy.local",
            ApiVersion = "v3"
        };
        await using var client = new HaproxyClient(http, instance);

        var managed = await client.ListManagedCertificatesAsync(
            CancellationToken.None);

        Assert.Equal(2, managed.Count);
        Assert.Equal("/etc/haproxy/ssl/managed.pem", managed["managed.pem"]);
        Assert.False(managed.ContainsKey("external.pem"));
    }

    [Fact]
    public async Task An_empty_storage_lists_nothing()
    {
        var handler = new Handler(new Dictionary<string, string>
        {
            ["/v3/info"] = """{"api":{"version":"v3.0"}}""",
            ["/v3/services/haproxy/storage/ssl_certificates"] = "[]"
        });
        using var http = new HttpClient(handler)
        {
            BaseAddress = new Uri("http://haproxy.local/")
        };
        var instance = new HaproxyInstance
        {
            BaseUrl = "http://haproxy.local",
            ApiVersion = "v3"
        };
        await using var client = new HaproxyClient(http, instance);

        Assert.Empty(await client.ListManagedCertificatesAsync(
            CancellationToken.None));
    }

    [Theory]
    [InlineData("""bind :8443 ssl crt /etc/haproxy/certs/x.pem""",
        "/etc/haproxy/certs/x.pem")]
    [InlineData("""    bind :443 ssl crt /etc/haproxy/ssl/x.pem alpn h2""",
        "/etc/haproxy/ssl/x.pem")]
    [InlineData("""  ssl crt /a/x.pem /b/x.pem""", "/a/x.pem,/b/x.pem")]
    public void Reads_the_paths_the_configuration_uses_for_a_name(
        string line, string expected)
    {
        var raw = $"global\ndefaults\n{line}\n";

        var paths = HaproxyEndpoints.ReferencedCertificatePaths(raw, "x.pem");

        Assert.Equal(expected, string.Join(",", paths));
    }

    [Fact]
    public void Ignores_commented_lines_and_other_certificates()
    {
        const string raw = """
            global
            # bind :443 ssl crt /etc/haproxy/certs/x.pem
            bind :8443 ssl crt /etc/haproxy/ssl/y.pem
            """;

        Assert.Empty(HaproxyEndpoints.ReferencedCertificatePaths(raw, "x.pem"));
        Assert.Single(
            HaproxyEndpoints.ReferencedCertificatePaths(raw, "y.pem"));
    }


    // --- directory operands -------------------------------------------------

    [Theory]
    // A directory operand covers the files directly inside it.
    [InlineData("bind :443 ssl crt /etc/haproxy/ssl/",
        "/etc/haproxy/ssl/x.pem", true)]
    [InlineData("bind :443 ssl crt /etc/haproxy/ssl/",
        "/etc/haproxy/certs/x.pem", false)]
    // A file operand covers only itself.
    [InlineData("bind :443 ssl crt /etc/haproxy/ssl/x.pem",
        "/etc/haproxy/ssl/x.pem", true)]
    [InlineData("bind :443 ssl crt /etc/haproxy/ssl/other.pem",
        "/etc/haproxy/ssl/x.pem", false)]
    // A crt-list names its certificates internally: unresolved, so it covers.
    [InlineData("bind :443 ssl crt-list /etc/haproxy/certs/list.txt", null, true)]
    public void An_operand_covers_the_certificate_only_when_it_reaches_it(
        string line, string? fullPath, bool expected)
    {
        var raw = $"global\ndefaults\n{line}\n";

        var paths = HaproxyEndpoints.ReferencedCertificatePaths(
            raw, "x.pem", fullPath);

        Assert.Equal(expected, paths.Count > 0);
    }

    [Fact]
    public void A_directory_operand_covers_a_file_inside_it_and_nothing_outside()
    {
        const string raw = """
            global
            frontend fe
                bind :443 ssl crt /etc/haproxy/ssl/
            """;

        Assert.Single(HaproxyEndpoints.ReferencedCertificatePaths(
            raw, "inside.pem", "/etc/haproxy/ssl/inside.pem"));
        Assert.Empty(HaproxyEndpoints.ReferencedCertificatePaths(
            raw, "outside.pem", "/etc/haproxy/certs/outside.pem"));
    }

    [Fact]
    public void A_directory_operand_covers_the_name_when_the_full_path_is_unknown()
    {
        const string raw = """
            global
            frontend fe
                bind :443 ssl crt /etc/haproxy/ssl/
            """;

        // Deleting without knowing where the file lives must be conservative:
        // refusing is recoverable, a broken frontend is not.
        Assert.True(HaproxyEndpoints.ReferencesCertificate(raw, "unknown.pem"));
    }

    [Fact]
    public void A_crt_list_covers_any_name()
    {
        const string raw = """
            global
            frontend fe
                bind :443 ssl crt-list /etc/haproxy/certs/list.txt
            """;

        Assert.True(HaproxyEndpoints.ReferencesCertificate(raw, "x.pem"));
        Assert.Single(HaproxyEndpoints.ReferencedCertificatePaths(raw, "x.pem"));
    }

    [Fact]
    public void A_file_operand_covers_only_its_own_name()
    {
        const string raw = """
            global
            frontend fe
                bind :443 ssl crt /etc/haproxy/ssl/onestep.pem
            """;

        Assert.True(HaproxyEndpoints.ReferencesCertificate(raw, "onestep.pem"));
        Assert.False(HaproxyEndpoints.ReferencesCertificate(raw, "other.pem"));
    }

    [Fact]
    public void An_inline_comment_does_not_hide_the_operand()
    {
        const string raw = """
            global
            frontend fe
                bind :443 ssl crt /etc/haproxy/ssl/  # managed directory
            """;

        Assert.True(HaproxyEndpoints.ReferencesCertificate(
            raw, "x.pem", "/etc/haproxy/ssl/x.pem"));
    }

    private sealed class Handler(Dictionary<string, string> responses)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var path = request.RequestUri?.AbsolutePath ?? "";
            if (!responses.TryGetValue(path, out var body))
                return Task.FromResult(
                    new HttpResponseMessage(HttpStatusCode.NotFound));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            });
        }
    }
}
