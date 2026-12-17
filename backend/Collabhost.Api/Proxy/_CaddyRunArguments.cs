using System.Text;

namespace Collabhost.Api.Proxy;

// Removes the `caddy run` arguments that replace the configuration or the environment Collabhost
// gives the proxy: --resume (shorthand -r), --envfile, a bare --, after which the --config
// Collabhost appends would be a plain word rather than a flag, and a value-taking flag left last,
// which would take that --config as its value. Written against `caddy run`'s whole flag set
// (Caddy's cmd/commands.go, v2.11.9): --config/-c, --adapter/-a, --envfile, --pidfile and
// --pingback take a value; --environ/-e, --resume/-r and --watch/-w don't. pflag accepts:
//   --resume, --resume=<bool>                      a boolean long flag
//   --envfile <path>, --envfile=<path>             a string-slice long flag with no shorthand
//   -r, and -r inside a cluster of shorthands      e.g. -er, -rw, -rc <path>, -rc<path>
// In a cluster, boolean shorthands (-e, -r, -w) combine, and a shorthand that takes a value
// (-c, -a) takes the rest of the cluster or, when nothing follows it, the next argument.
//
// The decision is made on the arguments the proxy will receive, not on the text. The text is
// split the way the proxy's argument list is built from it: on Windows the runner hands it to
// CreateProcess unchanged and the proxy, a Go program, splits it with Go's parser; on Linux and
// macOS .NET splits ProcessStartInfo.Arguments. Both remove quotes and read backslashes before a
// quote, so "--resume" and --res""ume are both --resume. The kept arguments are then written back
// in a form both parsers read the same way, so the proxy receives exactly the list checked here
// even where the operator's text was ambiguous, and an unclosed quote can't swallow the --config
// Collabhost appends after it.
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

    public static string StripConfigOverrides(string arguments, out List<string> stripped) =>
        StripConfigOverrides
        (
            arguments,
            OperatingSystem.IsWindows() ? CommandLineGrammar.Windows : CommandLineGrammar.Unix,
            out stripped
        );

    public static string StripConfigOverrides(string arguments, CommandLineGrammar grammar, out List<string> stripped)
    {
        ArgumentNullException.ThrowIfNull(arguments);

        stripped = [];

        var tokens = Split(arguments, grammar);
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

            // Everything after a bare -- is a plain word to pflag, the appended --config included.
            if (token is "--")
            {
                stripped.Add(token);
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

        // A value-taking flag or shorthand left last would take the --config Collabhost appends
        // as its value, and the proxy would start without Collabhost's configuration.
        if (takesValue)
        {
            DropDanglingValueFlag(kept, stripped);
        }

        return string.Join(' ', kept.Select(Quote));
    }

    // Removes the value-taking flag at the end of kept: a long flag whole, a shorthand from the
    // end of its cluster, keeping the boolean shorthands before it.
    private static void DropDanglingValueFlag(List<string> kept, List<string> stripped)
    {
        var last = kept[^1];

        kept.RemoveAt(kept.Count - 1);

        if (last.StartsWith("--", StringComparison.Ordinal))
        {
            stripped.Add(last);

            return;
        }

        stripped.Add("-" + last[^1]);

        if (last.Length > 2)
        {
            kept.Add(last[..^1]);
        }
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

    // The argument list the proxy receives from this text. Both parsers split on spaces and tabs
    // outside quotes, toggle quoting on an unescaped ", and read a run of backslashes literally
    // unless a quote follows it, when each pair is one backslash and an odd one escapes the quote.
    // They differ only on "" inside quotes: both read a literal ", then Go (its "prior to 2008"
    // rule, os/exec_windows.go) leaves the quoted span and .NET (Process.Unix.cs) stays in it.
    internal static List<string> Split(string arguments, CommandLineGrammar grammar)
    {
        var result = new List<string>();
        var index = 0;

        while (index < arguments.Length)
        {
            if (arguments[index] is ' ' or '\t')
            {
                index++;
                continue;
            }

            result.Add(ReadArgument(arguments, ref index, grammar));
        }

        return result;
    }

    private static string ReadArgument(string arguments, ref int index, CommandLineGrammar grammar)
    {
        var argument = new StringBuilder();
        var quoted = false;
        var backslashes = 0;

        while (index < arguments.Length)
        {
            var character = arguments[index];

            if (character == '\\')
            {
                backslashes++;
                index++;
                continue;
            }

            if (character == '"')
            {
                argument.Append('\\', backslashes / 2);

                var escaped = backslashes % 2 == 1;

                backslashes = 0;

                if (escaped)
                {
                    argument.Append('"');
                    index++;
                    continue;
                }

                if (quoted && index + 1 < arguments.Length && arguments[index + 1] == '"')
                {
                    argument.Append('"');
                    index += 2;
                    quoted = grammar == CommandLineGrammar.Unix;
                    continue;
                }

                quoted = !quoted;
                index++;
                continue;
            }

            argument.Append('\\', backslashes);
            backslashes = 0;

            if (character is ' ' or '\t' && !quoted)
            {
                index++;

                return argument.ToString();
            }

            argument.Append(character);
            index++;
        }

        argument.Append('\\', backslashes);

        return argument.ToString();
    }

    // Writes one argument so both parsers read it back unchanged: bare when it holds no space, tab
    // or quote (backslashes are then literal to both), otherwise quoted, with each quote escaped and
    // the backslashes before a quote, or before the closing quote, doubled. It never writes "" inside
    // quotes, the one form the two parsers read differently.
    private static string Quote(string argument)
    {
        if (argument.Length > 0 && argument.AsSpan().IndexOfAny(' ', '\t', '"') < 0)
        {
            return argument;
        }

        var quoted = new StringBuilder("\"");
        var backslashes = 0;

        foreach (var character in argument)
        {
            if (character == '\\')
            {
                backslashes++;
                continue;
            }

            if (character == '"')
            {
                quoted.Append('\\', (backslashes * 2) + 1);
            }
            else
            {
                quoted.Append('\\', backslashes);
            }

            quoted.Append(character);
            backslashes = 0;
        }

        quoted.Append('\\', backslashes * 2);
        quoted.Append('"');

        return quoted.ToString();
    }
}

// Whose rules split the proxy's argument text: Windows, the proxy's own Go parser; Linux and
// macOS, .NET's split of ProcessStartInfo.Arguments.
internal enum CommandLineGrammar
{
    Windows,
    Unix
}
