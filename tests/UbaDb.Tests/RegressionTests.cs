using UbaDb.Common;
using UbaDb.Engine;
using UbaDb.Index;
using UbaDb.Storage;

namespace UbaDb.Tests;

/// <summary>
/// Regresiones de cuatro problemas corregidos: índices tras un UPDATE fallido, durabilidad del
/// catálogo, carreras en el DDL y unicidad verificada al final de la sentencia.
/// </summary>
public class RegressionTests : IDisposable
{
    private readonly TestDb _db = new();

    public RegressionTests()
    {
        _db.Session.ExecuteScript("""
            CREATE TABLE t (id INT PRIMARY KEY, nombre TEXT);
            INSERT INTO t VALUES (1, 'a'), (2, 'b'), (3, 'c');
            """);
    }

    public void Dispose() => _db.Dispose();

    private List<string> Ids() => _db.Query("SELECT id FROM t ORDER BY id");

    // ---------- UPDATE fallido e índices ----------

    [Fact]
    public void Un_UPDATE_con_una_fila_demasiado_grande_no_deja_entradas_duplicadas_en_el_indice()
    {
        string enorme = new('x', 5000);
        Assert.Throws<DbException>(() => _db.Exec($"UPDATE t SET nombre = '{enorme}' WHERE id = 1"));

        // La búsqueda por índice devuelve la fila una sola vez.
        Assert.Equal(new[] { "1|a" }, _db.Query("SELECT id, nombre FROM t WHERE id = 1"));

        // Si quedara una entrada huérfana, la clave 1 seguiría "ocupada" después del DELETE.
        _db.Exec("DELETE FROM t WHERE id = 1");
        Assert.Empty(_db.Query("SELECT id FROM t WHERE id = 1"));
        _db.Exec("INSERT INTO t VALUES (1, 'otra vez')");
        Assert.Equal(new[] { "1|otra vez" }, _db.Query("SELECT id, nombre FROM t WHERE id = 1"));
    }

    [Fact]
    public void Un_UPDATE_que_mueve_la_fila_y_se_deshace_deja_el_indice_consistente()
    {
        string largo = new('y', 3000); // no entra en su página: la fila se mueve a otra
        _db.Exec("BEGIN");
        _db.Exec($"UPDATE t SET nombre = '{largo}' WHERE id = 2");
        _db.Exec("ROLLBACK");

        Assert.Equal(new[] { "2|b" }, _db.Query("SELECT id, nombre FROM t WHERE id = 2"));
        _db.Exec("DELETE FROM t WHERE id = 2");
        _db.Exec("INSERT INTO t VALUES (2, 'nueva')");
        Assert.Equal(new[] { "2|nueva" }, _db.Query("SELECT id, nombre FROM t WHERE id = 2"));
    }

    [Fact]
    public void El_arbol_no_duplica_una_entrada_que_ya_existe()
    {
        var tree = new BPlusTree(order: 4);
        var rid = new RecordId(new PageId(1, 0), 0);
        Assert.True(tree.Insert(10L, rid));
        Assert.False(tree.Insert(10L, rid));
        Assert.Equal(1, tree.EntryCount);
        Assert.Single(tree.Find(10L));
    }

    // ---------- Unicidad al final de la sentencia ----------

    [Fact]
    public void Un_UPDATE_que_corre_todas_las_claves_es_valido()
    {
        _db.Exec("UPDATE t SET id = id + 1");
        Assert.Equal(new[] { "2", "3", "4" }, Ids());
        Assert.Equal(new[] { "a" }, _db.Query("SELECT nombre FROM t WHERE id = 2"));
    }

    [Fact]
    public void Un_UPDATE_que_intercambia_claves_es_valido()
    {
        _db.Exec("UPDATE t SET id = 4 - id");
        Assert.Equal(new[] { "1|c", "2|b", "3|a" }, _db.Query("SELECT id, nombre FROM t ORDER BY id"));
        Assert.Equal(new[] { "c" }, _db.Query("SELECT nombre FROM t WHERE id = 1"));
    }

    [Fact]
    public void Un_UPDATE_que_deja_claves_repetidas_se_rechaza_completo()
    {
        Assert.Throws<ConstraintException>(() => _db.Exec("UPDATE t SET id = 9 WHERE id >= 2"));
        Assert.Throws<ConstraintException>(() => _db.Exec("UPDATE t SET id = 3 WHERE id = 1"));
        Assert.Equal(new[] { "1", "2", "3" }, Ids());
    }

    // ---------- Carreras en el DDL ----------

    [Fact]
    public void Dos_sesiones_no_pueden_crear_la_misma_tabla_a_la_vez()
    {
        const int sesiones = 8;
        using var barrera = new Barrier(sesiones);
        var resultados = Enumerable.Range(0, sesiones).Select(_ => Task.Run(() =>
        {
            var session = _db.Db.CreateSession();
            barrera.SignalAndWait();
            try { session.Execute("CREATE TABLE nueva (id INT)"); return true; }
            catch (DbException) { return false; }
        })).ToArray();
        Task.WaitAll(resultados);

        Assert.Equal(1, resultados.Count(r => r.Result));
        _db.Reopen();
        Assert.Single(_db.Db.Tables, t => t.Name == "nueva");
    }

    [Fact]
    public void Dos_sesiones_no_pueden_crear_indices_con_el_mismo_nombre_a_la_vez()
    {
        const int sesiones = 8;
        for (int i = 0; i < sesiones; i++) _db.Exec($"CREATE TABLE r{i} (v INT)");

        using var barrera = new Barrier(sesiones);
        var resultados = Enumerable.Range(0, sesiones).Select(i => Task.Run(() =>
        {
            var session = _db.Db.CreateSession();
            barrera.SignalAndWait();
            try { session.Execute($"CREATE INDEX idx_v ON r{i} (v)"); return true; }
            catch (DbException) { return false; }
        })).ToArray();
        Task.WaitAll(resultados);

        Assert.Equal(1, resultados.Count(r => r.Result));
        Assert.Equal(1, _db.Db.Tables.Sum(t => t.Def.Indexes.Count(ix => ix.Name == "idx_v")));
    }
}

/// <summary>Durabilidad del catálogo: los Id de tabla no se reutilizan y no se pisan archivos.</summary>
public class CatalogDurabilityTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ubadb_test_" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public void Un_catalogo_atrasado_no_reutiliza_el_Id_ni_vacia_el_archivo_de_otra_tabla()
    {
        string catalogo = Path.Combine(_dir, "catalog.json");
        string copia = Path.Combine(_dir, "catalog.viejo");

        using (var db = Database.Open(_dir))
        {
            db.CreateSession().Execute("CREATE TABLE a (id INT)");
            File.Copy(catalogo, copia);
            db.CreateSession().ExecuteScript("""
                CREATE TABLE b (id INT);
                INSERT INTO b VALUES (1), (2), (3);
                """);
        }
        string archivoB = Path.Combine(_dir, "table_2.dat");
        long tamanio = new FileInfo(archivoB).Length;
        Assert.True(tamanio > 0);

        // Simula que el catálogo quedó atrás: no registra la tabla b, pero su archivo existe.
        File.Copy(copia, catalogo, overwrite: true);
        using (var db = Database.Open(_dir))
        {
            db.CreateSession().Execute("CREATE TABLE c (id INT)");
            Assert.Equal(3, db.FindTable("c")!.Def.Id);
        }
        Assert.Equal(tamanio, new FileInfo(archivoB).Length);
    }

    [Fact]
    public void CreateFile_falla_si_el_archivo_ya_existe()
    {
        using var disk = new DiskManager(_dir);
        disk.CreateFile(7);
        Assert.Throws<DbException>(() => disk.CreateFile(7));
        Assert.Equal(7, disk.MaxFileId());
    }
}
