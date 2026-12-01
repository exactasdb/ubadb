using UbaDb.Buffer;
using UbaDb.Storage;
using UbaDb.Wal;

namespace UbaDb.Recovery;

public sealed class RecoveryReport
{
    public int LogRecords { get; set; }
    public int RedoApplied { get; set; }
    public int RedoSkipped { get; set; }
    public List<long> Winners { get; } = new();
    public List<long> Losers { get; } = new();

    public bool NothingToDo => LogRecords == 0;

    public override string ToString() =>
        $"registros de log: {LogRecords}, REDO aplicados: {RedoApplied} (omitidos: {RedoSkipped}), " +
        $"transacciones confirmadas: {Winners.Count}, transacciones deshechas: {Losers.Count}";
}

/// <summary>
/// Recuperación ante caídas, siguiendo una versión simplificada de ARIES:
///
///   1. ANÁLISIS: se recorre el log para saber qué transacciones terminaron (ganadoras)
///      y cuáles quedaron a medias (perdedoras).
///   2. REDO: se "repite la historia": se reaplican TODAS las modificaciones del log
///      (incluso las de las perdedoras) cuyo efecto no haya llegado a disco. Se sabe
///      comparando el LSN del registro con el pageLSN de la página.
///   3. UNDO: se deshacen las perdedoras recorriendo su cadena de registros hacia atrás.
///      Cada operación deshecha se registra con un CLR, para que una nueva caída durante
///      la recuperación no deshaga dos veces lo mismo.
///
/// El mismo mecanismo de UNDO se usa en funcionamiento normal para el ROLLBACK.
/// </summary>
public sealed class RecoveryManager
{
    private readonly LogManager _log;
    private readonly BufferPool _pool;
    private readonly DiskManager _disk;

    public RecoveryManager(LogManager log, BufferPool pool, DiskManager disk)
    {
        _log = log;
        _pool = pool;
        _disk = disk;
    }

    /// <summary>Se ejecuta al abrir la base de datos, antes de aceptar consultas.</summary>
    public RecoveryReport Recover()
    {
        var report = new RecoveryReport();
        var records = _log.ReadAll();
        report.LogRecords = records.Count;
        if (records.Count == 0) return report;

        // --- 1. Análisis ---
        var lastLsnByTxn = new Dictionary<long, long>(); // transacciones todavía activas
        foreach (var rec in records)
        {
            if (rec.Type is LogRecordType.Commit or LogRecordType.Abort)
            {
                lastLsnByTxn.Remove(rec.TxnId);
                if (rec.Type == LogRecordType.Commit) report.Winners.Add(rec.TxnId);
            }
            else
            {
                lastLsnByTxn[rec.TxnId] = rec.Lsn;
            }
        }

        // --- 2. Redo ---
        foreach (var rec in records)
        {
            if (rec.PageOperation is null) continue;
            if (Apply(rec, force: false)) report.RedoApplied++;
            else report.RedoSkipped++;
        }

        // --- 3. Undo ---
        foreach (var (txnId, lastLsn) in lastLsnByTxn.OrderByDescending(kv => kv.Value))
        {
            UndoTransaction(txnId, lastLsn, onUndo: null);
            report.Losers.Add(txnId);
        }

        _log.Flush();
        return report;
    }

    /// <summary>
    /// Deshace todas las modificaciones de una transacción recorriendo su cadena de log hacia
    /// atrás, y escribe el registro ABORT. Devuelve el LSN del último registro escrito.
    /// </summary>
    public long UndoTransaction(long txnId, long lastLsn, Action<LogRecord>? onUndo)
    {
        long last = lastLsn;
        long current = lastLsn;
        while (current != 0)
        {
            var rec = _log.Read(current);
            if (rec.Type == LogRecordType.Clr)
            {
                // Lo que está entre el CLR y UndoNextLsn ya fue deshecho: se saltea.
                current = rec.UndoNextLsn;
                continue;
            }

            if (rec.PageOperation is not null)
            {
                var clr = new LogRecord
                {
                    Type = LogRecordType.Clr,
                    TxnId = txnId,
                    PrevLsn = last,
                    Rid = rec.Rid,
                    UndoNextLsn = rec.PrevLsn
                };
                switch (rec.Type)
                {
                    case LogRecordType.Insert: // deshacer un INSERT = borrar
                        clr.RedoType = LogRecordType.Delete;
                        break;
                    case LogRecordType.Delete: // deshacer un DELETE = reinsertar en el mismo RID
                        clr.RedoType = LogRecordType.Insert;
                        clr.After = rec.Before;
                        break;
                    case LogRecordType.Update: // deshacer un UPDATE = restaurar la imagen anterior
                        clr.RedoType = LogRecordType.Update;
                        clr.After = rec.Before;
                        break;
                }
                last = _log.Append(clr);
                Apply(clr, force: true);
                onUndo?.Invoke(rec);
            }
            current = rec.PrevLsn;
        }

        last = _log.Append(new LogRecord { Type = LogRecordType.Abort, TxnId = txnId, PrevLsn = last });
        _log.Flush();
        return last;
    }

    /// <summary>
    /// Aplica sobre la página la operación descripta por el registro. Si <paramref name="force"/>
    /// es false (REDO), sólo se aplica cuando pageLSN &lt; LSN del registro, es decir, cuando la
    /// página en disco todavía no reflejaba el cambio. Devuelve true si se aplicó.
    /// </summary>
    private bool Apply(LogRecord rec, bool force)
    {
        if (!_disk.FileExists(rec.Rid.Page.FileId)) return false; // la tabla fue eliminada después

        var page = _pool.FetchPage(rec.Rid.Page);
        bool applied = false;
        try
        {
            lock (page)
            {
                if (force || page.Lsn < rec.Lsn)
                {
                    switch (rec.PageOperation)
                    {
                        case LogRecordType.Insert:
                            if (!SlottedPage.InsertAt(page, rec.Rid.Slot, rec.After!))
                                throw new InvalidOperationException($"REDO/UNDO: no hay espacio en {rec.Rid}");
                            break;
                        case LogRecordType.Delete:
                            SlottedPage.Delete(page, rec.Rid.Slot);
                            break;
                        case LogRecordType.Update:
                            if (!SlottedPage.Update(page, rec.Rid.Slot, rec.After!))
                                throw new InvalidOperationException($"REDO/UNDO: no hay espacio en {rec.Rid}");
                            break;
                    }
                    page.Lsn = rec.Lsn;
                    applied = true;
                }
            }
        }
        finally
        {
            _pool.UnpinPage(page, dirty: applied);
        }
        return applied;
    }
}
