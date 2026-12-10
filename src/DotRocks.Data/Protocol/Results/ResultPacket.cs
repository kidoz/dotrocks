using System.Globalization;
using System.Text;
using DotRocks.Data.Protocol;
using DotRocks.Data.Protocol.Serialization;

namespace DotRocks.Data.Protocol.Results;

internal static class ResultPacket
{
    public const byte OkHeader = 0x00;
    public const byte LocalInFileHeader = 0xFB;
    public const byte EofHeader = 0xFE;

    public static bool IsError(ReadOnlySpan<byte> payload) =>
        payload.Length > 0 && payload[0] == ProtocolConstants.ErrorPacketHeader;

    public static bool IsOk(ReadOnlySpan<byte> payload) =>
        payload.Length > 0 && payload[0] == OkHeader;

    public static bool IsEndOfResultSet(ReadOnlySpan<byte> payload) =>
        payload.Length > 0 && payload[0] == EofHeader && payload.Length < 9;

    // SERVER_MORE_RESULTS_EXISTS: the server still holds further results for the same command.
    private const ushort ServerMoreResultsExists = 0x0008;

    private const string MoreResultsMessage =
        "StarRocks returned more than one result set for a single command, which DotRocks does not support; execute one statement per command.";

    /// <summary>
    /// Throws when a result-set terminator (an EOF packet) reports further results for the same
    /// command. DotRocks reads exactly one result, so the remaining packets would stay on the wire
    /// and be misread as the next command's response; this fails the command instead and, being a
    /// transport failure, retires the connection.
    /// </summary>
    public static void EnsureSingleResultTerminator(ReadOnlySpan<byte> payload)
    {
        // EOF packet: 0xFE header, warning count (2), status flags (2). A shorter packet carries
        // no status flags and so cannot report further results.
        if (payload.Length < 5)
        {
            return;
        }

        ushort statusFlags = (ushort)(payload[3] | (payload[4] << 8));
        if ((statusFlags & ServerMoreResultsExists) != 0)
        {
            throw new UnsupportedProtocolException(MoreResultsMessage);
        }
    }

    public static DotRocksException ReadError(ReadOnlySpan<byte> payload, uint? connectionId)
    {
        var reader = new ProtocolReader(payload);
        byte header = reader.ReadByte();
        if (header != ProtocolConstants.ErrorPacketHeader)
        {
            throw new MalformedPacketException("Expected an ERR packet.");
        }

        int errorCode = (int)reader.ReadFixedInteger(2);
        string? sqlState = null;
        if (reader.Remaining > 0 && reader.PeekByte() == (byte)'#')
        {
            if (reader.Remaining < 6)
            {
                throw new MalformedPacketException("ERR packet SQLSTATE marker is truncated.");
            }

            _ = reader.ReadByte();
            sqlState = Encoding.ASCII.GetString(reader.ReadBytes(5));
        }

        string message = SanitizeServerMessage(Encoding.UTF8.GetString(reader.ReadToEnd()));
        return new DotRocksException(
            "StarRocks returned an error. Inspect ServerErrorCode and SqlState for details.",
            errorCode,
            sqlState,
            isTransient: false,
            connectionId,
            serverMessage: message
        );
    }

    // Server text is opt-in diagnostic data and can contain secrets. Even there, replace control
    // characters so copying it into diagnostic output cannot forge lines or terminal escapes.
    // Unicode format characters go for the same reason: the line and paragraph separators U+2028
    // and U+2029 start a new line in many viewers, and bidi controls and zero-width characters can
    // hide or reorder what a reader believes the text says. Shared with the Flight SQL transport.
    internal static string SanitizeServerMessage(string message)
    {
        int unsafeIndex = -1;
        for (int i = 0; i < message.Length; i++)
        {
            if (IsUnsafeDiagnosticCharacter(message[i]))
            {
                unsafeIndex = i;
                break;
            }
        }

        if (unsafeIndex < 0)
        {
            return message;
        }

        char[] sanitized = message.ToCharArray();
        for (int i = unsafeIndex; i < sanitized.Length; i++)
        {
            if (IsUnsafeDiagnosticCharacter(sanitized[i]))
            {
                sanitized[i] = ' ';
            }
        }

        return new string(sanitized);
    }

    private static bool IsUnsafeDiagnosticCharacter(char character) =>
        char.IsControl(character)
        || char.GetUnicodeCategory(character)
            is UnicodeCategory.Format
                or UnicodeCategory.LineSeparator
                or UnicodeCategory.ParagraphSeparator;

    public static OkResult ReadOk(ReadOnlySpan<byte> payload)
    {
        var reader = new ProtocolReader(payload);
        byte header = reader.ReadByte();
        if (header != OkHeader)
        {
            throw new MalformedPacketException("Expected an OK packet.");
        }

        ulong affectedRows = reader.ReadLengthEncodedInteger();
        ulong lastInsertId = reader.ReadLengthEncodedInteger();
        ushort statusFlags = reader.Remaining >= 2 ? (ushort)reader.ReadFixedInteger(2) : (ushort)0;
        ushort warnings = reader.Remaining >= 2 ? (ushort)reader.ReadFixedInteger(2) : (ushort)0;
        if ((statusFlags & ServerMoreResultsExists) != 0)
        {
            throw new UnsupportedProtocolException(MoreResultsMessage);
        }
        long affectedRowsValue =
            affectedRows <= long.MaxValue
                ? (long)affectedRows
                : throw new MalformedPacketException(
                    "OK packet affected-row count exceeds Int64.MaxValue."
                );

        return new OkResult(affectedRowsValue, lastInsertId, statusFlags, warnings);
    }
}
