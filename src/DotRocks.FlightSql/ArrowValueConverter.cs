using System.Globalization;
using Apache.Arrow;
using Apache.Arrow.Arrays;
using Apache.Arrow.Types;
using DotRocks.Data;

namespace DotRocks.FlightSql;

internal static class ArrowValueConverter
{
    private const int MaxSystemDecimalPrecision = 28;

    // A valid dictionary index can itself point at a null value.
    public static bool IsNull(IArrowArray array, int index) =>
        array.IsNull(index)
        || array is NullArray
        || (
            array is DictionaryArray dictionary
            && IsNull(dictionary.Dictionary, GetDictionaryIndex(dictionary, index))
        );

    public static object GetValue(IArrowArray array, int index) =>
        GetFieldValue<object>(array, index);

    public static T GetFieldValue<T>(IArrowArray array, int index)
    {
        if (array.IsNull(index))
        {
            return ConvertValue<T>(DBNull.Value);
        }

        // Match logical Arrow arrays, since dates and timestamps also use integer buffers.
        return array switch
        {
            BooleanArray value => FromPrimitive(value.GetValue(index)!.Value),
            Int8Array value => FromPrimitive(value.GetValue(index)!.Value),
            UInt8Array value => FromPrimitive(value.GetValue(index)!.Value),
            Int16Array value => FromPrimitive(value.GetValue(index)!.Value),
            UInt16Array value => FromPrimitive(value.GetValue(index)!.Value),
            Int32Array value => FromPrimitive(value.GetValue(index)!.Value),
            UInt32Array value => FromPrimitive(value.GetValue(index)!.Value),
            Int64Array value => FromPrimitive(value.GetValue(index)!.Value),
            UInt64Array value => FromPrimitive(value.GetValue(index)!.Value),
            HalfFloatArray value => FromPrimitive(value.GetValue(index)!.Value),
            FloatArray value => FromPrimitive(value.GetValue(index)!.Value),
            DoubleArray value => FromPrimitive(value.GetValue(index)!.Value),
            DictionaryArray value => GetFieldValue<T>(
                value.Dictionary,
                GetDictionaryIndex(value, index)
            ),
            _ => ConvertValue<T>(GetOtherValue(array, index)),
        };

        // For matching value types the JIT removes the object round trip.
        static T FromPrimitive<TValue>(TValue value)
            where TValue : struct =>
            typeof(T) == typeof(TValue) ? (T)(object)value : ConvertValue<T>(value);
    }

    private static object GetOtherValue(IArrowArray array, int index) =>
        array switch
        {
            NullArray => DBNull.Value,
            StringArray value => value.GetString(index),
            LargeStringArray value => value.GetString(index),
            StringViewArray value => value.GetString(index),
            BinaryArray value => value.GetBytes(index).ToArray(),
            LargeBinaryArray value => value.GetBytes(index).ToArray(),
            BinaryViewArray value => value.GetBytes(index).ToArray(),
            Decimal32Array value => ParseDecimal(value.GetString(index), value.Data.DataType),
            Decimal64Array value => ParseDecimal(value.GetString(index), value.Data.DataType),
            Decimal128Array value => ParseDecimal(value.GetString(index), value.Data.DataType),
            Decimal256Array value => ParseDecimal(value.GetString(index)!, value.Data.DataType),
            FixedSizeBinaryArray value => value.GetBytes(index).ToArray(),
            Date32Array value => value.GetDateOnly(index)!.Value,
            Date64Array value => value.GetDateTime(index)!.Value,
            TimestampArray value => value.GetTimestamp(index)!.Value.DateTime,
            TimestampWithOffsetArray value => value.GetValue(index)!.Value,
            Time32Array value => value.GetTime(index)!.Value,
            Time64Array value => value.GetTime(index)!.Value,
            DurationArray value => value.GetTimeSpan(index)!.Value,
            MapArray value => GetMap(value, index),
            ListArray value => GetList(
                value.Values,
                value.ValueOffsets[index],
                value.GetValueLength(index)
            ),
            LargeListArray value => GetList(
                value.Values,
                checked((int)value.ValueOffsets[index]),
                checked((int)value.GetValueLength(index))
            ),
            FixedSizeListArray value => GetFixedSizeList(value, index),
            StructArray value => GetStruct(value, index),
            _ => throw new NotSupportedException(
                $"Arrow type '{array.Data.DataType.Name}' is not supported by the ADO.NET reader."
            ),
        };

    private static T ConvertValue<T>(object value)
    {
        if (value is T typed)
        {
            return typed;
        }

        if (value is DBNull)
        {
            throw new InvalidCastException("A database null cannot be converted to a CLR value.");
        }

        if (typeof(T) == typeof(Guid) && value is byte[] bytes)
        {
            return (T)(object)new Guid(bytes);
        }

        // StarRocks decimals wider than System.Decimal materialize as DotRocksDecimal, which is not
        // convertible through IConvertible.
        if (typeof(T) == typeof(decimal) && value is DotRocksDecimal wide)
        {
            return (T)(object)wide.ToDecimal();
        }

        if (typeof(T) == typeof(DotRocksDecimal) && value is decimal narrow)
        {
            return (T)(object)(DotRocksDecimal)narrow;
        }

        return (T)Convert.ChangeType(value, typeof(T), CultureInfo.InvariantCulture);
    }

    public static Type GetFieldType(IArrowType dataType) =>
        dataType is TimestampWithOffsetType
            ? typeof(DateTimeOffset)
            : dataType.TypeId switch
            {
                ArrowTypeId.Boolean => typeof(bool),
                ArrowTypeId.Int8 => typeof(sbyte),
                ArrowTypeId.UInt8 => typeof(byte),
                ArrowTypeId.Int16 => typeof(short),
                ArrowTypeId.UInt16 => typeof(ushort),
                ArrowTypeId.Int32 => typeof(int),
                ArrowTypeId.UInt32 => typeof(uint),
                ArrowTypeId.Int64 => typeof(long),
                ArrowTypeId.UInt64 => typeof(ulong),
                ArrowTypeId.HalfFloat => typeof(Half),
                ArrowTypeId.Float => typeof(float),
                ArrowTypeId.Double => typeof(double),
                ArrowTypeId.String or ArrowTypeId.LargeString or ArrowTypeId.StringView =>
                    typeof(string),
                ArrowTypeId.Binary
                or ArrowTypeId.LargeBinary
                or ArrowTypeId.BinaryView
                or ArrowTypeId.FixedSizedBinary => typeof(byte[]),
                ArrowTypeId.Date32 => typeof(DateOnly),
                ArrowTypeId.Date64 or ArrowTypeId.Timestamp => typeof(DateTime),
                ArrowTypeId.Time32 or ArrowTypeId.Time64 => typeof(TimeOnly),
                ArrowTypeId.Duration => typeof(TimeSpan),
                ArrowTypeId.List or ArrowTypeId.LargeList or ArrowTypeId.FixedSizeList =>
                    typeof(object[]),
                ArrowTypeId.Map => typeof(KeyValuePair<object, object?>[]),
                ArrowTypeId.Struct => typeof(IReadOnlyDictionary<string, object?>),
                ArrowTypeId.Dictionary when dataType is DictionaryType dictionary => GetFieldType(
                    dictionary.ValueType
                ),
                ArrowTypeId.Decimal32
                or ArrowTypeId.Decimal64
                or ArrowTypeId.Decimal128
                or ArrowTypeId.Decimal256 => FitsInSystemDecimal(dataType)
                    ? typeof(decimal)
                    : typeof(DotRocksDecimal),
                _ => typeof(object),
            };

    /// <summary>
    /// Converts an Arrow decimal using the declared precision, so the materialized type always
    /// matches the type reported by <see cref="GetFieldType" />.
    /// </summary>
    private static object ParseDecimal(string text, IArrowType dataType) =>
        FitsInSystemDecimal(dataType)
            // The cast is required: DotRocksDecimal defines an implicit conversion from decimal,
            // so an unqualified conditional would widen the narrow branch to DotRocksDecimal.
            ? (object)decimal.Parse(text, NumberStyles.Number, CultureInfo.InvariantCulture)
            : DotRocksDecimal.Parse(text);

    /// <summary>
    /// Reports whether every value of a decimal type is representable as <see cref="decimal" />.
    /// </summary>
    /// <remarks>
    /// The largest <see cref="decimal" /> is a 29-digit value, so only 28 digits of declared
    /// precision are guaranteed to fit.
    /// </remarks>
    private static bool FitsInSystemDecimal(IArrowType dataType) =>
        GetDecimalPrecision(dataType) <= MaxSystemDecimalPrecision;

    private static int GetDecimalPrecision(IArrowType dataType) =>
        dataType switch
        {
            Decimal32Type value => value.Precision,
            Decimal64Type value => value.Precision,
            Decimal128Type value => value.Precision,
            Decimal256Type value => value.Precision,
            _ => 0,
        };

    private static object?[] GetList(IArrowArray values, int offset, int length)
    {
        var result = new object?[length];
        for (int index = 0; index < length; index++)
        {
            result[index] = NormalizeNestedValue(GetValue(values, offset + index));
        }

        return result;
    }

    private static KeyValuePair<object, object?>[] GetMap(MapArray array, int index)
    {
        int offset = array.ValueOffsets[index];
        int length = array.GetValueLength(index);
        var result = new KeyValuePair<object, object?>[length];
        for (int itemIndex = 0; itemIndex < length; itemIndex++)
        {
            object key =
                NormalizeNestedValue(GetValue(array.Keys, offset + itemIndex))
                ?? throw new InvalidOperationException("Arrow map keys cannot be null.");
            object? value = NormalizeNestedValue(GetValue(array.Values, offset + itemIndex));
            result[itemIndex] = new KeyValuePair<object, object?>(key, value);
        }

        return result;
    }

    private static object?[] GetFixedSizeList(FixedSizeListArray array, int index)
    {
        int length = ((FixedSizeListType)array.Data.DataType).ListSize;
        int offset = checked((array.Offset + index) * length);
        return GetList(array.Values, offset, length);
    }

    private static Dictionary<string, object?> GetStruct(StructArray array, int index)
    {
        var type = (StructType)array.Data.DataType;
        var result = new Dictionary<string, object?>(type.Fields.Count, StringComparer.Ordinal);
        for (int fieldIndex = 0; fieldIndex < type.Fields.Count; fieldIndex++)
        {
            result.Add(
                type.Fields[fieldIndex].Name,
                NormalizeNestedValue(GetValue(array.Fields[fieldIndex], index))
            );
        }

        return result;
    }

    private static int GetDictionaryIndex(DictionaryArray array, int index) =>
        GetFieldValue<int>(array.Indices, index);

    private static object? NormalizeNestedValue(object value) => value is DBNull ? null : value;
}
