using InfraOrgIt.Api.Features.Haproxy;

namespace InfraOrgIt.UnitTests;

public sealed class HaproxyConfigPatchTests
{
    [Fact]
    public void Replaces_only_the_named_listen_block()
    {
        const string raw = """
            global
              daemon
            listen tcp_in
              bind :9000
              server s1 10.0.0.1:80
            frontend fe
              bind :443
            """;
        const string block = """
            listen tcp_in
              bind :9001
              server s2 10.0.0.2:80
            """;
        var patched = HaproxyConfigPatch.ReplaceListen(raw, "tcp_in", block);
        Assert.NotNull(patched);
        Assert.Contains("bind :9001", patched);
        Assert.Contains("server s2", patched);
        Assert.Contains("frontend fe", patched);
        Assert.DoesNotContain("bind :9000", patched);
    }

    [Fact]
    public void Returns_null_for_a_missing_listen()
    {
        Assert.Null(HaproxyConfigPatch.ReplaceListen(
            "frontend fe\n  bind :443\n", "tcp_in", "listen tcp_in\n"));
    }
}
