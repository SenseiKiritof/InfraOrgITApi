using System.Text;

namespace InfraOrgIt.Api.Features.Remote;

/// <summary>
/// Bootstrap della console SSH in tmux: la shell sopravvive alla chiusura
/// del WebSocket e il nome di sessione, derivato dall'utente, resta stabile
/// così un nuovo collegamento ritrova la stessa sessione.
/// </summary>
public static class TmuxConsole
{
    public const int MaxSessionLength = 48;

    private const string Prefix = "infraorgit-console-";
    private const string Fallback = "default";

    public static string SessionName(string? username)
    {
        var builder = new StringBuilder();
        foreach (var ch in (username ?? "").ToLowerInvariant())
        {
            var allowed = ch is >= 'a' and <= 'z' or >= '0' and <= '9' or '_' or '-';
            var value = allowed ? ch : '-';
            if (value == '-' && (builder.Length == 0 || builder[^1] == '-'))
                continue;
            builder.Append(value);
        }

        while (builder.Length > 0 && builder[^1] == '-')
            builder.Length--;

        var name = Prefix + (builder.Length == 0 ? Fallback : builder.ToString());
        return name.Length <= MaxSessionLength
            ? name
            : name[..MaxSessionLength].TrimEnd('-');
    }

    public static string Command(string session) =>
        " sh -c 'if command -v tmux >/dev/null 2>&1; then " +
        $"tmux has-session -t {session} 2>/dev/null || tmux new-session -d -s {session}; " +
        $"tmux set-option -g mouse on 2>/dev/null || true; exec tmux attach -t {session}; " +
        "else printf \"\\033[33mtmux non installato: la sessione non sopravvive alla chiusura della console.\\033[0m\\n\"; fi'";
}
