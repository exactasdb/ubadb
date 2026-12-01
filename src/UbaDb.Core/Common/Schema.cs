namespace UbaDb.Common;

/// <summary>
/// Columna de un esquema. <see cref="Table"/> es el alias de la tabla de origen (o null si la
/// columna es calculada). <see cref="Type"/> es null cuando el tipo no se conoce estáticamente.
/// </summary>
public sealed record Column(string Name, DbType? Type = null, string? Table = null);

/// <summary>Esquema: lista ordenada de columnas que produce un operador o que tiene una tabla.</summary>
public sealed class Schema
{
    public static readonly Schema Empty = new(Array.Empty<Column>());

    public IReadOnlyList<Column> Columns { get; }
    public int Count => Columns.Count;

    public Schema(IEnumerable<Column> columns) => Columns = columns.ToList();

    public static Schema Concat(Schema a, Schema b) => new(a.Columns.Concat(b.Columns));

    /// <summary>
    /// Busca una columna por nombre (y opcionalmente por tabla). Devuelve null si no existe
    /// y lanza un error si la referencia es ambigua.
    /// </summary>
    public int? TryResolve(string? table, string name)
    {
        int? found = null;
        for (int i = 0; i < Columns.Count; i++)
        {
            var c = Columns[i];
            if (!c.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) continue;
            if (table is not null && !string.Equals(c.Table, table, StringComparison.OrdinalIgnoreCase)) continue;
            if (found is not null)
                throw new DbException($"La columna '{name}' es ambigua; calificala con el nombre de la tabla");
            found = i;
        }
        return found;
    }

    public int Resolve(string? table, string name) =>
        TryResolve(table, name)
        ?? throw new DbException($"No existe la columna '{(table is null ? name : table + "." + name)}'");

    public override string ToString() =>
        "(" + string.Join(", ", Columns.Select(c => c.Table is null ? c.Name : $"{c.Table}.{c.Name}")) + ")";
}
