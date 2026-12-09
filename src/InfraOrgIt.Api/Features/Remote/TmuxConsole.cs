using System.Text;

namespace InfraOrgIt.Api.Features.Remote;

/// <summary>
/// Bootstrap della console SSH in tmux: la shell sopravvive alla chiusura
/// del WebSocket. Il prefisso di sessione, derivato dall'utente, è comune a
/// tutte le sessioni numerate dello stesso utente; l'output della shell emette
/// marker escape (hit/miss) che l'API usa per sapere se tmux è attivo.
/// </summary>
public static class TmuxConsole
{
    public const int MaxPrefixLength = 48;

    public const string SessionPrefix = "infraorgit-console-";
    private const string Fallback = "default";

    public static string Prefix(string? username)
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

        var slug = builder.Length == 0 ? Fallback : builder.ToString();
        var maxSlug = MaxPrefixLength - SessionPrefix.Length - 1; // '-' finale
        if (slug.Length > maxSlug)
            slug = slug[..maxSlug].TrimEnd('-');
        return SessionPrefix + slug + "-";
    }

    /// <summary>
    /// Comando POSIX digitato nella shell: inizia con uno spazio (ignorespace),
    /// avvia o riaggancia una sessione tmux numerata per il prefisso dato e
    /// stampa marker ESC reali (hit prima dell'attach, miss quando l'attach
    /// ritorna). Il testo del comando contiene <c>\033</c> letterale, mai un
    /// ESC reale, così l'echo non viene scambiato per un marker.
    /// </summary>
    public static string Bootstrap(string prefix, string markerToken)
    {
        const string esc = "\\033";
        const string bel = "\\007";
        var marker = "]1337;InfraOrgITTmux=" + markerToken;

        var builder = new StringBuilder();
        builder.Append(" sh -c '");
        builder.Append("if command -v tmux >/dev/null 2>&1; then ");
        builder.Append("p=").Append(prefix).Append("; ");
        builder.Append("list=$(tmux list-sessions -F \"#{session_attached} #{session_name}\" 2>/dev/null || true); ");
        builder.Append("used=; best=; bestn=; ");
        builder.Append("while IFS=\" \" read -r att nm; do ");
        builder.Append("[ -n \"$nm\" ] || continue; ");
        builder.Append("case \"$nm\" in \"$p\"[0-9]*) ;; *) continue ;; esac; ");
        builder.Append("s=${nm#\"$p\"}; ");
        builder.Append("case \"$s\" in \"\"|*[!0-9]*) continue ;; esac; ");
        builder.Append("used=\"$used $s\"; ");
        builder.Append("if [ \"$att\" = 0 ]; then ");
        builder.Append("if [ -z \"$bestn\" ] || [ \"$s\" -lt \"$bestn\" ]; then bestn=\"$s\"; best=\"$nm\"; fi; ");
        builder.Append("fi; ");
        builder.Append("done <<INFRAORGITCONSOLE\n");
        builder.Append("$list\n");
        builder.Append("INFRAORGITCONSOLE\n");
        builder.Append("if [ -n \"$best\" ]; then sel=\"$best\"; else ");
        builder.Append("n=1; while :; do case \" $used \" in *\" $n \"*) n=$((n+1));; *) break;; esac; done; ");
        builder.Append("sel=\"$p$n\"; tmux new-session -d -s \"$sel\" 2>/dev/null || true; fi; ");
        builder.Append("tmux set-option -g mouse on 2>/dev/null || true; ");
        builder.Append("printf \"").Append(esc).Append(marker).Append("=hit").Append(bel).Append("\"; ");
        builder.Append("tmux attach -t \"=$sel\"; ");
        builder.Append("printf \"").Append(esc).Append(marker).Append("=miss").Append(bel).Append("\"; ");
        builder.Append("else ");
        builder.Append("printf \"").Append(esc).Append(marker).Append("=miss").Append(bel).Append("\"; ");
        builder.Append("printf \"").Append(esc)
            .Append("[33mtmux non installato: la sessione non sopravvive alla chiusura della console.")
            .Append(esc).Append("[0m\\n\"; ");
        builder.Append("fi'");
        return builder.ToString();
    }
}
