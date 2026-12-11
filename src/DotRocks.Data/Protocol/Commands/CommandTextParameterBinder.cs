using System.Data;
using System.Data.Common;
using System.Text;

namespace DotRocks.Data.Protocol.Commands;

internal static class CommandTextParameterBinder
{
    public static string Bind(string commandText, DbParameterCollection parameters)
    {
        ArgumentNullException.ThrowIfNull(commandText);
        ArgumentNullException.ThrowIfNull(parameters);

        if (parameters.Count == 0)
        {
            // Nothing is bound, so "@name" is a StarRocks session variable and the text is sent
            // as written, exactly as it is for a command that was prepared without parameters.
            EnsureParameterlessTextIsSendable(commandText);
            return commandText;
        }

        // One-shot binding is the tokenizer plus immediate substitution; there is exactly one
        // lexer (Prepare) so the quoting/comment/placeholder rules cannot drift between the
        // prepared and unprepared paths.
        return BindPrepared(Prepare(commandText, parameters), parameters);
    }

    public static PreparedCommandText Prepare(string commandText, DbParameterCollection parameters)
    {
        ArgumentNullException.ThrowIfNull(commandText);
        ArgumentNullException.ThrowIfNull(parameters);

        if (parameters.Count == 0)
        {
            // With nothing to bind there is no placeholder to find, and "@name" must keep the
            // meaning it has for an unprepared command: a StarRocks session variable. Demanding a
            // parameter for every "@name" made a command that ran without Prepare() fail with it.
            EnsureParameterlessTextIsSendable(commandText);
            return new PreparedCommandText(
                commandText,
                [],
                HasPlaceholders: false,
                [new CommandTextSegment(0, commandText.Length, null)]
            );
        }

        EnsureSingleStatement(commandText);

        Dictionary<string, DbParameter> parameterMap = BuildParameterMap(parameters);
        var referencedParameters = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var segments = new List<CommandTextSegment>();
        bool hasPlaceholders = false;
        int literalStart = 0;

        for (int index = 0; index < commandText.Length; index++)
        {
            char current = commandText[index];
            if (current == '\'')
            {
                SkipQuotedRegion(commandText, ref index, '\'', backslashEscapes: true);
                continue;
            }

            if (current == '"')
            {
                SkipQuotedRegion(commandText, ref index, '"', backslashEscapes: true);
                continue;
            }

            if (current == '`')
            {
                SkipQuotedRegion(commandText, ref index, '`', backslashEscapes: false);
                continue;
            }

            if (current == '-' && IsNext(commandText, index, '-'))
            {
                SkipLineComment(commandText, ref index);
                continue;
            }

            // '#' is deliberately not a comment here: unlike MySQL, StarRocks does not treat it as
            // one. Its lexer discards the character and parses everything after it as SQL.

            if (current == '/' && IsNext(commandText, index, '*'))
            {
                SkipBlockComment(commandText, ref index);
                continue;
            }

            if (current == '?')
            {
                throw new NotSupportedException(
                    "Positional parameter placeholders are not supported. Use named @parameter placeholders."
                );
            }

            if (current == '@')
            {
                if (IsNext(commandText, index, '@'))
                {
                    index++;
                    continue;
                }

                if (
                    index + 1 >= commandText.Length
                    || !IsParameterNameStart(commandText[index + 1])
                )
                {
                    throw new FormatException(
                        $"Invalid parameter placeholder at character {index}."
                    );
                }

                int nameStart = index + 1;
                int nameEnd = nameStart;
                while (nameEnd < commandText.Length && IsParameterNamePart(commandText[nameEnd]))
                {
                    nameEnd++;
                }

                string parameterName = commandText[nameStart..nameEnd];
                if (!parameterMap.ContainsKey(parameterName))
                {
                    throw new InvalidOperationException(
                        $"Command text references parameter '@{parameterName}', but it was not provided."
                    );
                }

                // Flush the literal run preceding the placeholder, then record the parameter so a
                // later BindPrepared can substitute it without re-scanning the command text.
                if (index > literalStart)
                {
                    segments.Add(new CommandTextSegment(literalStart, index - literalStart, null));
                }

                segments.Add(new CommandTextSegment(0, 0, parameterName));
                referencedParameters.Add(parameterName);
                hasPlaceholders = true;
                literalStart = nameEnd;
                index = nameEnd - 1;
            }
        }

        if (literalStart < commandText.Length)
        {
            segments.Add(
                new CommandTextSegment(literalStart, commandText.Length - literalStart, null)
            );
        }

        foreach (string parameterName in parameterMap.Keys)
        {
            if (!referencedParameters.Contains(parameterName))
            {
                throw new InvalidOperationException(
                    $"Parameter '@{parameterName}' was provided but is not referenced by the command text."
                );
            }
        }

        return new PreparedCommandText(
            commandText,
            [.. referencedParameters],
            hasPlaceholders,
            segments
        );
    }

    /// <summary>
    /// Binds parameters using a previously prepared template, substituting values without
    /// re-scanning the command text. Produces output identical to <see cref="Bind"/> for the same
    /// command text and parameters.
    /// </summary>
    public static string BindPrepared(
        PreparedCommandText prepared,
        DbParameterCollection parameters
    )
    {
        ArgumentNullException.ThrowIfNull(prepared);
        ArgumentNullException.ThrowIfNull(parameters);

        // Only fast-return when the template has no placeholders. If it does and no parameters are
        // provided (for example the caller cleared them after Prepare), fall through so the missing
        // parameter is reported client-side instead of sending a raw placeholder to StarRocks.
        if (parameters.Count == 0 && !prepared.HasPlaceholders)
        {
            return prepared.CommandText;
        }

        Dictionary<string, DbParameter> parameterMap = BuildParameterMap(parameters);
        var builder = new StringBuilder(prepared.CommandText.Length);
        foreach (CommandTextSegment segment in prepared.Segments)
        {
            if (segment.ParameterName is null)
            {
                builder.Append(
                    prepared.CommandText.AsSpan(segment.LiteralStart, segment.LiteralLength)
                );
                continue;
            }

            if (!parameterMap.TryGetValue(segment.ParameterName, out DbParameter? parameter))
            {
                throw new InvalidOperationException(
                    $"Command text references parameter '@{segment.ParameterName}', but it was not provided."
                );
            }

            // A subtraction followed by a negative literal must not form a line comment.
            string literal = SqlLiteralFormatter.Format(parameter.Value);
            if (literal[0] == '-' && builder.Length > 0 && builder[^1] == '-')
            {
                builder.Append(' ');
            }
            builder.Append(literal);
        }

        foreach (string providedName in parameterMap.Keys)
        {
            if (!ContainsOrdinalIgnoreCase(prepared.ParameterNames, providedName))
            {
                throw new InvalidOperationException(
                    $"Parameter '@{providedName}' was provided but is not referenced by the command text."
                );
            }
        }

        return builder.ToString();
    }

    // A parameterless command is sent as written. The one thing it cannot mean is a positional
    // placeholder, which the text protocol has no way to bind: StarRocks evaluates a bare "?" as
    // NULL instead of rejecting the statement, so a forgotten parameter would fail silently.
    private static void EnsureParameterlessTextIsSendable(string commandText)
    {
        EnsureSingleStatement(commandText);
        if (ContainsPositionalPlaceholder(commandText))
        {
            throw new NotSupportedException(
                "Positional parameter placeholders are not supported. Use named @parameter placeholders."
            );
        }
    }

    // True when a "?" outside string literals, quoted identifiers, and comments reaches the
    // server. Most command text has no "?" at all, so that case ends with one vectorized scan.
    private static bool ContainsPositionalPlaceholder(string commandText)
    {
        if (!commandText.Contains('?', StringComparison.Ordinal))
        {
            return false;
        }

        for (int index = 0; index < commandText.Length; index++)
        {
            switch (commandText[index])
            {
                case '\'':
                    SkipQuotedRegion(commandText, ref index, '\'', backslashEscapes: true);
                    break;
                case '"':
                    SkipQuotedRegion(commandText, ref index, '"', backslashEscapes: true);
                    break;
                case '`':
                    SkipQuotedRegion(commandText, ref index, '`', backslashEscapes: false);
                    break;
                case '-' when IsNext(commandText, index, '-'):
                    SkipLineComment(commandText, ref index);
                    break;
                case '/' when IsNext(commandText, index, '*'):
                    SkipBlockComment(commandText, ref index);
                    break;
                case '?':
                    return true;
            }
        }

        return false;
    }

    private static bool ContainsOrdinalIgnoreCase(IReadOnlyList<string> names, string value)
    {
        for (int i = 0; i < names.Count; i++)
        {
            if (string.Equals(names[i], value, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static Dictionary<string, DbParameter> BuildParameterMap(
        DbParameterCollection parameters
    )
    {
        var parameterMap = new Dictionary<string, DbParameter>(StringComparer.OrdinalIgnoreCase);
        foreach (DbParameter parameter in parameters)
        {
            if (parameter.Direction != ParameterDirection.Input)
            {
                throw new NotSupportedException(
                    "Only input parameters are supported for text commands."
                );
            }

            string parameterName = NormalizeParameterName(parameter.ParameterName);
            if (!parameterMap.TryAdd(parameterName, parameter))
            {
                throw new InvalidOperationException(
                    $"Parameter '@{parameterName}' is defined more than once."
                );
            }
        }

        return parameterMap;
    }

    private static string NormalizeParameterName(string parameterName)
    {
        if (string.IsNullOrWhiteSpace(parameterName))
        {
            throw new ArgumentException(
                "Parameter names must not be empty.",
                nameof(parameterName)
            );
        }

        string normalized = parameterName[0] == '@' ? parameterName[1..] : parameterName;
        if (normalized.Length == 0 || !IsParameterNameStart(normalized[0]))
        {
            throw new ArgumentException(
                $"Parameter name '{parameterName}' is not a supported @name parameter.",
                nameof(parameterName)
            );
        }

        for (int i = 1; i < normalized.Length; i++)
        {
            if (!IsParameterNamePart(normalized[i]))
            {
                throw new ArgumentException(
                    $"Parameter name '{parameterName}' is not a supported @name parameter.",
                    nameof(parameterName)
                );
            }
        }

        return normalized;
    }

    /// <summary>
    /// Rejects command text that carries more than one statement.
    /// </summary>
    /// <remarks>
    /// StarRocks executes every <c>;</c>-separated statement of one query even though DotRocks never
    /// negotiates <c>CLIENT_MULTI_STATEMENTS</c>, and only the first statement's result is read
    /// back. The trailing statements would run unseen and leave their responses on the wire, where
    /// the next command would misread them. A single terminating <c>;</c> is accepted.
    /// </remarks>
    internal static void EnsureSingleStatement(string commandText)
    {
        if (ContainsStatementSeparator(commandText))
        {
            throw new NotSupportedException(
                "Multi-statement command text is not supported. StarRocks would execute every ';'-separated statement while DotRocks reads back a single result; execute one statement per command."
            );
        }
    }

    /// <summary>
    /// True when a <c>;</c> outside strings, quoted identifiers, and comments separates two
    /// statements, that is, when another statement or a further terminator follows it.
    /// </summary>
    internal static bool ContainsStatementSeparator(string commandText)
    {
        if (!commandText.Contains(';', StringComparison.Ordinal))
        {
            return false;
        }

        // The fast check above only tells that a ';' exists somewhere; it may sit inside a literal.
        for (
            int separator = IndexOfStatementSeparator(commandText, 0);
            separator >= 0;
            separator = IndexOfStatementSeparator(commandText, separator + 1)
        )
        {
            if (!IsFollowedByTriviaOnly(commandText, separator + 1))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Splits command text into its statements at top-level <c>;</c> characters. Terminators are
    /// dropped, and fragments that hold only whitespace or comments are left out because StarRocks
    /// has nothing to execute for them. Text without a top-level terminator is returned as is.
    /// </summary>
    internal static IReadOnlyList<string> SplitStatements(string commandText)
    {
        ArgumentNullException.ThrowIfNull(commandText);

        if (!commandText.Contains(';', StringComparison.Ordinal))
        {
            return [commandText];
        }

        var statements = new List<string>();
        int statementStart = 0;
        for (
            int separator = IndexOfStatementSeparator(commandText, statementStart);
            separator >= 0;
            separator = IndexOfStatementSeparator(commandText, separator + 1)
        )
        {
            AddStatement(statements, commandText, statementStart, separator);
            statementStart = separator + 1;
        }

        AddStatement(statements, commandText, statementStart, commandText.Length);
        return statements;
    }

    private static void AddStatement(
        List<string> statements,
        string commandText,
        int start,
        int end
    )
    {
        ReadOnlySpan<char> statement = commandText.AsSpan(start, end - start).Trim();
        if (!statement.IsEmpty && !IsFollowedByTriviaOnly(statement, 0))
        {
            statements.Add(statement.ToString());
        }
    }

    // Returns the next ';' outside strings, quoted identifiers, and comments at or after `start`,
    // or -1. These are the quoting and comment rules of Prepare, so the two cannot drift.
    private static int IndexOfStatementSeparator(string commandText, int start)
    {
        for (int index = start; index < commandText.Length; index++)
        {
            char current = commandText[index];
            if (current == '\'' || current == '"')
            {
                SkipQuotedRegion(commandText, ref index, current, backslashEscapes: true);
            }
            else if (current == '`')
            {
                SkipQuotedRegion(commandText, ref index, '`', backslashEscapes: false);
            }
            else if (current == '-' && IsNext(commandText, index, '-'))
            {
                SkipLineComment(commandText, ref index);
            }
            else if (current == '/' && IsNext(commandText, index, '*'))
            {
                SkipBlockComment(commandText, ref index);
            }
            else if (current == ';')
            {
                return index;
            }
        }

        return -1;
    }

    // True when nothing but whitespace and complete comments follows `start`. StarRocks skips
    // exactly those before end of input, so any other character after a ';' starts a second
    // statement there.
    private static bool IsFollowedByTriviaOnly(ReadOnlySpan<char> text, int start)
    {
        for (int index = start; index < text.Length; index++)
        {
            char current = text[index];
            if (char.IsWhiteSpace(current))
            {
                continue;
            }

            if (current == '-' && IsNext(text, index, '-'))
            {
                SkipLineComment(text, ref index);
                continue;
            }

            if (current == '/' && IsNext(text, index, '*'))
            {
                // An unterminated comment is malformed text, not trivia.
                int commentEnd = text[(index + 2)..].IndexOf("*/", StringComparison.Ordinal);
                if (commentEnd < 0)
                {
                    return false;
                }

                commentEnd += index + 2;

                index = commentEnd + 1;
                continue;
            }

            return false;
        }

        return true;
    }

    private static void SkipQuotedRegion(
        ReadOnlySpan<char> text,
        ref int index,
        char quote,
        bool backslashEscapes
    )
    {
        while (++index < text.Length)
        {
            if (backslashEscapes && text[index] == '\\' && index + 1 < text.Length)
            {
                index++;
                continue;
            }

            if (text[index] != quote)
            {
                continue;
            }

            if (IsNext(text, index, quote))
            {
                index++;
                continue;
            }

            break;
        }
    }

    internal static void SkipLineComment(ReadOnlySpan<char> text, ref int index)
    {
        while (++index < text.Length)
        {
            if (text[index] is '\r' or '\n')
            {
                break;
            }
        }
    }

    private static void SkipBlockComment(ReadOnlySpan<char> text, ref int index)
    {
        index++;
        while (++index < text.Length)
        {
            if (text[index] == '*' && IsNext(text, index, '/'))
            {
                index++;
                break;
            }
        }
    }

    private static bool IsNext(ReadOnlySpan<char> text, int index, char expected) =>
        index + 1 < text.Length && text[index + 1] == expected;

    private static bool IsParameterNameStart(char value) =>
        value is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or '_';

    private static bool IsParameterNamePart(char value) =>
        IsParameterNameStart(value) || value is >= '0' and <= '9';
}

internal sealed record PreparedCommandText(
    string CommandText,
    IReadOnlyList<string> ParameterNames,
    bool HasPlaceholders,
    IReadOnlyList<CommandTextSegment> Segments
);

/// <summary>
/// A compiled fragment of a command text: either a literal slice of the original command text
/// (<see cref="ParameterName"/> is null) or a named parameter placeholder to substitute.
/// </summary>
internal readonly record struct CommandTextSegment(
    int LiteralStart,
    int LiteralLength,
    string? ParameterName
);
