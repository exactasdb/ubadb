using UbaDb.Recovery;
using UbaDb.Wal;

namespace UbaDb.Transactions;

/// <summary>
/// Crea, confirma y aborta transacciones. Coordina a los otros módulos:
///   - COMMIT: escribe el registro COMMIT y fuerza el log a disco (durabilidad), luego libera locks.
///   - ROLLBACK: le pide al RecoveryManager que deshaga la cadena de log de la transacción.
/// </summary>
public sealed class TransactionManager
{
    private readonly LogManager _log;
    private readonly LockManager _locks;
    private readonly RecoveryManager _recovery;
    private readonly Dictionary<long, Transaction> _active = new();
    private readonly object _sync = new();
    private long _nextId = 1;

    /// <summary>Se invoca por cada operación deshecha, para que el motor mantenga los índices al día.</summary>
    public Action<LogRecord>? OnUndo { get; set; }

    public TransactionManager(LogManager log, LockManager locks, RecoveryManager recovery)
    {
        _log = log;
        _locks = locks;
        _recovery = recovery;
    }

    public int ActiveCount
    {
        get { lock (_sync) return _active.Count; }
    }

    public Transaction Begin()
    {
        lock (_sync)
        {
            var txn = new Transaction(_nextId++);
            _active[txn.Id] = txn;
            return txn;
        }
    }

    public void Commit(Transaction txn)
    {
        if (txn.LastLsn != 0)
        {
            txn.Log(_log, new LogRecord { Type = LogRecordType.Commit });
            _log.Flush(); // recién acá la transacción es durable
        }
        txn.State = TransactionState.Committed;
        Finish(txn);
    }

    public void Rollback(Transaction txn)
    {
        if (txn.LastLsn != 0)
            txn.LastLsn = _recovery.UndoTransaction(txn.Id, txn.LastLsn, OnUndo);
        txn.State = TransactionState.Aborted;
        Finish(txn);
    }

    private void Finish(Transaction txn)
    {
        _locks.ReleaseAll(txn.Id);
        lock (_sync) _active.Remove(txn.Id);
    }

    /// <summary>
    /// Ejecuta la acción sólo si no hay transacciones activas, impidiendo que arranquen
    /// nuevas mientras tanto. Devuelve false si no pudo ejecutarla.
    /// </summary>
    public bool RunIfIdle(Action action)
    {
        lock (_sync)
        {
            if (_active.Count > 0) return false;
            action();
            return true;
        }
    }
}
