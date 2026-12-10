namespace DotRocks.Data.Protocol.Commands;

/// <summary>
/// Classifies SQL for session retirement and conservative read-only fallback decisions.
/// </summary>
internal static class SqlStatementClassifier
{
    // A conservative retry allowlist, not a SQL parser. Reject ambiguous forms (including CTEs)
    // and inspect the raw text for separators/assignments/INTO even inside literals or comments:
    // a false negative only disables fallback; a false positive could replay a write.
    public static bool IsReadOnlyQuery(string commandText)
    {
        ReadOnlySpan<char> sql = commandText.AsSpan().Trim();
        if (!sql.IsEmpty && sql[^1] == ';')
        {
            sql = sql[..^1];
        }

        if (
            sql.Contains(';')
            || sql.Contains(":=", StringComparison.Ordinal)
            || sql.Contains("/*!", StringComparison.Ordinal)
        )
        {
            return false;
        }

        int start = SkipLeadingTrivia(sql);
        if (
            !MatchesKeyword(sql, start, "SELECT")
            && !MatchesKeyword(sql, start, "SHOW")
            && !MatchesKeyword(sql, start, "DESCRIBE")
            && !MatchesKeyword(sql, start, "DESC")
        )
        {
            return false;
        }

        for (int index = start; index < sql.Length; index++)
        {
            if (
                (index == 0 || !IsIdentifierPart(sql[index - 1]))
                && MatchesKeyword(sql, index, "INTO")
            )
            {
                return false;
            }
        }

        return true;
    }

    // Detection is intentionally conservative (it errs toward discarding): it skips leading
    // whitespace and SQL comments, then flags session and transaction control statements.
    // It also flags any statement that assigns a user variable with ":=" (for example
    // "SELECT @tenant := ?"), since that mutates session state without a leading SET keyword and
    // would otherwise leak the variable into the next lease of a pooled connection. Matching ":="
    // anywhere (including inside a string literal) can only over-retire a connection, which is the
    // safe direction.
    // A statement separator is flagged too: only the leading statement is classified here, so
    // "SELECT 1; USE other" would otherwise read as clean. The binder rejects such text before it
    // is dispatched; this keeps any other caller from reusing the session as well.
    public static bool IsSessionMutating(string commandText)
    {
        if (string.IsNullOrEmpty(commandText))
        {
            return false;
        }

        ReadOnlySpan<char> sql = commandText.AsSpan();
        int index = SkipLeadingTrivia(sql);
        return MatchesKeyword(sql, index, "USE")
            || MatchesKeyword(sql, index, "SET")
            || MatchesKeyword(sql, index, "START")
            || MatchesKeyword(sql, index, "BEGIN")
            || MatchesKeyword(sql, index, "COMMIT")
            || MatchesKeyword(sql, index, "ROLLBACK")
            || MatchesKeyword(sql, index, "SAVEPOINT")
            || MatchesKeyword(sql, index, "RELEASE")
            || MatchesKeyword(sql, index, "XA")
            || MatchesKeyword(sql, index, "EXECUTE")
            || MatchesKeyword(sql, index, "PREPARE")
            || MatchesKeyword(sql, index, "DEALLOCATE")
            || (MatchesKeyword(sql, index, "CREATE") && IsTemporary(sql[(index + 6)..]))
            || (MatchesKeyword(sql, index, "DROP") && IsTemporary(sql[(index + 4)..]))
            || commandText.Contains("/*!", StringComparison.Ordinal)
            || commandText.Contains(":=", StringComparison.Ordinal)
            || CommandTextParameterBinder.ContainsStatementSeparator(commandText);
    }

    private static bool IsTemporary(ReadOnlySpan<char> sql) =>
        MatchesKeyword(sql, SkipLeadingTrivia(sql), "TEMPORARY");

    private static int SkipLeadingTrivia(ReadOnlySpan<char> sql)
    {
        int index = 0;
        while (index < sql.Length)
        {
            char current = sql[index];
            if (char.IsWhiteSpace(current) || IsDiscardedByStarRocks(current))
            {
                index++;
                continue;
            }

            // Line comment: "-- ..." runs to the end of the line.
            if (current == '-' && index + 1 < sql.Length && sql[index + 1] == '-')
            {
                while (index < sql.Length && sql[index] != '\n')
                {
                    index++;
                }

                continue;
            }

            // Block comment: "/* ... */".
            if (current == '/' && index + 1 < sql.Length && sql[index + 1] == '*')
            {
                index += 2;
                while (index + 1 < sql.Length && !(sql[index] == '*' && sql[index + 1] == '/'))
                {
                    index++;
                }

                index = Math.Min(index + 2, sql.Length);
                continue;
            }

            break;
        }

        return index;
    }

    // The StarRocks lexer silently discards some characters instead of reporting them: '#', which
    // is not a comment in StarRocks, backslash, ASCII control characters, and anything outside the
    // Basic Multilingual Plane. "#USE analytics" therefore runs USE. A statement can begin with any
    // number of them, so they are skipped like whitespace before the leading keyword is read.
    private static bool IsDiscardedByStarRocks(char value) =>
        value is '#' or '\\' || char.IsSurrogate(value) || char.IsControl(value);

    private static bool MatchesKeyword(ReadOnlySpan<char> sql, int index, string keyword)
    {
        if (index + keyword.Length > sql.Length)
        {
            return false;
        }

        if (!sql.Slice(index, keyword.Length).Equals(keyword, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        // Require a word boundary so identifiers like USER or SETTINGS do not match.
        int next = index + keyword.Length;
        return next >= sql.Length || !IsIdentifierPart(sql[next]);
    }

    private static bool IsIdentifierPart(char value) =>
        char.IsLetterOrDigit(value) || value is '_' or '$';
}
