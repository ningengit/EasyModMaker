using System.Globalization;
using AssetsTools.NET;

namespace AssetBundleModifier;

/// <summary>
/// Reads and writes typed scalar values on <see cref="AssetTypeValueField"/> according to Unity's real serialized TypeTree type.
/// </summary>
public static class FieldValueCodec
{
    public static TField Read<TField>(AssetTypeValueField field, string displayPath)
    {
        object? raw = ReadRaw(field, typeof(TField), displayPath);
        if (raw is TField typed)
            return typed;

        return (TField)Convert.ChangeType(raw!, typeof(TField), CultureInfo.InvariantCulture);
    }

    public static void Write<TField>(AssetTypeValueField field, TField value, string displayPath)
    {
        WriteRaw(field, typeof(TField), value, displayPath);
    }

    public static void VerifyTypeCompatible(AssetTypeValueField field, Type expectedClrType, string displayPath)
    {
        // Validate by reading or matching template type without allocating or mutating state
        _ = ReadRaw(field, expectedClrType, displayPath);
    }

    public static object? ReadRaw(AssetTypeValueField field, Type targetType, string displayPath)
    {
        if (field == null || field.IsDummy)
            throw new ModPatchException($"Field '{displayPath}' does not exist.");

        AssetValueType vt = field.TemplateField.ValueType;
        string tt = field.TemplateField.Type ?? string.Empty;

        if (targetType == typeof(string))
        {
            EnsureStringField(vt, tt, displayPath);
            return field.AsString;
        }

        if (targetType == typeof(bool))
        {
            if (vt != AssetValueType.Bool && tt != "bool" && tt != "UInt8" && vt != AssetValueType.UInt8)
                throw new ModPatchException($"Field '{displayPath}' is '{tt}' ({vt}), not a boolean.");
            return field.AsBool;
        }

        if (targetType == typeof(float) || targetType == typeof(double))
        {
            if (vt == AssetValueType.Double || tt == "double")
                return targetType == typeof(float) ? (float)field.AsDouble : field.AsDouble;
            if (vt == AssetValueType.Float || tt == "float")
                return targetType == typeof(double) ? (double)field.AsFloat : field.AsFloat;
            if (IsIntegerField(vt, tt))
            {
                long intVal = ReadInt64(field);
                return targetType == typeof(double) ? (double)intVal : (float)intVal;
            }
            throw new ModPatchException($"Field '{displayPath}' is '{tt}' ({vt}), not a floating-point number.");
        }

        if (targetType == typeof(ulong))
        {
            EnsureIntegerField(vt, tt, displayPath);
            return ReadUInt64(field);
        }

        if (targetType == typeof(sbyte) || targetType == typeof(byte) ||
            targetType == typeof(short) || targetType == typeof(ushort) ||
            targetType == typeof(int) || targetType == typeof(uint) ||
            targetType == typeof(long))
        {
            EnsureIntegerField(vt, tt, displayPath);
            return ReadInt64(field);
        }

        throw new ModPatchException($"Unsupported scalar field type '{targetType.Name}' at '{displayPath}'.");
    }

    public static void WriteRaw(AssetTypeValueField field, Type valueType, object? value, string displayPath)
    {
        if (field == null || field.IsDummy)
            throw new ModPatchException($"Field '{displayPath}' does not exist.");

        AssetValueType vt = field.TemplateField.ValueType;
        string tt = field.TemplateField.Type ?? string.Empty;

        if (valueType == typeof(string))
        {
            EnsureStringField(vt, tt, displayPath);
            field.AsString = (string?)value ?? string.Empty;
            return;
        }

        if (valueType == typeof(bool))
        {
            if (vt != AssetValueType.Bool && tt != "bool" && tt != "UInt8" && vt != AssetValueType.UInt8)
                throw new ModPatchException($"Field '{displayPath}' is '{tt}' ({vt}), not a boolean.");
            field.AsBool = Convert.ToBoolean(value, CultureInfo.InvariantCulture);
            return;
        }

        if (valueType == typeof(float) || valueType == typeof(double))
        {
            double d = Convert.ToDouble(value, CultureInfo.InvariantCulture);
            if (vt == AssetValueType.Double || tt == "double")
                field.AsDouble = d;
            else if (vt == AssetValueType.Float || tt == "float")
                field.AsFloat = (float)d;
            else
                throw new ModPatchException($"Field '{displayPath}' is '{tt}' ({vt}), cannot write {valueType.Name}.");
            return;
        }

        if (valueType == typeof(ulong))
        {
            EnsureIntegerField(vt, tt, displayPath);
            WriteUInt64(field, Convert.ToUInt64(value, CultureInfo.InvariantCulture));
            return;
        }

        if (valueType == typeof(sbyte) || valueType == typeof(byte) ||
            valueType == typeof(short) || valueType == typeof(ushort) ||
            valueType == typeof(int) || valueType == typeof(uint) ||
            valueType == typeof(long))
        {
            EnsureIntegerField(vt, tt, displayPath);
            WriteInt64(field, Convert.ToInt64(value, CultureInfo.InvariantCulture));
            return;
        }

        throw new ModPatchException($"Unsupported scalar value type '{valueType.Name}' at '{displayPath}'.");
    }

    public static long ReadInt64(AssetTypeValueField field)
    {
        if (field.TemplateField.ValueType != AssetValueType.None)
        {
            return field.TemplateField.ValueType switch
            {
                AssetValueType.Int8 => field.AsSByte,
                AssetValueType.UInt8 => field.AsByte,
                AssetValueType.Int16 => field.AsShort,
                AssetValueType.UInt16 => field.AsUShort,
                AssetValueType.Int32 => field.AsInt,
                AssetValueType.UInt32 => field.AsUInt,
                AssetValueType.Int64 => field.AsLong,
                AssetValueType.UInt64 => checked((long)field.AsULong),
                _ => field.AsInt
            };
        }

        return field.TemplateField.Type switch
        {
            "SInt8" => field.AsSByte,
            "UInt8" or "char" => field.AsByte,
            "SInt16" or "short" => field.AsShort,
            "UInt16" or "unsigned short" => field.AsUShort,
            "unsigned int" or "UInt32" => field.AsUInt,
            "UInt64" or "FileSize" => checked((long)field.AsULong),
            "SInt64" or "Int64" => field.AsLong,
            _ => field.AsInt
        };
    }

    public static ulong ReadUInt64(AssetTypeValueField field)
    {
        if (field.TemplateField.ValueType == AssetValueType.UInt64 || field.TemplateField.Type is "UInt64" or "FileSize")
            return field.AsULong;

        return checked((ulong)ReadInt64(field));
    }

    public static void WriteInt64(AssetTypeValueField field, long value)
    {
        if (field.TemplateField.ValueType != AssetValueType.None)
        {
            switch (field.TemplateField.ValueType)
            {
                case AssetValueType.Int8: field.AsSByte = checked((sbyte)value); return;
                case AssetValueType.UInt8: field.AsByte = checked((byte)value); return;
                case AssetValueType.Int16: field.AsShort = checked((short)value); return;
                case AssetValueType.UInt16: field.AsUShort = checked((ushort)value); return;
                case AssetValueType.Int32: field.AsInt = checked((int)value); return;
                case AssetValueType.UInt32: field.AsUInt = checked((uint)value); return;
                case AssetValueType.Int64: field.AsLong = value; return;
                case AssetValueType.UInt64: field.AsULong = checked((ulong)value); return;
            }
        }

        switch (field.TemplateField.Type)
        {
            case "SInt8": field.AsSByte = checked((sbyte)value); break;
            case "UInt8":
            case "char": field.AsByte = checked((byte)value); break;
            case "SInt16":
            case "short": field.AsShort = checked((short)value); break;
            case "UInt16":
            case "unsigned short": field.AsUShort = checked((ushort)value); break;
            case "unsigned int":
            case "UInt32": field.AsUInt = checked((uint)value); break;
            case "UInt64":
            case "FileSize": field.AsULong = checked((ulong)value); break;
            case "SInt64":
            case "Int64": field.AsLong = value; break;
            default: field.AsInt = checked((int)value); break;
        }
    }

    public static void WriteUInt64(AssetTypeValueField field, ulong value)
    {
        if (field.TemplateField.ValueType == AssetValueType.UInt64 || field.TemplateField.Type is "UInt64" or "FileSize")
        {
            field.AsULong = value;
            return;
        }

        WriteInt64(field, checked((long)value));
    }

    private static void EnsureStringField(AssetValueType vt, string tt, string displayPath)
    {
        if (vt != AssetValueType.String && tt != "string")
            throw new ModPatchException($"Field '{displayPath}' is '{tt}' ({vt}), not a string.");
    }

    private static void EnsureIntegerField(AssetValueType vt, string tt, string displayPath)
    {
        if (!IsIntegerField(vt, tt))
            throw new ModPatchException($"Field '{displayPath}' is '{tt}' ({vt}), not an integer field.");
    }

    private static bool IsIntegerField(AssetValueType vt, string tt)
    {
        if (vt is AssetValueType.Int8 or AssetValueType.UInt8 or
            AssetValueType.Int16 or AssetValueType.UInt16 or
            AssetValueType.Int32 or AssetValueType.UInt32 or
            AssetValueType.Int64 or AssetValueType.UInt64)
            return true;

        return tt is "int" or "SInt32" or "unsigned int" or "UInt32"
            or "SInt64" or "Int64" or "UInt64" or "FileSize"
            or "SInt16" or "short" or "UInt16" or "unsigned short"
            or "SByte" or "SInt8" or "UInt8" or "char";
    }
}
