using System.Text;
using UbaDb.Storage;

namespace UbaDb.Wal;

public enum LogRecordType : byte
{
    Begin = 1,
    Commit = 2,
    Abort = 3,   // la transacción terminó de deshacerse
    Insert = 4,  // After = registro insertado
    Delete = 5,  // Before = registro borrado
    Update = 6,  // Before / After = imagen anterior y posterior
    Clr = 7      // Compensation Log Record: describe una operación de UNDO ya realizada
}

/// <summary>
/// Registro del log (WAL). Los registros de una misma transacción quedan encadenados hacia
/// atrás mediante <see cref="PrevLsn"/>, lo que permite deshacerla recorriendo la cadena.
///
/// Un CLR guarda en <see cref="RedoType"/> la operación compensatoria (para poder rehacerla)
/// y en <see cref="UndoNextLsn"/> el próximo registro que falta deshacer. Los CLR nunca se deshacen.
/// </summary>
public sealed class LogRecord
{
    public long Lsn { get; set; }
    public long PrevLsn { get; set; }
    public long TxnId { get; set; }
    public LogRecordType Type { get; set; }
    public RecordId Rid { get; set; }
    public byte[]? Before { get; set; }
    public byte[]? After { get; set; }
    public LogRecordType RedoType { get; set; }
    public long UndoNextLsn { get; set; }

    /// <summary>Operación física que hay que aplicar para rehacer este registro (o null si no modifica páginas).</summary>
    public LogRecordType? PageOperation => Type switch
    {
        LogRecordType.Insert or LogRecordType.Delete or LogRecordType.Update => Type,
        LogRecordType.Clr => RedoType,
        _ => null
    };

    public byte[] Serialize()
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms, Encoding.UTF8);
        w.Write((byte)Type);
        w.Write(TxnId);
        w.Write(PrevLsn);
        w.Write(Rid.Page.FileId);
        w.Write(Rid.Page.PageNo);
        w.Write(Rid.Slot);
        w.Write((byte)RedoType);
        w.Write(UndoNextLsn);
        WriteBytes(w, Before);
        WriteBytes(w, After);
        w.Flush();
        return ms.ToArray();
    }

    public static LogRecord Deserialize(byte[] body, long lsn)
    {
        using var ms = new MemoryStream(body);
        using var r = new BinaryReader(ms, Encoding.UTF8);
        var rec = new LogRecord { Lsn = lsn };
        rec.Type = (LogRecordType)r.ReadByte();
        rec.TxnId = r.ReadInt64();
        rec.PrevLsn = r.ReadInt64();
        int fileId = r.ReadInt32();
        int pageNo = r.ReadInt32();
        int slot = r.ReadInt32();
        rec.Rid = new RecordId(new PageId(fileId, pageNo), slot);
        rec.RedoType = (LogRecordType)r.ReadByte();
        rec.UndoNextLsn = r.ReadInt64();
        rec.Before = ReadBytes(r);
        rec.After = ReadBytes(r);
        return rec;
    }

    private static void WriteBytes(BinaryWriter w, byte[]? data)
    {
        w.Write(data?.Length ?? -1);
        if (data is not null) w.Write(data);
    }

    private static byte[]? ReadBytes(BinaryReader r)
    {
        int length = r.ReadInt32();
        return length < 0 ? null : r.ReadBytes(length);
    }

    public override string ToString()
    {
        var sb = new StringBuilder($"LSN {Lsn,-6} T{TxnId,-4} {Type.ToString().ToUpperInvariant(),-7} prev={PrevLsn}");
        if (PageOperation is not null) sb.Append($" rid={Rid}");
        if (Type == LogRecordType.Clr)
            sb.Append($" redo={RedoType.ToString().ToUpperInvariant()} undoNext={UndoNextLsn}");
        if (Before is not null) sb.Append($" before={Before.Length}b");
        if (After is not null) sb.Append($" after={After.Length}b");
        return sb.ToString();
    }
}
