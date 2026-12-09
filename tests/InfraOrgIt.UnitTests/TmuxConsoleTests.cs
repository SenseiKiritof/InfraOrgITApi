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
        Assert.Equal("infraorgit-console-default", TmuxConsole.SessionName(username));
    }

    [Theory]
    [InlineData("Mario Rossi", "infraorgit-console-mario-rossi")]
    [InlineData("mario.rossi", "infraorgit-console-mario-rossi")]
    [InlineData("DOMAIN\\mario", "infraorgit-console-domain-mario")]
    [InlineData("mario:rossi", "infraorgit-console-mario-rossi")]
    [InlineData("José Núñez", "infraorgit-console-jos-n-ez")]
    [InlineData("a  --  b", "infraorgit-console-a-b")]
    [InlineData("-mario-", "infraorgit-console-mario")]
    [InlineData("mario_rossi", "infraorgit-console-mario_rossi")]
    public void Session_name_is_a_safe_slug_with_the_prefix(
        string username,
        string expected) =>
        Assert.Equal(expected, TmuxConsole.SessionName(username));

    [Fact]
    public void Session_name_is_capped()
    {
        var name = TmuxConsole.SessionName(new string('a', 200));

        Assert.StartsWith("infraorgit-console-", name);
        Assert.True(name.Length <= 48, $"nome lungo {name.Length}");
        Assert.EndsWith("a", name);
    }

    [Fact]
    public void Session_name_has_no_quotes_or_spaces()
    {
        var name = TmuxConsole.SessionName("ma'rio \"x\" $HOME `id`");

        Assert.DoesNotContain('\'', name);
        Assert.DoesNotContain('"', name);
        Assert.DoesNotContain(' ', name);
        Assert.DoesNotContain('$', name);
        Assert.DoesNotContain('`', name);
    }

    [Fact]
    public void Command_starts_with_a_space_for_ignorespace()
    {
        var command = TmuxConsole.Command("infraorgit-console-mario");

        Assert.StartsWith(" ", command);
        Assert.StartsWith(" sh -c '", command);
    }

    [Fact]
    public void Command_reattaches_or_creates_the_session_in_tmux()
    {
        var command = TmuxConsole.Command("infraorgit-console-mario");

        Assert.Contains("command -v tmux", command);
        Assert.Contains("tmux has-session -t infraorgit-console-mario", command);
        Assert.Contains("tmux new-session -d -s infraorgit-console-mario", command);
        Assert.Contains("tmux set-option -g mouse on", command);
        Assert.Contains("exec tmux attach -t infraorgit-console-mario", command);
        Assert.EndsWith("; fi'", command);
    }

    [Fact]
    public void Command_warns_when_tmux_is_missing()
    {
        var command = TmuxConsole.Command("infraorgit-console-mario");

        Assert.Contains("tmux non installato", command);
        Assert.Contains("\\033[33m", command);
        Assert.Contains("\\033[0m", command);
    }

    [Fact]
    public void Command_only_quotes_the_whole_script()
    {
        var command = TmuxConsole.Command("infraorgit-console-mario");

        Assert.Equal(2, command.Count(c => c == '\''));
    }
}
