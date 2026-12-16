using System.Text;

namespace Collabhost.Api.Proxy;

// Removes the `caddy run` flags that replace the configuration or the environment Collabhost
// gives the proxy: --resume (shorthand -r) and --envfile. Written against `caddy run`'s flag set
// (Caddy's cmd/commands.go, v2.11.9), parsed by pflag, which accepts:
//   --resume, --resume=<bool>                      a boolean long flag
//   --envfile <path>, --envfile=<path>             a string-slice long flag with no shorthand
//   -r, and -r inside a cluster of shorthands      e.g. -er, -rw, -rc <path>, -rc<path>
// In a cluster, boolean shorthands (-e, -r, -w) combine, and a shorthand that takes a value
// (-c, -a) takes the rest of the cluster or, when nothing follows it, the next argument.
//
// Arguments are split as the runners split them: on whitespace, with double quotes grouping.
// Text outside a stripped flag is kept as written.
internal static class CaddyRunArguments
{
    private const char _resumeShorthand = 'r';

    // `caddy run`'s shorthands that take a value: -c (--config) and -a (--adapter).
    private static readonly HashSet<char> _valueShorthands = ['c', 'a'];

    // `caddy run`'s other long flags that take a value, written without `=`.
    private static readonly HashSet<string> _valueLongFlags =
    [
        "--config",
        "--adapter",
        "--pidfile",
        "--pingback"
    ];

    public static string StripConfigOverrides(string arguments, out List<string> stripped)
    {
        ArgumentNullException.ThrowIfNull(arguments);

        stripped = [];

        var tokens = Tokenize(arguments);
        var kept = new List<string>(tokens.Count);
        var takesValue = false;
        var dropsValue = false;

        foreach (var token in tokens)
        {
            // The value of the --envfile just stripped.
            if (dropsValue)
            {
                dropsValue = false;
                stripped[^1] += " " + token;
                continue;
            }

            // The value of a value-taking flag or shorthand just kept.
            if (takesValue)
            {
                takesValue = false;
                kept.Add(token);
                continue;
            }

            if (token is "--resume" || token.StartsWith("--resume=", StringComparison.Ordinal))
            {
                stripped.Add(token);
                continue;
            }

            if (token is "--envfile")
            {
                stripped.Add(token);
                dropsValue = true;
                continue;
            }

            if (token.StartsWith("--envfile=", StringComparison.Ordinal))
            {
                stripped.Add(token);
                continue;
            }

            if (_valueLongFlags.Contains(token))
            {
                // The next argument is this flag's value, whatever it looks like.
                takesValue = true;
                kept.Add(token);
                continue;
            }

            if (token.Length > 1 && token[0] == '-' && token[1] != '-')
            {
                var cluster = StripResumeShorthand(token, out var removed, out takesValue);

                if (removed)
                {
                    stripped.Add("-r");
                }

                if (cluster is not null)
                {
                    kept.Add(cluster);
                }

                continue;
            }

            kept.Add(token);
        }

        return stripped.Count == 0 ? arguments : string.Join(' ', kept);
    }

    // Returns the cluster without its -r, or null when nothing is left of it. takesValue is
    // true when the cluster ends in a value-taking shorthand with no value attached, so the
    // next argument is that shorthand's value and must be kept whatever it looks like.
    private static string? StripResumeShorthand(string token, out bool removed, out bool takesValue)
    {
        removed = false;
        takesValue = false;

        var result = new StringBuilder("-");

        for (var position = 1; position < token.Length; position++)
        {
            var shorthand = token[position];

            // pflag reads `-r=false` as -r with a value; the whole remainder belongs to -r.
            if (shorthand == '=')
            {
                result.Append(token, position, token.Length - position);
                break;
            }

            if (shorthand == _resumeShorthand)
            {
                removed = true;

                if (position + 1 < token.Length && token[position + 1] == '=')
                {
                    // -r=<bool>: drop the value with the flag.
                    break;
                }

                continue;
            }

            result.Append(shorthand);

            if (_valueShorthands.Contains(shorthand))
            {
                // The rest of the cluster is this shorthand's value, kept as written.
                if (position + 1 < token.Length)
                {
                    result.Append(token, position + 1, token.Length - position - 1);
                }
                else
                {
                    takesValue = true;
                }

                break;
            }
        }

        return result.Length > 1 ? result.ToString() : null;
    }

    // Splits on whitespace, keeping a double-quoted span (quotes included) inside its token.
    private static List<string> Tokenize(string arguments)
    {
        var tokens = new List<string>();
        var current = new StringBuilder();
        var quoted = false;

        foreach (var character in arguments)
        {
            if (character == '"')
            {
                quoted = !quoted;
                current.Append(character);
                continue;
            }

            if (char.IsWhiteSpace(character) && !quoted)
            {
                if (current.Length > 0)
                {
                    tokens.Add(current.ToString());
                    current.Clear();
                }

                continue;
            }

            current.Append(character);
        }

        if (current.Length > 0)
        {
            tokens.Add(current.ToString());
        }

        return tokens;
    }
}
