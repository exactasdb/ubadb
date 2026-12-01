using UbaDb.Engine;

namespace UbaDb.Tests;

/// <summary>Base de datos temporal para los tests: se crea en un directorio nuevo y se borra al terminar.</summary>
public sealed class TestDb : IDisposable
{
    public string Directory { get; } = Path.Combine(Path.GetTempPath(), "ubadb_test_" + Guid.NewGuid().ToString("N"));
    public DatabaseOptions Options { get; }
    public Database Db { get; private set; }
    public Session Session { get; private set; }

    public TestDb(DatabaseOptions? options = null)
    {
        Options = options ?? new DatabaseOptions();
        Db = Database.Open(Directory, Options);
        Session = Db.CreateSession();
    }

    public QueryResult Exec(string sql) => Session.Execute(sql);

    /// <summary>Ejecuta una consulta y devuelve las filas como texto ("1|Ana|NULL") para comparar fácil.</summary>
    public List<string> Query(string sql) =>
        Exec(sql).Rows.Select(r => string.Join("|", r.Select(UbaDb.Common.Values.Format))).ToList();

    public object? Scalar(string sql) => Exec(sql).Rows[0][0];

    /// <summary>Cierra la base normalmente y la vuelve a abrir.</summary>
    public void Reopen()
    {
        Db.Dispose();
        Open();
    }

    /// <summary>Simula una caída (se pierden las páginas sucias del buffer) y vuelve a abrir.</summary>
    public void CrashAndReopen()
    {
        Db.SimulateCrash();
        Open();
    }

    private void Open()
    {
        Db = Database.Open(Directory, Options);
        Session = Db.CreateSession();
    }

    public void Dispose()
    {
        Db.Dispose();
        try { System.IO.Directory.Delete(Directory, recursive: true); } catch (IOException) { }
    }
}
