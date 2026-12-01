using UbaDb.Buffer;
using UbaDb.Common;
using UbaDb.Transactions;
using UbaDb.Wal;

namespace UbaDb.Storage;

/// <summary>
/// Heap file: archivo de registros sin ningún orden particular. Es la forma en que se
/// almacenan las filas de una tabla. Accede a las páginas siempre a través del Buffer Pool
/// y registra cada modificación en el log ANTES de soltar la página (protocolo WAL).
/// </summary>
public sealed class HeapFile
{
    private readonly BufferPool _pool;
    private readonly DiskManager _disk;
    private readonly LogManager _log;

    public int FileId { get; }

    public HeapFile(int fileId, BufferPool pool, DiskManager disk, LogManager log)
    {
        FileId = fileId;
        _pool = pool;
        _disk = disk;
        _log = log;
    }

    public int PageCount => _disk.GetPageCount(FileId);

    /// <summary>Inserta un registro y devuelve su RID.</summary>
    public RecordId Insert(Transaction txn, byte[] data)
    {
        if (data.Length > SlottedPage.MaxRecordSize)
            throw new DbException(
                $"La fila ocupa {data.Length} bytes y el máximo soportado es {SlottedPage.MaxRecordSize}");

        // Estrategia simple: se intenta en la última página; si no entra, se crea una nueva.
        int pages = PageCount;
        if (pages > 0)
        {
            var rid = TryInsert(txn, _pool.FetchPage(new PageId(FileId, pages - 1)), data);
            if (rid is not null) return rid.Value;
        }
        return TryInsert(txn, _pool.NewPage(FileId), data)
               ?? throw new InvalidOperationException("Un registro no entró en una página vacía");
    }

    private RecordId? TryInsert(Transaction txn, Page page, byte[] data)
    {
        bool dirty = false;
        try
        {
            lock (page)
            {
                int slot = SlottedPage.Insert(page, data);
                if (slot < 0) return null;
                dirty = true;
                var rid = new RecordId(page.Id, slot);
                page.Lsn = txn.Log(_log, new LogRecord { Type = LogRecordType.Insert, Rid = rid, After = data });
                return rid;
            }
        }
        finally
        {
            _pool.UnpinPage(page, dirty);
        }
    }

    public void Delete(Transaction txn, RecordId rid)
    {
        var page = _pool.FetchPage(rid.Page);
        bool dirty = false;
        try
        {
            lock (page)
            {
                var before = SlottedPage.Get(page, rid.Slot)
                             ?? throw new DbException($"No existe el registro {rid}");
                SlottedPage.Delete(page, rid.Slot);
                dirty = true;
                page.Lsn = txn.Log(_log, new LogRecord { Type = LogRecordType.Delete, Rid = rid, Before = before });
            }
        }
        finally
        {
            _pool.UnpinPage(page, dirty);
        }
    }

    /// <summary>
    /// Modifica un registro sin cambiar su RID. Devuelve false si el nuevo contenido no entra
    /// en la página; en ese caso quien llama debe borrar e insertar de nuevo.
    /// </summary>
    public bool Update(Transaction txn, RecordId rid, byte[] data)
    {
        var page = _pool.FetchPage(rid.Page);
        bool dirty = false;
        try
        {
            lock (page)
            {
                var before = SlottedPage.Get(page, rid.Slot)
                             ?? throw new DbException($"No existe el registro {rid}");
                if (!SlottedPage.Update(page, rid.Slot, data)) return false;
                dirty = true;
                page.Lsn = txn.Log(_log,
                    new LogRecord { Type = LogRecordType.Update, Rid = rid, Before = before, After = data });
                return true;
            }
        }
        finally
        {
            _pool.UnpinPage(page, dirty);
        }
    }

    public byte[]? Get(RecordId rid)
    {
        var page = _pool.FetchPage(rid.Page);
        try
        {
            lock (page) return SlottedPage.Get(page, rid.Slot);
        }
        finally
        {
            _pool.UnpinPage(page, dirty: false);
        }
    }

    /// <summary>Recorre todos los registros del archivo, página por página.</summary>
    public IEnumerable<(RecordId Rid, byte[] Data)> Scan()
    {
        int pages = PageCount;
        for (int pageNo = 0; pageNo < pages; pageNo++)
        {
            var id = new PageId(FileId, pageNo);
            var page = _pool.FetchPage(id);
            List<(int Slot, byte[] Data)> records;
            try
            {
                lock (page) records = SlottedPage.Records(page);
            }
            finally
            {
                _pool.UnpinPage(page, dirty: false);
            }

            foreach (var (slot, data) in records)
                yield return (new RecordId(id, slot), data);
        }
    }

    /// <summary>Ocupación de cada página (para inspeccionar desde la consola).</summary>
    public List<(int PageNo, int Records, int FreeBytes, long Lsn)> PageStats()
    {
        var result = new List<(int, int, int, long)>();
        int pages = PageCount;
        for (int pageNo = 0; pageNo < pages; pageNo++)
        {
            var page = _pool.FetchPage(new PageId(FileId, pageNo));
            try
            {
                lock (page)
                    result.Add((pageNo, SlottedPage.Records(page).Count, SlottedPage.TotalFree(page), page.Lsn));
            }
            finally
            {
                _pool.UnpinPage(page, dirty: false);
            }
        }
        return result;
    }
}
