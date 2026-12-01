using FluentResults;
using System.Text;

namespace SharpSense.Infrastructure.CommandExecution;

internal static class CommandInvocationParser
{
    public static Result<ParsedCommand> Parse(string command)
    {
        ArgumentNullException.ThrowIfNull(command);

        if (string.IsNullOrWhiteSpace(command))
        {
            return Result.Fail<ParsedCommand>("Command must not be empty.");
        }

        var current = new StringBuilder();
        var tokens = new List<string>();
        char? quote = null;
        var tokenStarted = false;

        var index = 0;
        while (index < command.Length)
        {
            var currentCharacter = command[index];
            if (quote is not null)
            {
                index = AdvanceQuotedCharacter(command, index, current, ref quote, ref tokenStarted);
                continue;
            }

            if (currentCharacter is '"' or '\'')
            {
                quote = currentCharacter;
                tokenStarted = true;
            }
            else if (char.IsWhiteSpace(currentCharacter))
            {
                FlushToken(tokens, current, ref tokenStarted);
            }
            else
            {
                current.Append(currentCharacter);
                tokenStarted = true;
            }

            index++;
        }

        if (quote is not null)
        {
            return Result.Fail<ParsedCommand>("Command contains an unmatched quote.");
        }

        FlushToken(tokens, current, ref tokenStarted);

        return tokens.Count == 0
            ? Result.Fail<ParsedCommand>("Command must not be empty.")
            : Result.Ok(new ParsedCommand(tokens[0], [.. tokens.Skip(1)]));
    }

    private static int AdvanceQuotedCharacter(
        string command,
        int index,
        StringBuilder current,
        ref char? quote,
        ref bool tokenStarted)
    {
        var currentCharacter = command[index];
        if (quote == '"' &&
            currentCharacter == '\\' &&
            index + 1 < command.Length &&
            command[index + 1] is '"' or '\\')
        {
            current.Append(command[index + 1]);
            tokenStarted = true;

            return index + 2;
        }

        if (currentCharacter == quote)
        {
            quote = null;

            return index + 1;
        }

        current.Append(currentCharacter);
        tokenStarted = true;

        return index + 1;
    }

    private static void FlushToken(
        List<string> tokens,
        StringBuilder current,
        ref bool tokenStarted)
    {
        if (!tokenStarted)
        {
            return;
        }

        tokens.Add(current.ToString());
        current.Clear();
        tokenStarted = false;
    }
}
