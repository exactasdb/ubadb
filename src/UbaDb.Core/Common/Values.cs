using System.Globalization;

namespace UbaDb.Common;

/// <summary>Tipos de datos soportados por el motor.</summary>
public enum DbType
{
    Int,     // se representa en memoria como long
    Double,  // double
    Text,    // string
    Bool     // bool
}

/// <summary>
/// Utilidades para trabajar con valores. Un valor es un <c>object?</c> que puede ser
/// <c>long</c>, <c>double</c>, <c>string</c>, <c>bool</c> o <c>null</c> (NULL de SQL).
/// Una fila es simplemente un <c>object?[]</c>.
/// </summary>
public static class Values
{
    public static bool IsNumeric(object v) => v is long or double;

    public static double ToDouble(object v) => v is long l ? l : (double)v;

    /// <summary>¿Se pueden comparar entre sí dos valores no nulos?</summary>
    public static bool AreComparable(object a, object b) =>
        (IsNumeric(a) && IsNumeric(b)) || a.GetType() == b.GetType();

    /// <summary>Orden total entre valores. NULL se considera menor que cualquier otro valor.</summary>
    public static int Compare(object? a, object? b)
    {
        if (a is null) return b is null ? 0 : -1;
        if (b is null) return 1;
        if (a is long la && b is long lb) return la.CompareTo(lb);
        if (IsNumeric(a) && IsNumeric(b)) return ToDouble(a).CompareTo(ToDouble(b));
        if (a is string sa && b is string sb) return Math.Sign(string.CompareOrdinal(sa, sb));
        if (a is bool ba && b is bool bb) return ba.CompareTo(bb);
        throw new DbException($"No se pueden comparar valores de tipo {TypeName(a)} y {TypeName(b)}");
    }

    public static string TypeName(object? v) => v switch
    {
        null => "NULL",
        long => "INT",
        double => "DOUBLE",
        string => "TEXT",
        bool => "BOOL",
        _ => v.GetType().Name
    };

    /// <summary>Convierte un valor al tipo de la columna destino, o falla si no es compatible.</summary>
    public static object? Coerce(object? v, DbType type, string column)
    {
        if (v is null) return null;
        switch (type)
        {
            case DbType.Int:
                if (v is long) return v;
                if (v is double d && Math.Floor(d) == d && Math.Abs(d) < 9e18) return (long)d;
                break;
            case DbType.Double:
                if (v is double) return v;
                if (v is long l) return (double)l;
                break;
            case DbType.Text:
                if (v is string) return v;
                break;
            case DbType.Bool:
                if (v is bool) return v;
                break;
        }
        throw new DbException(
            $"El valor {Format(v)} ({TypeName(v)}) no es compatible con la columna '{column}' de tipo {type.ToString().ToUpperInvariant()}");
    }

    public static string Format(object? v) => v switch
    {
        null => "NULL",
        long l => l.ToString(CultureInfo.InvariantCulture),
        double d => d.ToString("0.############", CultureInfo.InvariantCulture),
        bool b => b ? "true" : "false",
        _ => v.ToString() ?? ""
    };
}

/// <summary>
/// Comparador de claves compuestas (usado por HashJoin, GROUP BY y DISTINCT).
/// Trata 1 (INT) y 1.0 (DOUBLE) como iguales, y dos NULL como iguales.
/// </summary>
public sealed class RowKeyComparer : IEqualityComparer<object?[]>
{
    public static readonly RowKeyComparer Instance = new();

    public bool Equals(object?[]? x, object?[]? y)
    {
        if (x is null || y is null) return ReferenceEquals(x, y);
        if (x.Length != y.Length) return false;
        for (int i = 0; i < x.Length; i++)
        {
            object? a = x[i], b = y[i];
            if (a is null || b is null)
            {
                if (a is null && b is null) continue;
                return false;
            }
            if (!Values.AreComparable(a, b) || Values.Compare(a, b) != 0) return false;
        }
        return true;
    }

    public int GetHashCode(object?[] key)
    {
        var hash = new HashCode();
        foreach (var v in key)
        {
            hash.Add(v switch
            {
                null => 0,
                long l => ((double)l).GetHashCode(),
                _ => v.GetHashCode()
            });
        }
        return hash.ToHashCode();
    }
}
