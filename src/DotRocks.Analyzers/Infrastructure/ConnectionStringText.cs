namespace DotRocks.Analyzers.Infrastructure;

/// <summary>
/// One connection-string entry whose keyword DotRocks resolves to a tracked keyword.
/// </summary>
internal readonly struct ConnectionStringEntry
{
    public ConnectionStringEntry(string keyword, string value, int valueIndex)
    {
        Keyword = keyword;
        Value = value;
        ValueIndex = valueIndex;
    }

    /// <summary>Gets the canonical DotRocks keyword of the entry.</summary>
    public string Keyword { get; }

    /// <summary>
    /// Gets the value as the driver sees it: the text between the quotes of a quoted value with
    /// doubled quotes unescaped, or an unquoted value with surrounding whitespace removed.
    /// </summary>
    public string Value { get; }

    /// <summary>Gets the index at which the value starts inside the connection-string text.</summary>
    public int ValueIndex { get; }
}

/// <summary>
/// Reads keywords and values out of connection-string text by the rules of
/// <see cref="System.Data.Common.DbConnectionStringBuilder"/>, which DotRocks uses to parse
/// connection strings.
/// </summary>
/// <remarks>
/// Entries are separated by <c>;</c> outside quotes. A keyword ends at the first <c>=</c> and
/// ignores surrounding whitespace, and a value is either unquoted text up to the next <c>;</c> or
/// text wrapped in a matching pair of <c>"</c> or <c>'</c> quotes. A doubled quote inside a
/// quoted value represents one quote. The keyword spellings mirror the aliases DotRocks accepts,
/// because an analyzer cannot reference <c>DotRocks.Data</c>.
/// </remarks>
internal static class ConnectionStringText
{
    /// <summary>The canonical password keyword.</summary>
    public const string PasswordKeyword = "Password";

    /// <summary>The canonical Stream Load endpoint keyword.</summary>
    public const string StreamLoadEndpointKeyword = "Stream Load Endpoint";

    private const string HttpScheme = "http://";

    private static readonly (string Canonical, string[] Spellings)[] TrackedKeywords =
    [
        (PasswordKeyword, ["password", "pwd"]),
        (
            StreamLoadEndpointKeyword,
            ["stream load endpoint", "streamloadendpoint", "stream load url", "http endpoint"]
        ),
    ];

    /// <summary>
    /// Returns the password entry of <paramref name="connectionString"/>, when present. The
    /// password counts as given even when its value is empty, because that is how the driver
    /// treats the entry.
    /// </summary>
    public static bool TryGetPassword(string connectionString, out string value)
    {
        if (
            TryGetTrackedKeyword(connectionString, PasswordKeyword, out ConnectionStringEntry entry)
        )
        {
            value = entry.Value;
            return true;
        }

        value = string.Empty;
        return false;
    }

    /// <summary>
    /// True when <paramref name="value"/> is a password that is more than whitespace.
    /// </summary>
    public static bool HasNonWhitespace(string value) => value.Trim().Length > 0;

    /// <summary>
    /// Returns the Stream Load endpoint entry of <paramref name="connectionString"/>, when
    /// present.
    /// </summary>
    public static bool TryGetStreamLoadEndpoint(
        string connectionString,
        out ConnectionStringEntry entry
    ) => TryGetTrackedKeyword(connectionString, StreamLoadEndpointKeyword, out entry);

    /// <summary>
    /// True when <paramref name="endpoint"/> sends Stream Load over plain HTTP.
    /// </summary>
    public static bool IsHttpEndpoint(string endpoint) =>
        endpoint.StartsWith(HttpScheme, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// True when a connection string names a plain-HTTP Stream Load endpoint and carries a
    /// password entry, which is the combination that sends credentials in cleartext.
    /// </summary>
    public static bool IsInsecureStreamLoadConnectionString(string connectionString) =>
        TryGetStreamLoadEndpoint(connectionString, out ConnectionStringEntry entry)
        && IsHttpEndpoint(entry.Value)
        && TryGetPassword(connectionString, out _);

    /// <summary>
    /// Maps a keyword spelling, as written in a connection string or passed to the builder's
    /// indexer or <c>Add</c>, to the canonical DotRocks keyword it resolves to.
    /// </summary>
    public static bool TryResolveKeyword(string spelling, out string canonicalKeyword)
    {
        foreach ((string canonical, string[] spellings) in TrackedKeywords)
        {
            if (IsSpelling(spelling.Trim(), spellings))
            {
                canonicalKeyword = canonical;
                return true;
            }
        }

        canonicalKeyword = string.Empty;
        return false;
    }

    private static bool TryGetTrackedKeyword(
        string connectionString,
        string canonicalKeyword,
        out ConnectionStringEntry entry
    )
    {
        int position = 0;
        bool found = false;
        entry = default;
        while (
            TryReadEntry(
                connectionString,
                ref position,
                out string keyword,
                out ConnectionStringEntry current
            )
        )
        {
            if (IsSpellingsOf(keyword, canonicalKeyword))
            {
                // DbConnectionStringBuilder resolves duplicate keywords to the last value.
                entry = new ConnectionStringEntry(
                    canonicalKeyword,
                    current.Value,
                    current.ValueIndex
                );
                found = true;
            }
        }

        return found;
    }

    // Reads the entry that starts at `position` and advances past it. An entry without '=' is
    // not a keyword/value pair and yields no keyword.
    private static bool TryReadEntry(
        string text,
        ref int position,
        out string keyword,
        out ConnectionStringEntry entry
    )
    {
        int index = position;
        // The runtime accepts empty entries. Keep absolute offsets for the endpoint code fix.
        while (index < text.Length && (text[index] == ';' || char.IsWhiteSpace(text[index])))
        {
            index++;
        }
        position = index;
        while (index < text.Length && text[index] != '=' && text[index] != ';')
        {
            index++;
        }

        keyword = string.Empty;
        entry = default;
        if (index >= text.Length || text[index] == ';')
        {
            position = index + 1;
            return false;
        }

        keyword = text.Substring(position, index - position).Trim();
        index++;

        while (index < text.Length && char.IsWhiteSpace(text[index]))
        {
            index++;
        }

        int valueStart = index;
        string value;
        if (index < text.Length && (text[index] == '"' || text[index] == '\''))
        {
            char quote = text[index];
            int closingQuote = FindClosingQuote(text, index);
            if (closingQuote < 0)
            {
                // An unterminated quote swallows the rest of the text.
                position = text.Length;
                entry = new ConnectionStringEntry(keyword, string.Empty, index + 1);
                return true;
            }

            valueStart++;
            value = text.Substring(valueStart, closingQuote - valueStart)
                .Replace(new string(quote, 2), quote.ToString());
            index = closingQuote + 1;
            while (index < text.Length && text[index] != ';')
            {
                index++;
            }
        }
        else
        {
            // The driver trims an unquoted value; a quoted one is kept verbatim.
            int separator = text.IndexOf(';', index);
            int valueEnd = separator < 0 ? text.Length : separator;
            index = valueEnd;
            while (valueEnd > valueStart && char.IsWhiteSpace(text[valueEnd - 1]))
            {
                valueEnd--;
            }

            value = text.Substring(valueStart, valueEnd - valueStart);
        }

        position = index + 1;
        entry = new ConnectionStringEntry(keyword, value, valueStart);
        return true;
    }

    private static int FindClosingQuote(string text, int openingQuote)
    {
        char quote = text[openingQuote];
        int searchStart = openingQuote + 1;
        while (searchStart < text.Length)
        {
            int closingQuote = text.IndexOf(quote, searchStart);
            if (closingQuote < 0)
            {
                return -1;
            }

            if (closingQuote + 1 < text.Length && text[closingQuote + 1] == quote)
            {
                searchStart = closingQuote + 2;
                continue;
            }

            return closingQuote;
        }

        return -1;
    }

    private static bool IsSpelling(string keyword, string[] spellings)
    {
        foreach (string spelling in spellings)
        {
            if (string.Equals(keyword, spelling, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsSpellingsOf(string keyword, string canonicalKeyword) =>
        TryResolveKeyword(keyword, out string resolved)
        && string.Equals(resolved, canonicalKeyword, StringComparison.Ordinal);
}
