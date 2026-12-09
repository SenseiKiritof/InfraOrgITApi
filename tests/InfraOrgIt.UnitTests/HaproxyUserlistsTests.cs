using InfraOrgIt.Api.BuildingBlocks.Errors;
using InfraOrgIt.Api.Features.Haproxy;

namespace InfraOrgIt.UnitTests;

public sealed class HaproxyUserlistsTests
{
    private const string Raw =
        "global\n" +
        "    maxconn 4096\n" +
        "\n" +
        "userlist admins\n" +
        "    user alice password $2y$12$abcdefghijklmnop\n" +
        "    user bob insecure-password cleartext # managed\n" +
        "\n" +
        "userlist ops\n" +
        "    user carol password $2y$12$zzzzzzzzzzzzzzzz\n" +
        "\n" +
        "frontend fe_https\n" +
        "    bind *:443\n" +
        "    user alice password outside-userlist\n";

    private const string Masked =
        "global\n" +
        "    maxconn 4096\n" +
        "\n" +
        "userlist admins\n" +
        "    user alice password ********\n" +
        "    user bob insecure-password ******** # managed\n" +
        "\n" +
        "userlist ops\n" +
        "    user carol password ********\n" +
        "\n" +
        "frontend fe_https\n" +
        "    bind *:443\n" +
        "    user alice password outside-userlist\n";

    [Fact]
    public void Mask_replaces_hashes_only_inside_userlists()
    {
        Assert.Equal(Masked, HaproxyUserlists.Mask(Raw));
    }

    [Fact]
    public void Mask_preserves_crlf_line_endings()
    {
        var crlf = Raw.Replace("\n", "\r\n", StringComparison.Ordinal);

        var masked = HaproxyUserlists.Mask(crlf);

        Assert.Contains("user alice password ********\r\n", masked,
            StringComparison.Ordinal);
        Assert.DoesNotContain("$2y$12$", masked, StringComparison.Ordinal);
        Assert.Equal(crlf, HaproxyUserlists.Restore(masked, crlf));
    }

    [Fact]
    public void Restore_replaces_marker_with_current_value()
    {
        Assert.Equal(Raw, HaproxyUserlists.Restore(Masked, Raw));
    }

    [Fact]
    public void Restore_keeps_a_new_plaintext_password()
    {
        var edited = Masked.Replace(
            "user carol password ********",
            "user carol password brand-new",
            StringComparison.Ordinal);

        var restored = HaproxyUserlists.Restore(edited, Raw);

        Assert.Contains("user carol password brand-new\n", restored,
            StringComparison.Ordinal);
        Assert.Contains("user alice password $2y$12$abcdefghijklmnop\n",
            restored, StringComparison.Ordinal);
    }

    [Fact]
    public void Restore_rejects_marker_without_match()
    {
        const string stray =
            "userlist admins\n    user nobody password ********\n";

        var exception = Assert.Throws<ApiException>(
            () => HaproxyUserlists.Restore(stray, Raw));

        Assert.Equal(422, exception.StatusCode);
        Assert.Contains("Password mascherata", exception.Message);
    }

    [Fact]
    public void Restore_ignores_lines_outside_userlists()
    {
        const string frontend =
            "frontend fe_https\n    user x password ********\n";

        Assert.Equal(frontend, HaproxyUserlists.Restore(frontend, Raw));
    }
}
