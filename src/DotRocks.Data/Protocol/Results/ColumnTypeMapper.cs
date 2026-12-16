using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using DotRocks.Data.Protocol.Serialization;

namespace DotRocks.Data.Protocol.Results;

internal static class ColumnTypeMapper
{
    private const string DateFormat = "yyyy-MM-dd";
    private static readonly string[] DateTimeFormats =
    [
        "yyyy-MM-dd HH:mm:ss",
        "yyyy-MM-dd HH:mm:ss.FFFFFF",
    ];

    public static string GetDataTypeName(byte type) =>
        ToColumnType(type) switch
        {
            ColumnType.Decimal => "DECIMAL",
            ColumnType.Tiny => "TINY",
            ColumnType.Short => "SHORT",
            ColumnType.Long => "LONG",
            ColumnType.Float => "FLOAT",
            ColumnType.Double => "DOUBLE",
            ColumnType.Null => "NULL",
            ColumnType.Timestamp => "TIMESTAMP",
            ColumnType.LongLong => "LONGLONG",
            ColumnType.Int24 => "INT24",
            ColumnType.Date => "DATE",
            ColumnType.Time => "TIME",
            ColumnType.DateTime => "DATETIME",
            ColumnType.Year => "YEAR",
            ColumnType.NewDate => "NEWDATE",
            ColumnType.VarChar => "VARCHAR",
            ColumnType.Bit => "BIT",
            ColumnType.Json => "JSON",
            ColumnType.NewDecimal => "NEWDECIMAL",
            ColumnType.Enum => "ENUM",
            ColumnType.Set => "SET",
            ColumnType.TinyBlob => "TINYBLOB",
            ColumnType.MediumBlob => "MEDIUMBLOB",
            ColumnType.LongBlob => "LONGBLOB",
            ColumnType.Blob => "BLOB",
            ColumnType.VarString => "VAR_STRING",
            ColumnType.String => "STRING",
            ColumnType.Geometry => "GEOMETRY",
            _ => throw CreateUnsupportedTypeException(type),
        };

    // StarRocks sends BOOLEAN as TINYINT with a display length of 1 (the MySQL `tinyint(1)`
    // convention); a wider TINYINT uses length 4. This is how BOOLEAN is distinguished on the wire.
    private const uint BooleanColumnLength = 1;

    // The largest System.Decimal holds only part of the 29-digit range, so 28 digits of declared
    // precision is the widest DECIMAL whose every value converts exactly. Mirrors the Arrow
    // Flight SQL transport (ArrowValueConverter).
    private const int MaxSystemDecimalPrecision = 28;

    public static Type GetFieldType(ColumnDefinition column) =>
        ToColumnType(column.ColumnType) switch
        {
            ColumnType.Tiny => column.ColumnLength == BooleanColumnLength
                ? typeof(bool)
                : typeof(sbyte),
            ColumnType.Short => typeof(short),
            ColumnType.Long or ColumnType.Int24 or ColumnType.Year => typeof(int),
            ColumnType.LongLong => typeof(long),
            ColumnType.Decimal or ColumnType.NewDecimal => FitsInSystemDecimal(column)
                ? typeof(decimal)
                : typeof(DotRocksDecimal),
            ColumnType.Float => typeof(float),
            ColumnType.Double => typeof(double),
            ColumnType.Date or ColumnType.NewDate or ColumnType.DateTime or ColumnType.Timestamp =>
                typeof(DateTime),
            ColumnType.Time => typeof(TimeSpan),
            ColumnType.Null => typeof(DBNull),
            ColumnType.TinyBlob
            or ColumnType.MediumBlob
            or ColumnType.LongBlob
            or ColumnType.Blob
            or ColumnType.Bit => typeof(byte[]),
            ColumnType.VarChar
            or ColumnType.Json
            or ColumnType.Enum
            or ColumnType.Set
            or ColumnType.VarString
            or ColumnType.String
            or ColumnType.Geometry => typeof(string),
            _ => throw CreateUnsupportedTypeException(column.ColumnType),
        };

    internal static void ValidateTextLength(ColumnDefinition column, int length)
    {
        // StarRocks DECIMAL has at most 76 digits. Allow modest lexical padding, but
        // reject hostile wire values before allocating a string or constructing a BigInteger.
        if (
            (ColumnType)column.ColumnType is ColumnType.Decimal or ColumnType.NewDecimal
            && length > 128
        )
        {
            throw new MalformedPacketException("Decimal wire value exceeds the supported length.");
        }
    }

    // A previous value is supplied only for a private streaming row. Keep the first
    // value boxed as usual (including single-row queries). From the second row on,
    // reuse a typed cell so numeric getters need no new box per value.
    private static object StoreNumber<T>(T value, object? previous)
        where T : struct
    {
        if (previous is null)
        {
            return value;
        }
        var cell = previous as StrongBox<T> ?? new StrongBox<T>();
        cell.Value = value;
        return cell;
    }

    public static object ParseTextValue(
        ColumnDefinition column,
        ReadOnlySpan<byte> bytes,
        object? previous = null
    )
    {
        ColumnType columnType = ToColumnType(column.ColumnType);

        // Binary types (BLOB family and BIT) are raw bytes; decoding them as UTF-8 would corrupt
        // non-text byte sequences. Return them without touching the text decoder.
        switch (columnType)
        {
            case ColumnType.TinyBlob:
            case ColumnType.MediumBlob:
            case ColumnType.LongBlob:
            case ColumnType.Blob:
            case ColumnType.Bit:
                return bytes.ToArray();
        }

        ValidateTextLength(column, bytes.Length);

        try
        {
            if (
                columnType
                    is ColumnType.Date
                        or ColumnType.NewDate
                        or ColumnType.DateTime
                        or ColumnType.Timestamp
                && bytes.StartsWith("0000-"u8)
            )
            {
                // Year zero is valid StarRocks data. Validate the other components using an
                // equivalent leap year, then defer the CLR representation error to the accessor.
                string supportedYear = "2000" + Encoding.UTF8.GetString(bytes[4..]);
                if (columnType is ColumnType.Date or ColumnType.NewDate)
                {
                    _ = DateTime.ParseExact(
                        supportedYear,
                        DateFormat,
                        CultureInfo.InvariantCulture,
                        DateTimeStyles.None
                    );
                }
                else
                {
                    _ = DateTime.ParseExact(
                        supportedYear,
                        DateTimeFormats,
                        CultureInfo.InvariantCulture,
                        DateTimeStyles.None
                    );
                }
                return UnsupportedDateValue.Instance;
            }

            // Numeric types parse straight from the UTF-8 bytes (IUtf8SpanParsable), so a wide
            // numeric result set decodes with no per-value string allocation. Only the branches
            // that need culture/format-exact parsing or return text decode the bytes to a string.
            return columnType switch
            {
                ColumnType.Tiny when column.ColumnLength == BooleanColumnLength => ParseBoolean(
                    bytes
                ),
                ColumnType.Tiny => sbyte.Parse(
                    bytes,
                    NumberStyles.Integer,
                    CultureInfo.InvariantCulture
                ),
                ColumnType.Short => short.Parse(
                    bytes,
                    NumberStyles.Integer,
                    CultureInfo.InvariantCulture
                ),
                ColumnType.Long or ColumnType.Int24 or ColumnType.Year => StoreNumber(
                    int.Parse(bytes, NumberStyles.Integer, CultureInfo.InvariantCulture),
                    previous
                ),
                ColumnType.LongLong => StoreNumber(
                    long.Parse(bytes, NumberStyles.Integer, CultureInfo.InvariantCulture),
                    previous
                ),
                ColumnType.Decimal or ColumnType.NewDecimal when FitsInSystemDecimal(column) =>
                    StoreNumber(
                        decimal.Parse(
                            bytes,
                            NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
                            CultureInfo.InvariantCulture
                        ),
                        previous
                    ),
                ColumnType.Decimal or ColumnType.NewDecimal => DotRocksDecimal.Parse(
                    Encoding.UTF8.GetString(bytes)
                ),
                ColumnType.Float => float.Parse(
                    bytes,
                    NumberStyles.Float,
                    CultureInfo.InvariantCulture
                ),
                ColumnType.Double => double.Parse(
                    bytes,
                    NumberStyles.Float,
                    CultureInfo.InvariantCulture
                ),
                ColumnType.Date or ColumnType.NewDate => DateTime.ParseExact(
                    Encoding.UTF8.GetString(bytes),
                    DateFormat,
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.None
                ),
                ColumnType.DateTime or ColumnType.Timestamp => DateTime.ParseExact(
                    Encoding.UTF8.GetString(bytes),
                    DateTimeFormats,
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.None
                ),
                ColumnType.Time => ParseTime(bytes),
                ColumnType.Null
                or ColumnType.VarChar
                or ColumnType.Json
                or ColumnType.Enum
                or ColumnType.Set
                or ColumnType.VarString
                or ColumnType.String
                or ColumnType.Geometry => Encoding.UTF8.GetString(bytes),
                _ => throw CreateUnsupportedTypeException(column.ColumnType),
            };
        }
        catch (Exception ex) when (ex is FormatException or OverflowException or ArgumentException)
        {
            // Parsing exception messages may include the raw value. Keep only the safe column
            // type description so Exception.ToString() cannot disclose result data via an inner.
            throw new MalformedPacketException(
                $"StarRocks returned a value that is not valid for column type {columnType} (0x{column.ColumnType:X2})."
            );
        }
    }

    // StarRocks reports a DECIMAL's wire column length as the declared precision plus 3, plus one
    // more for the decimal point when the scale is non-zero — not the MySQL convention of
    // precision plus sign plus point. Verified live against StarRocks (cast expressions, table
    // columns, and aggregate-widened results all agree; the decimals byte carries the exact
    // scale). Deriving the precision here keeps the MySQL protocol consistent with the Arrow
    // Flight SQL transport: a column whose every value fits System.Decimal materializes as
    // decimal, and only a wider one as DotRocksDecimal.
    private static bool FitsInSystemDecimal(ColumnDefinition column)
    {
        long precision = column.ColumnLength - 3;
        if (column.Decimals > 0)
        {
            precision--;
        }

        return precision <= MaxSystemDecimalPrecision;
    }

    // The MySQL TIME range is -838:59:59 to 838:59:59; a value outside it is not a legal wire value.
    private const int MaxTimeHours = 838;

    // TIME text follows the MySQL duration convention `[-]H..H:MM:SS[.ffffff]`: the hour component
    // can exceed 23 (e.g. a timediff() spanning days, up to 838:59:59), which TimeSpan.Parse
    // rejects. Parse the components explicitly and culture-invariantly from the ASCII bytes.
    private static TimeSpan ParseTime(ReadOnlySpan<byte> bytes)
    {
        ReadOnlySpan<byte> text = bytes;
        bool negative = text.Length > 0 && text[0] == (byte)'-';
        if (negative)
        {
            text = text[1..];
        }

        int firstColon = text.IndexOf((byte)':');
        if (firstColon < 1)
        {
            throw new FormatException("TIME value does not contain an hour component.");
        }

        int hours = ParseTimeComponent(text[..firstColon]);
        // Rejecting out-of-range hours also keeps the tick arithmetic below far from overflow.
        if (hours > MaxTimeHours)
        {
            throw new FormatException($"TIME hours must be between 0 and {MaxTimeHours}.");
        }

        text = text[(firstColon + 1)..];
        if (text.Length < 5 || text[2] != (byte)':')
        {
            throw new FormatException("TIME value does not contain minute and second components.");
        }

        int minutes = ParseTimeComponent(text[..2]);
        int seconds = ParseTimeComponent(text.Slice(3, 2));
        if (minutes > 59 || seconds > 59)
        {
            throw new FormatException("TIME minutes and seconds must be between 0 and 59.");
        }

        long microseconds = 0;
        if (text.Length > 5)
        {
            ReadOnlySpan<byte> fraction = text[5] == (byte)'.' ? text[6..] : default;
            if (fraction.IsEmpty || fraction.Length > 6)
            {
                throw new FormatException("TIME value has a malformed fractional-second part.");
            }

            microseconds = ParseTimeComponent(fraction);
            for (int i = fraction.Length; i < 6; i++)
            {
                microseconds *= 10;
            }
        }

        long ticks =
            (hours * TimeSpan.TicksPerHour)
            + (minutes * TimeSpan.TicksPerMinute)
            + (seconds * TimeSpan.TicksPerSecond)
            + (microseconds * (TimeSpan.TicksPerMillisecond / 1000));
        return new TimeSpan(negative ? -ticks : ticks);
    }

    private static int ParseTimeComponent(ReadOnlySpan<byte> digits) =>
        int.Parse(digits, NumberStyles.None, CultureInfo.InvariantCulture);

    private static bool ParseBoolean(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length == 1)
        {
            switch (bytes[0])
            {
                case (byte)'1':
                    return true;
                case (byte)'0':
                    return false;
            }
        }

        return bool.Parse(Encoding.UTF8.GetString(bytes));
    }

    private static ColumnType ToColumnType(byte type)
    {
        var columnType = (ColumnType)type;
        if (Enum.IsDefined(columnType))
        {
            return columnType;
        }

        throw CreateUnsupportedTypeException(type);
    }

    private static NotSupportedException CreateUnsupportedTypeException(byte type) =>
        new($"Unsupported StarRocks column type 0x{type:X2}.");
}
