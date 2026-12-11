using InfraOrgIt.Api.Features.Remote;

namespace InfraOrgIt.UnitTests;

public sealed class TmuxConsoleTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("..::--")]
    public void Empty_or_unusable_username_falls_back_to_default(string? username)
    {
        Assert.Equal("infraorgit-console-default-", TmuxConsole.Prefix(username));
    }

    [Theory]
    [InlineData("Mario Rossi", "infraorgit-console-mario-rossi-")]
    [InlineData("mario.rossi", "infraorgit-console-mario-rossi-")]
    [InlineData("DOMAIN\\mario", "infraorgit-console-domain-mario-")]
    [InlineData("mario:rossi", "infraorgit-console-mario-rossi-")]
    [InlineData("José Núñez", "infraorgit-console-jos-n-ez-")]
    [InlineData("a  --  b", "infraorgit-console-a-b-")]
    [InlineData("-mario-", "infraorgit-console-mario-")]
    [InlineData("mario_rossi", "infraorgit-console-mario_rossi-")]
    public void Prefix_is_a_safe_slug_ending_with_a_dash(
        string username,
        string expected) =>
        Assert.Equal(expected, TmuxConsole.Prefix(username));

    [Fact]
    public void Prefix_is_capped_and_ends_with_a_single_dash()
    {
        var prefix = TmuxConsole.Prefix(new string('a', 200));

        Assert.StartsWith("infraorgit-console-", prefix);
        Assert.True(prefix.Length <= 48, $"prefisso lungo {prefix.Length}");
        Assert.EndsWith("a-", prefix);
    }

    [Fact]
    public void Prefix_has_no_quotes_or_spaces()
    {
        var prefix = TmuxConsole.Prefix("ma'rio \"x\" $HOME `id`");

        Assert.DoesNotContain('\'', prefix);
        Assert.DoesNotContain('"', prefix);
        Assert.DoesNotContain(' ', prefix);
        Assert.DoesNotContain('$', prefix);
        Assert.DoesNotContain('`', prefix);
    }

    [Fact]
    public void Bootstrap_starts_with_a_space_for_ignorespace()
    {
        var command = TmuxConsole.Bootstrap("infraorgit-console-mario-", "tok");

        Assert.StartsWith(" ", command);
        Assert.StartsWith(" sh -c '", command);
    }

    [Fact]
    public void Bootstrap_emits_hit_and_miss_markers_with_the_token()
    {
        var command = TmuxConsole.Bootstrap("infraorgit-console-mario-", "tok");

        Assert.Contains("]1337;InfraOrgITTmux=tok=hit", command);
        Assert.Contains("]1337;InfraOrgITTmux=tok=miss", command);
    }

    [Fact]
    public void Bootstrap_never_contains_a_real_escape_byte()
    {
        var command = TmuxConsole.Bootstrap("infraorgit-console-mario-", "tok");

        Assert.Contains("\\033", command);
        Assert.Contains("\\007", command);
        Assert.DoesNotContain('\u001b', command);
        Assert.DoesNotContain('\u0007', command);
    }

    [Fact]
    public void Bootstrap_never_uses_exec()
    {
        var command = TmuxConsole.Bootstrap("infraorgit-console-mario-", "tok");

        Assert.DoesNotContain("exec", command);
    }

    [Fact]
    public void Bootstrap_attaches_by_exact_name()
    {
        var command = TmuxConsole.Bootstrap("infraorgit-console-mario-", "tok");

        Assert.Contains("tmux attach -t \"=$sel\"", command);
    }

    [Fact]
    public void Bootstrap_filters_numeric_sessions_of_the_prefix()
    {
        var command = TmuxConsole.Bootstrap("infraorgit-console-mario-", "tok");

        Assert.Contains("list-sessions -F", command);
        Assert.Contains("[0-9]", command);
        Assert.DoesNotContain("has-session", command);
    }

    [Fact]
    public void Bootstrap_creates_a_session_when_none_attaches()
    {
        var command = TmuxConsole.Bootstrap("infraorgit-console-mario-", "tok");

        Assert.Contains("tmux new-session -d -s \"$sel\"", command);
        Assert.Contains("tmux set-option -g mouse on", command);
        // La prima sessione libera e' -1, mai -0.
        Assert.Contains("n=1; while :;", command);
        Assert.DoesNotContain("n=0;", command);
    }

    [Fact]
    public void Bootstrap_only_quotes_the_whole_script()
    {
        var command = TmuxConsole.Bootstrap("infraorgit-console-mario-", "tok");

        Assert.Equal(2, command.Count(c => c == '\''));
    }
}
