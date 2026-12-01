using UbaDb.Wal;

namespace UbaDb.Transactions;

public enum TransactionState { Active, Committed, Aborted }

/// <summary>Estado de una transacción en curso.</summary>
public sealed class Transaction
{
    public long Id { get; }
    public TransactionState State { get; set; } = TransactionState.Active;

    /// <summary>LSN del último registro de log escrito por esta transacción (0 si todavía no escribió nada).</summary>
    public long LastLsn { get; set; }

    public Transaction(long id) => Id = id;

    /// <summary>
    /// Escribe un registro de log en nombre de esta transacción, encadenándolo con el anterior.
    /// El registro BEGIN se escribe en forma perezosa, junto con la primera modificación:
    /// las transacciones de sólo lectura no dejan rastro en el log.
    /// </summary>
    public long Log(LogManager log, LogRecord record)
    {
        if (LastLsn == 0)
            LastLsn = log.Append(new LogRecord { Type = LogRecordType.Begin, TxnId = Id });
        record.TxnId = Id;
        record.PrevLsn = LastLsn;
        LastLsn = log.Append(record);
        return LastLsn;
    }
}
