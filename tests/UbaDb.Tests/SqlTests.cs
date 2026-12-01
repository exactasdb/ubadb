using UbaDb.Common;
using UbaDb.Engine;

namespace UbaDb.Tests;

public class SqlTests : IDisposable
{
    private readonly TestDb _db = new();

    public SqlTests()
    {
        _db.Session.ExecuteScript("""
            CREATE TABLE carreras (id INT PRIMARY KEY, nombre TEXT NOT NULL);
            CREATE TABLE alumnos (padron INT PRIMARY KEY, nombre VARCHAR(50) NOT NULL, carrera_id INT, promedio DOUBLE, activo BOOL);
            INSERT INTO carreras VALUES (1, 'Computación'), (2, 'Informática'), (3, 'Datos');
            INSERT INTO alumnos VALUES
                (100, 'Ana', 1, 8.5, TRUE),
                (101, 'Bruno', 1, 6.0, TRUE),
                (102, 'Carla', 2, 9.0, TRUE),
                (103, 'Diego', 2, 7.0, FALSE),
                (104, 'Elena', NULL, NULL, TRUE);
            """);
    }

    public void Dispose() => _db.Dispose();

    private string Plan(string sql) =>
        string.Join("\n", _db.Exec("EXPLAIN " + sql).Rows.Select(r => (string)r[0]!));

    private static string PhysicalPart(string plan) => plan[plan.IndexOf("== Plan físico ==", StringComparison.Ordinal)..];

    [Fact]
    public void Select_con_where_order_y_limit()
    {
        Assert.Equal(new[] { "Carla|9", "Ana|8.5" },
            _db.Query("SELECT nombre, promedio FROM alumnos WHERE promedio > 6.5 AND activo ORDER BY promedio DESC LIMIT 2"));
        Assert.Equal(new[] { "102", "103" },
            _db.Query("SELECT padron FROM alumnos ORDER BY padron LIMIT 2 OFFSET 2"));
    }

    [Fact]
    public void Select_asterisco_y_nombres_de_columnas()
    {
        var result = _db.Exec("SELECT *, promedio * 2 AS doble FROM alumnos WHERE padron = 100");
        Assert.Equal(new[] { "padron", "nombre", "carrera_id", "promedio", "activo", "doble" }, result.Columns);
        Assert.Equal(new object?[] { 100L, "Ana", 1L, 8.5, true, 17.0 }, result.Rows.Single());
    }

    [Fact]
    public void Expresiones_y_funciones()
    {
        Assert.Equal("7|2.5|1|HOLA|4|x", _db.Query("SELECT 1 + 2 * 3, 5 / 2.0, 7 % 2, UPPER('hola'), LENGTH('hola'), COALESCE(NULL, 'x')").Single());
        Assert.Equal(new[] { "Ana", "Carla", "Elena" },
            _db.Query("SELECT nombre FROM alumnos WHERE nombre LIKE '%a' ORDER BY nombre"));
        Assert.Equal(new[] { "100", "103" },
            _db.Query("SELECT padron FROM alumnos WHERE padron IN (100, 103, 999) ORDER BY 1"));
        Assert.Equal(new[] { "101", "102" },
            _db.Query("SELECT padron FROM alumnos WHERE padron BETWEEN 101 AND 102 ORDER BY padron"));
    }

    [Fact]
    public void Los_null_siguen_la_logica_de_tres_valores()
    {
        // promedio = NULL no es verdadero para nadie; ni siquiera NOT (...) lo rescata.
        Assert.Empty(_db.Query("SELECT nombre FROM alumnos WHERE promedio = NULL"));
        Assert.Equal(4, _db.Query("SELECT nombre FROM alumnos WHERE promedio > 0 OR promedio <= 0").Count);
        Assert.Equal(new[] { "Elena" }, _db.Query("SELECT nombre FROM alumnos WHERE promedio IS NULL"));
        Assert.Equal(4, _db.Query("SELECT nombre FROM alumnos WHERE carrera_id IS NOT NULL").Count);
        Assert.Equal("NULL", _db.Query("SELECT promedio + 1 FROM alumnos WHERE padron = 104").Single());
    }

    [Fact]
    public void Join_con_hash_join_y_con_producto_cartesiano()
    {
        var expected = new[] { "Ana|Computación", "Bruno|Computación", "Carla|Informática", "Diego|Informática" };
        Assert.Equal(expected, _db.Query(
            "SELECT a.nombre, c.nombre FROM alumnos a JOIN carreras c ON a.carrera_id = c.id ORDER BY a.nombre"));
        // Sintaxis vieja (producto cartesiano + WHERE): el optimizador la convierte en un join.
        Assert.Equal(expected, _db.Query(
            "SELECT a.nombre, c.nombre FROM alumnos a, carreras c WHERE a.carrera_id = c.id ORDER BY a.nombre"));
        Assert.Equal(15L, _db.Scalar("SELECT COUNT(*) FROM alumnos, carreras"));
    }

    [Fact]
    public void Join_con_condicion_que_no_es_de_igualdad_usa_nested_loop()
    {
        Assert.Equal(new[] { "1|2", "1|3", "2|3" },
            _db.Query("SELECT x.id, y.id FROM carreras x JOIN carreras y ON x.id < y.id ORDER BY x.id, y.id"));
        Assert.Contains("NestedLoopJoin", Plan("SELECT * FROM carreras x JOIN carreras y ON x.id < y.id"));
    }

    [Fact]
    public void Agregaciones_con_group_by_y_having()
    {
        Assert.Equal("5|4|30.5|7.625|6|9", _db.Query(
            "SELECT COUNT(*), COUNT(promedio), SUM(promedio), AVG(promedio), MIN(promedio), MAX(promedio) FROM alumnos").Single());

        Assert.Equal(new[] { "NULL|1|NULL", "1|2|7.25", "2|2|8" }, _db.Query(
            "SELECT carrera_id, COUNT(*) AS n, AVG(promedio) FROM alumnos GROUP BY carrera_id ORDER BY carrera_id"));

        Assert.Equal(new[] { "Informática|8" }, _db.Query("""
            SELECT c.nombre, AVG(a.promedio) AS prom
            FROM alumnos a JOIN carreras c ON a.carrera_id = c.id
            GROUP BY c.nombre HAVING AVG(a.promedio) > 7.5 ORDER BY prom DESC
            """));

        Assert.Equal(2L, _db.Scalar("SELECT COUNT(DISTINCT carrera_id) FROM alumnos"));
        Assert.Equal(0L, _db.Scalar("SELECT COUNT(*) FROM alumnos WHERE padron > 1000"));
        Assert.Equal(6L, _db.Scalar("SELECT SUM(id) FROM carreras")); // suma de enteros => entero
    }

    [Fact]
    public void Una_columna_fuera_del_group_by_es_un_error()
    {
        var ex = Assert.Throws<DbException>(() => _db.Exec("SELECT nombre, COUNT(*) FROM alumnos GROUP BY carrera_id"));
        Assert.Contains("GROUP BY", ex.Message);
    }

    [Fact]
    public void Distinct_elimina_duplicados()
    {
        Assert.Equal(new[] { "NULL", "1", "2" }, _db.Query("SELECT DISTINCT carrera_id FROM alumnos ORDER BY carrera_id"));
    }

    [Fact]
    public void Update_y_delete()
    {
        Assert.Equal(2, _db.Exec("UPDATE alumnos SET promedio = promedio + 1, activo = FALSE WHERE carrera_id = 1").RowsAffected);
        Assert.Equal(new[] { "100|9.5|false", "101|7|false" },
            _db.Query("SELECT padron, promedio, activo FROM alumnos WHERE carrera_id = 1 ORDER BY padron"));

        Assert.Equal(1, _db.Exec("DELETE FROM alumnos WHERE padron = 103").RowsAffected);
        Assert.Equal(4L, _db.Scalar("SELECT COUNT(*) FROM alumnos"));
        Assert.Empty(_db.Query("SELECT * FROM alumnos WHERE padron = 103"));
    }

    [Fact]
    public void Restricciones_de_integridad()
    {
        Assert.Throws<ConstraintException>(() => _db.Exec("INSERT INTO alumnos VALUES (100, 'Repetido', 1, 5.0, TRUE)"));
        Assert.Throws<ConstraintException>(() => _db.Exec("INSERT INTO alumnos (padron) VALUES (200)")); // nombre NOT NULL
        Assert.Throws<ConstraintException>(() => _db.Exec("UPDATE alumnos SET padron = 101 WHERE padron = 100"));
        Assert.Throws<DbException>(() => _db.Exec("INSERT INTO alumnos VALUES ('texto', 'X', 1, 5.0, TRUE)"));
        Assert.Equal(5L, _db.Scalar("SELECT COUNT(*) FROM alumnos"));

        // Un INSERT de varias filas es atómico: si falla una, no queda ninguna.
        Assert.Throws<ConstraintException>(() => _db.Exec("INSERT INTO carreras VALUES (10, 'A'), (11, 'B'), (1, 'Repetida')"));
        Assert.Equal(3L, _db.Scalar("SELECT COUNT(*) FROM carreras"));
        Assert.Empty(_db.Query("SELECT * FROM carreras WHERE id = 10")); // tampoco quedó en el índice
    }

    [Fact]
    public void El_planificador_usa_el_indice_de_la_clave_primaria()
    {
        string plan = PhysicalPart(Plan("SELECT nombre FROM alumnos WHERE padron = 102 AND activo"));
        Assert.Contains("IndexScan alumnos usando pk_alumnos (padron = 102)", plan);
        Assert.Contains("Filter (alumnos.activo)", plan);
        Assert.DoesNotContain("SeqScan", plan);
        Assert.Equal(new[] { "Carla" }, _db.Query("SELECT nombre FROM alumnos WHERE padron = 102 AND activo"));
    }

    [Fact]
    public void El_planificador_usa_indices_para_rangos()
    {
        _db.Exec("CREATE INDEX idx_prom ON alumnos (promedio)");
        string sql = "SELECT nombre FROM alumnos WHERE promedio >= 7 AND promedio < 9 ORDER BY nombre";
        Assert.Contains("IndexScan alumnos usando idx_prom (promedio >= 7 AND promedio < 9)", Plan(sql));
        Assert.Equal(new[] { "Ana", "Diego" }, _db.Query(sql));

        _db.Exec("DROP INDEX idx_prom");
        Assert.Contains("SeqScan alumnos", Plan(sql));
        Assert.Equal(new[] { "Ana", "Diego" }, _db.Query(sql));
    }

    [Fact]
    public void El_optimizador_baja_los_filtros_y_arma_un_hash_join()
    {
        string plan = Plan("SELECT a.nombre FROM alumnos a, carreras c WHERE a.carrera_id = c.id AND c.nombre = 'Datos' AND a.padron = 100");
        string physical = PhysicalPart(plan);
        Assert.Contains("HashJoin (a.carrera_id = c.id)", physical);
        Assert.Contains("IndexScan alumnos usando pk_alumnos (padron = 100)", physical);
        Assert.Contains("Filter (c.nombre = 'Datos')", physical);
        Assert.DoesNotContain("producto cartesiano", physical);
    }

    [Fact]
    public void Un_indice_unico_rechaza_duplicados_existentes_y_futuros()
    {
        Assert.Throws<ConstraintException>(() => _db.Exec("CREATE UNIQUE INDEX u_carrera ON alumnos (carrera_id)"));
        _db.Exec("CREATE UNIQUE INDEX u_nombre ON alumnos (nombre)");
        Assert.Throws<ConstraintException>(() => _db.Exec("INSERT INTO alumnos VALUES (300, 'Ana', 1, 5.0, TRUE)"));
    }

    [Fact]
    public void Muchas_filas_ocupan_varias_paginas_y_los_updates_las_mueven()
    {
        _db.Exec("CREATE TABLE t (id INT PRIMARY KEY, texto TEXT)");
        _db.Exec("BEGIN");
        for (int i = 0; i < 500; i++) _db.Exec($"INSERT INTO t VALUES ({i}, 'fila número {i}')");
        _db.Exec("COMMIT");
        Assert.True(_db.Db.FindTable("t")!.Heap.PageCount > 1);

        // Al agrandar las filas dejan de entrar en su página y hay que moverlas (cambia el RID).
        string largo = new('x', 300);
        Assert.Equal(500, _db.Exec($"UPDATE t SET texto = '{largo}'").RowsAffected);
        Assert.Equal(500L, _db.Scalar("SELECT COUNT(*) FROM t"));
        Assert.Equal(500L, _db.Scalar($"SELECT COUNT(*) FROM t WHERE texto = '{largo}'"));
        Assert.Equal(largo, _db.Scalar("SELECT texto FROM t WHERE id = 250")); // el índice apunta al RID nuevo

        Assert.Equal(250, _db.Exec("DELETE FROM t WHERE id % 2 = 0").RowsAffected);
        Assert.Equal(new[] { "1", "3", "5" }, _db.Query("SELECT id FROM t WHERE id < 6 ORDER BY id"));
    }

    [Fact]
    public void Funciona_con_un_buffer_pool_minimo()
    {
        using var small = new TestDb(new DatabaseOptions { BufferPoolSize = 2, ReplacementStrategy = "clock" });
        small.Exec("CREATE TABLE t (id INT PRIMARY KEY, texto TEXT)");
        small.Exec("BEGIN");
        for (int i = 0; i < 400; i++) small.Exec($"INSERT INTO t VALUES ({i}, '{new string('y', 100)}')");
        small.Exec("COMMIT");
        Assert.Equal(400L, small.Scalar("SELECT COUNT(*) FROM t"));
        Assert.Equal(79800L, small.Scalar("SELECT SUM(id) FROM t"));
        Assert.True(small.Db.Buffer.Stats.Evictions > 0);
    }

    [Fact]
    public void Errores_de_sintaxis_y_de_nombres()
    {
        Assert.Throws<SqlSyntaxException>(() => _db.Exec("SELEC * FROM alumnos"));
        Assert.Throws<SqlSyntaxException>(() => _db.Exec("SELECT * FROM"));
        Assert.Throws<DbException>(() => _db.Exec("SELECT * FROM inexistente"));
        Assert.Throws<DbException>(() => _db.Exec("SELECT inexistente FROM alumnos"));
        Assert.Throws<DbException>(() => _db.Exec("SELECT nombre FROM alumnos a JOIN carreras c ON a.carrera_id = c.id")); // ambigua
    }

    [Fact]
    public void Drop_table()
    {
        _db.Exec("DROP TABLE alumnos");
        Assert.Throws<DbException>(() => _db.Exec("SELECT * FROM alumnos"));
        _db.Exec("DROP TABLE IF EXISTS alumnos");
        _db.Exec("CREATE TABLE alumnos (x INT)");
        Assert.Equal(0L, _db.Scalar("SELECT COUNT(*) FROM alumnos"));
    }
}
