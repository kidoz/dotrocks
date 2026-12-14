using System.Globalization;
using System.Text;

namespace DotRocks.Data.Protocol.Commands;

internal static class SqlLiteralFormatter
{
    public static string Format(object? value) =>
        value switch
        {
            null => "NULL",
            DBNull => "NULL",
            bool boolValue => boolValue ? "TRUE" : "FALSE",
            sbyte sbyteValue => sbyteValue.ToString(CultureInfo.InvariantCulture),
            byte byteValue => byteValue.ToString(CultureInfo.InvariantCulture),
            short shortValue => shortValue.ToString(CultureInfo.InvariantCulture),
            ushort ushortValue => ushortValue.ToString(CultureInfo.InvariantCulture),
            int intValue => intValue.ToString(CultureInfo.InvariantCulture),
            uint uintValue => uintValue.ToString(CultureInfo.InvariantCulture),
            long longValue => longValue.ToString(CultureInfo.InvariantCulture),
            ulong ulongValue => ulongValue.ToString(CultureInfo.InvariantCulture),
            Int128 int128Value => int128Value.ToString(CultureInfo.InvariantCulture),
            float floatValue => FormatSingle(floatValue),
            double doubleValue => FormatDouble(doubleValue),
            decimal decimalValue => decimalValue.ToString(CultureInfo.InvariantCulture),
            DotRocksDecimal dotRocksDecimalValue => dotRocksDecimalValue.ToString(),
            string stringValue => FormatString(stringValue),
            // JSON binds as an escaped string literal carrying the exact raw text; StarRocks
            // casts it to the JSON column type, so the round trip through DotRocksJson is
            // lossless.
            DotRocksJson dotRocksJsonValue => FormatString(dotRocksJsonValue.RawText),
            DateTime dateTimeValue => FormatString(
                FormatDateTime(dateTimeValue, fixedScale: false)
            ),
            DateOnly dateOnlyValue => FormatString(
                dateOnlyValue.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
            ),
            TimeOnly timeOnlyValue => FormatString(FormatTime(timeOnlyValue, fixedScale: false)),
            Guid guidValue => FormatString(guidValue.ToString("D", CultureInfo.InvariantCulture)),
            byte[] bytes => FormatBytes(bytes),
            _ => throw new NotSupportedException(
                $"Parameter values of type '{value.GetType().FullName}' are not supported."
            ),
        };

    internal static string FormatDateTime(DateTime value, bool fixedScale)
    {
        long adjustment = MicrosecondRoundingAdjustment(value.Ticks);
        if (adjustment > DateTime.MaxValue.Ticks - value.Ticks)
        {
            throw new DotRocksPrecisionLossException(
                "Rounding to whole microseconds would exceed the StarRocks DATETIME range."
            );
        }

        return value
            .AddTicks(adjustment)
            .ToString(
                fixedScale ? "yyyy-MM-dd HH:mm:ss.ffffff" : "yyyy-MM-dd HH:mm:ss.FFFFFF",
                CultureInfo.InvariantCulture
            );
    }

    internal static string FormatTime(TimeOnly value, bool fixedScale)
    {
        // TimeOnly wraps at midnight, just like Connector/J's LocalTime.
        var rounded = value.Add(TimeSpan.FromTicks(MicrosecondRoundingAdjustment(value.Ticks)));
        return rounded.ToString(
            fixedScale ? "HH:mm:ss.ffffff" : "HH:mm:ss.FFFFFF",
            CultureInfo.InvariantCulture
        );
    }

    // Match StarRocks Connector/J at six fractional digits. Ties advance to the next
    // microsecond. Work in integer ticks so the date cannot affect fractional precision.
    private static long MicrosecondRoundingAdjustment(long ticks)
    {
        const long unit = TimeSpan.TicksPerMicrosecond;
        long remainder = ticks % unit;
        return remainder >= unit / 2 ? unit - remainder : -remainder;
    }

    private static string FormatSingle(float value)
    {
        if (float.IsNaN(value) || float.IsInfinity(value))
        {
            throw new NotSupportedException("NaN and infinity parameter values are not supported.");
        }

        return value.ToString("R", CultureInfo.InvariantCulture);
    }

    private static string FormatDouble(double value)
    {
        if (double.IsNaN(value) || double.IsInfinity(value))
        {
            throw new NotSupportedException("NaN and infinity parameter values are not supported.");
        }

        return value.ToString("R", CultureInfo.InvariantCulture);
    }

    private static string FormatString(string value) => SqlStringLiteral.Generate(value);

    private static string FormatBytes(byte[] bytes)
    {
        var builder = new StringBuilder(bytes.Length * 2 + 3);
        builder.Append("X'");
        foreach (byte value in bytes)
        {
            builder.Append(value.ToString("X2", CultureInfo.InvariantCulture));
        }

        builder.Append('\'');
        return builder.ToString();
    }
}
