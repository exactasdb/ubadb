using UbaDb.Common;
using UbaDb.Engine;
using UbaDb.Wal;

namespace UbaDb.Tests;

public class TransactionTests : IDisposable
{
    private readonly TestDb _db = new(new DatabaseOptions { LockTimeoutMs = 5000 });

    public TransactionTests()
    {
        _db.Session.ExecuteScript("""
            CREATE TABLE cuentas (id INT PRIMARY KEY, titular TEXT NOT NULL, saldo INT);
            INSERT INTO cuentas VALUES (1, 'Ana', 100), (2, 'Bruno', 200), (3, 'Carla', 300);
            """);
    }

    public void Dispose() => _db.Dispose();

    private List<string> Cuentas() => _db.Query("SELECT id, titular, saldo FROM cuentas ORDER BY id");

    // ---------- Atomicidad ----------

    [Fact]
    public void Rollback_deshace_inserts_updates_y_deletes()
    {
        var before = Cuentas();
        _db.Session.ExecuteScript("""
            BEGIN;
            INSERT INTO cuentas VALUES (4, 'Diego', 400);
            UPDATE cuentas SET saldo = saldo - 50 WHERE id = 1;
            UPDATE cuentas SET titular = 'Un nombre bastante más largo que el original' WHERE id = 2;
            DELETE FROM cuentas WHERE id = 3;
            """);
        Assert.Equal(3, Cuentas().Count);
        Assert.NotEqual(before, Cuentas());

        _db.Exec("ROLLBACK");
        Assert.Equal(before, Cuentas());

        // Los índices también vuelven atrás.
        Assert.Equal(new[] { "Carla" }, _db.Query("SELECT titular FROM cuentas WHERE id = 3"));
        Assert.Empty(_db.Query("SELECT titular FROM cuentas WHERE id = 4"));
        _db.Exec("INSERT INTO cuentas VALUES (4, 'Diego', 400)"); // la clave 4 quedó libre
    }

    [Fact]
    public void Un_error_dentro_de_una_transaccion_la_aborta_completa()
    {
        var before = Cuentas();
        _db.Exec("BEGIN");
        _db.Exec("UPDATE cuentas SET saldo = 0");
        Assert.Throws<ConstraintException>(() => _db.Exec("INSERT INTO cuentas VALUES (1, 'Repetida', 0)"));
        Assert.False(_db.Session.InTransaction);
        Assert.Equal(before, Cuentas());
    }

    [Fact]
    public void El_rollback_escribe_registros_de_compensacion_en_el_log()
    {
        _db.Exec("CHECKPOINT");
        _db.Session.ExecuteScript("BEGIN; UPDATE cuentas SET saldo = 1 WHERE id = 1; DELETE FROM cuentas WHERE id = 2; ROLLBACK;");

        var types = _db.Db.Log.ReadAll().Select(r => r.Type).ToList();
        Assert.Equal(new[]
        {
            LogRecordType.Begin, LogRecordType.Update, LogRecordType.Delete,
            LogRecordType.Clr, LogRecordType.Clr, LogRecordType.Abort
        }, types);
    }

    // ---------- Durabilidad y recuperación ----------

    [Fact]
    public void Los_datos_persisten_al_cerrar_y_reabrir()
    {
        _db.Exec("CREATE INDEX idx_saldo ON cuentas (saldo)");
        _db.Exec("UPDATE cuentas SET saldo = 999 WHERE id = 2");
        _db.Reopen();

        Assert.True(_db.Db.LastRecovery.NothingToDo); // cierre limpio: no hay nada que recuperar
        Assert.Equal(new[] { "1|Ana|100", "2|Bruno|999", "3|Carla|300" }, Cuentas());
        Assert.Equal(new[] { "Bruno" }, _db.Query("SELECT titular FROM cuentas WHERE saldo = 999"));
        Assert.Throws<ConstraintException>(() => _db.Exec("INSERT INTO cuentas VALUES (2, 'X', 0)"));
    }

    [Fact]
    public void Tras_una_caida_se_rehacen_las_transacciones_confirmadas()
    {
        _db.Exec("CHECKPOINT");
        _db.Exec("INSERT INTO cuentas VALUES (4, 'Diego', 400)");
        _db.Exec("UPDATE cuentas SET saldo = saldo + 1000 WHERE id = 1");
        _db.Exec("DELETE FROM cuentas WHERE id = 2");

        _db.CrashAndReopen(); // las páginas modificadas nunca llegaron a disco

        var report = _db.Db.LastRecovery;
        Assert.Equal(3, report.Winners.Count);
        Assert.Empty(report.Losers);
        Assert.Equal(3, report.RedoApplied);
        Assert.Equal(new[] { "1|Ana|1100", "3|Carla|300", "4|Diego|400" }, Cuentas());
    }

    [Fact]
    public void Tras_una_caida_se_deshacen_las_transacciones_sin_commit()
    {
        _db.Exec("UPDATE cuentas SET saldo = 150 WHERE id = 1"); // confirmada (autocommit)
        _db.Session.ExecuteScript("""
            BEGIN;
            UPDATE cuentas SET saldo = 0;
            INSERT INTO cuentas VALUES (4, 'Diego', 400);
            DELETE FROM cuentas WHERE id = 3;
            """);
        // Se fuerza a que los cambios SIN confirmar lleguen a disco, como podría pasar si el
        // buffer pool desalojara esas páginas (política "steal"). La recuperación debe deshacerlos.
        _db.Db.Buffer.FlushAll();

        _db.CrashAndReopen();

        Assert.Single(_db.Db.LastRecovery.Losers);
        Assert.Equal(new[] { "1|Ana|150", "2|Bruno|200", "3|Carla|300" }, Cuentas());
        Assert.Empty(_db.Query("SELECT * FROM cuentas WHERE id = 4"));
    }

    [Fact]
    public void La_recuperacion_es_idempotente_ante_caidas_repetidas()
    {
        _db.Session.ExecuteScript("BEGIN; UPDATE cuentas SET saldo = saldo * 2; COMMIT;");
        _db.Session.ExecuteScript("BEGIN; DELETE FROM cuentas;");

        _db.CrashAndReopen();
        _db.Db.SimulateCrash(); // otra caída, justo después de recuperar
        _db.CrashAndReopen();

        Assert.Equal(new[] { "1|Ana|200", "2|Bruno|400", "3|Carla|600" }, Cuentas());
    }

    [Fact]
    public void Recuperacion_con_muchas_filas_y_un_buffer_chico()
    {
        using var db = new TestDb(new DatabaseOptions { BufferPoolSize = 4 });
        db.Exec("CREATE TABLE t (id INT PRIMARY KEY, texto TEXT)");
        db.Exec("BEGIN");
        for (int i = 0; i < 300; i++) db.Exec($"INSERT INTO t VALUES ({i}, '{new string('z', 80)}')");
        db.Exec("COMMIT");
        db.Exec("BEGIN");
        db.Exec("DELETE FROM t WHERE id >= 100");
        db.Exec("UPDATE t SET texto = 'corto' WHERE id < 50");
        // sin COMMIT

        db.CrashAndReopen();

        Assert.Equal(300L, db.Scalar("SELECT COUNT(*) FROM t"));
        Assert.Equal(300L, db.Scalar($"SELECT COUNT(*) FROM t WHERE LENGTH(texto) = 80"));
        Assert.Equal(new[] { "299" }, db.Query("SELECT id FROM t WHERE id = 299"));
    }

    // ---------- Aislamiento (locks) ----------

    [Fact]
    public void Un_lector_espera_a_que_el_escritor_termine()
    {
        var writer = _db.Db.CreateSession();
        writer.Execute("BEGIN");
        writer.Execute("UPDATE cuentas SET saldo = 0 WHERE id = 1");

        // El lector queda bloqueado por el lock exclusivo: no puede ver el dato sin confirmar.
        var reader = Task.Run(() => _db.Db.CreateSession().Execute("SELECT saldo FROM cuentas WHERE id = 1").Rows[0][0]);
        Assert.False(reader.Wait(300));

        writer.Execute("ROLLBACK");
        Assert.Equal(100L, reader.Result);
    }

    [Fact]
    public void Dos_lectores_no_se_bloquean_entre_si()
    {
        var a = _db.Db.CreateSession();
        var b = _db.Db.CreateSession();
        a.Execute("BEGIN");
        b.Execute("BEGIN");
        Assert.Equal(3, a.Execute("SELECT * FROM cuentas").Rows.Count);
        Assert.Equal(3, b.Execute("SELECT * FROM cuentas").Rows.Count);
        Assert.Equal(2, _db.Db.Locks.Snapshot().Count);
        a.Execute("COMMIT");
        b.Execute("COMMIT");
        Assert.Empty(_db.Db.Locks.Snapshot());
    }

    [Fact]
    public void Se_detecta_un_deadlock_y_se_aborta_a_una_de_las_transacciones()
    {
        _db.Exec("CREATE TABLE otra (id INT PRIMARY KEY)");
        var a = _db.Db.CreateSession();
        var b = _db.Db.CreateSession();

        a.Execute("BEGIN");
        b.Execute("BEGIN");
        a.Execute("UPDATE cuentas SET saldo = 1 WHERE id = 1"); // A toma X sobre cuentas
        b.Execute("INSERT INTO otra VALUES (1)");               // B toma X sobre otra

        // A pide "otra" y queda esperando a B...
        var waiting = Task.Run(() => a.Execute("INSERT INTO otra VALUES (2)"));
        Assert.False(waiting.Wait(300));

        // ...y B pide "cuentas": se cierra el ciclo A -> B -> A. B es la víctima.
        Assert.Throws<DeadlockException>(() => b.Execute("UPDATE cuentas SET saldo = 2 WHERE id = 2"));
        Assert.False(b.InTransaction);

        // Al abortar B se liberan sus locks y A puede seguir.
        Assert.True(waiting.Wait(5000));
        a.Execute("COMMIT");

        Assert.Equal(new[] { "2" }, _db.Query("SELECT id FROM otra"));
        Assert.Equal(1L, _db.Scalar("SELECT saldo FROM cuentas WHERE id = 1"));
        Assert.Equal(200L, _db.Scalar("SELECT saldo FROM cuentas WHERE id = 2"));
    }

    [Fact]
    public void Transferencias_concurrentes_conservan_el_saldo_total()
    {
        var tasks = Enumerable.Range(0, 4).Select(worker => Task.Run(() =>
        {
            var session = _db.Db.CreateSession();
            for (int i = 0; i < 25; i++)
            {
                int from = 1 + (worker + i) % 3, to = 1 + (worker + i + 1) % 3;
                session.ExecuteScript($"""
                    BEGIN;
                    UPDATE cuentas SET saldo = saldo - 10 WHERE id = {from};
                    UPDATE cuentas SET saldo = saldo + 10 WHERE id = {to};
                    COMMIT;
                    """);
            }
        })).ToArray();

        Assert.True(Task.WaitAll(tasks, 30_000));
        Assert.Equal(600L, _db.Scalar("SELECT SUM(saldo) FROM cuentas"));
    }
}
