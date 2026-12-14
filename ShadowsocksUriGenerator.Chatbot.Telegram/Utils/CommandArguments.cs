using System.Text;

namespace ShadowsocksUriGenerator.Chatbot.Telegram.Utils;

public static class CommandArguments
{
    /// <summary>
    /// Splits command arguments on unquoted whitespace. Double quotes group words,
    /// and a doubled quote inside a quoted section represents one literal quote.
    /// </summary>
    public static bool TryTokenize(string? argument, out List<string> tokens, out string? error)
    {
        tokens = [];
        error = null;
        if (string.IsNullOrWhiteSpace(argument))
            return true;

        var current = new StringBuilder();
        bool quoted = false;
        bool hasToken = false;
        for (int i = 0; i < argument.Length; i++)
        {
            char c = argument[i];
            if (c == '"')
            {
                if (quoted && i + 1 < argument.Length && argument[i + 1] == '"')
                {
                    current.Append('"');
                    hasToken = true;
                    i++;
                    continue;
                }
                quoted = !quoted;
                hasToken = true;
                continue;
            }
            if (!quoted && char.IsWhiteSpace(c))
            {
                if (hasToken)
                {
                    tokens.Add(current.ToString());
                    current.Clear();
                    hasToken = false;
                }
                continue;
            }
            current.Append(c);
            hasToken = true;
        }
        if (quoted)
        {
            error = "Unbalanced quotes in command arguments.";
            return false;
        }
        if (hasToken)
            tokens.Add(current.ToString());
        return true;
    }
}
