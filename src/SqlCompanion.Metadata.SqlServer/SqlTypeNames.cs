namespace SqlCompanion.Metadata.SqlServer;

/// <summary>Display names for SQL Server types from <c>sys.types</c> plus a column's length, precision and scale.</summary>
public static class SqlTypeNames
{
    /// <param name="typeName">The type's name in <c>sys.types</c> (lower case for system types).</param>
    /// <param name="maxLength">Bytes; -1 for <c>max</c>.</param>
    /// <param name="precision">Decimal precision.</param>
    /// <param name="scale">Decimal scale, or fractional-seconds precision for time types.</param>
    /// <param name="isUserDefined">Alias and table types are shown by name only.</param>
    public static string Format(string typeName, int maxLength, int precision, int scale, bool isUserDefined)
    {
        ArgumentNullException.ThrowIfNull(typeName);
        if (isUserDefined)
        {
            return typeName;
        }

        return typeName.ToLowerInvariant() switch
        {
            "varchar" or "char" or "varbinary" or "binary" => $"{typeName}({Length(maxLength, 1)})",
            "nvarchar" or "nchar" => $"{typeName}({Length(maxLength, 2)})",
            "decimal" or "numeric" => $"{typeName}({precision},{scale})",
            "datetime2" or "time" or "datetimeoffset" => $"{typeName}({scale})",
            _ => typeName,
        };
    }

    private static string Length(int maxLength, int bytesPerCharacter) =>
        maxLength < 0 ? "max" : (maxLength / bytesPerCharacter).ToString(System.Globalization.CultureInfo.InvariantCulture);
}
