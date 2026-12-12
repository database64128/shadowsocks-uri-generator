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
        for (int i = 0; i < argument.Length; i++)
        {
            char c = argument[i];
            if (c == '"')
            {
                if (quoted && i + 1 < argument.Length && argument[i + 1] == '"')
                {
                    current.Append('"');
                    i++;
                    continue;
                }
                quoted = !quoted;
                continue;
            }
            if (!quoted && char.IsWhiteSpace(c))
            {
                if (current.Length > 0)
                {
                    tokens.Add(current.ToString());
                    current.Clear();
                }
                continue;
            }
            current.Append(c);
        }
        if (quoted)
        {
            error = "Unbalanced quotes in command arguments.";
            return false;
        }
        if (current.Length > 0)
            tokens.Add(current.ToString());
        return true;
    }
}
