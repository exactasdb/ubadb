using System.Text.Json;
using System.Text.Json.Serialization;
using UbaDb.Common;

namespace UbaDb.Catalog;

public sealed class ColumnDef
{
    public string Name { get; set; } = "";
    public DbType Type { get; set; }
    public bool NotNull { get; set; }
    public bool PrimaryKey { get; set; }
}

public sealed class IndexDef
{
    public string Name { get; set; } = "";
    public string Column { get; set; } = "";
    public bool Unique { get; set; }
}

public sealed class TableDef
{
    /// <summary>Identificador de la tabla; también es el FileId de su heap file.</summary>
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public List<ColumnDef> Columns { get; set; } = new();
    public List<IndexDef> Indexes { get; set; } = new();
}

/// <summary>
/// Catálogo (diccionario de datos): describe las tablas, columnas e índices existentes.
/// Se guarda como JSON en catalog.json para que sea fácil de inspeccionar a mano.
/// (En un motor real el catálogo se guarda en tablas del propio sistema.)
/// </summary>
public sealed class CatalogData
{
    public int NextTableId { get; set; } = 1;
    public List<TableDef> Tables { get; set; } = new();

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public static CatalogData Load(string path)
    {
        if (!File.Exists(path)) return new CatalogData();
        return JsonSerializer.Deserialize<CatalogData>(File.ReadAllText(path), JsonOptions) ?? new CatalogData();
    }

    public void Save(string path)
    {
        // Se escribe en un archivo temporal, se fuerza a disco y recién entonces se renombra.
        // Sin el fsync, una caída del sistema operativo podría dejar el renombre hecho pero el
        // contenido sin escribir, es decir, un catalog.json vacío o truncado.
        string tmp = path + ".tmp";
        using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            fs.Write(JsonSerializer.SerializeToUtf8Bytes(this, JsonOptions));
            fs.Flush(flushToDisk: true);
        }
        File.Move(tmp, path, overwrite: true);
    }
}
