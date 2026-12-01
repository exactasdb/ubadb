using UbaDb.Common;
using UbaDb.Storage;

namespace UbaDb.Buffer;

public sealed class BufferStats
{
    public long Hits { get; set; }
    public long Misses { get; set; }
    public long Evictions { get; set; }
    public double HitRatio => Hits + Misses == 0 ? 0 : (double)Hits / (Hits + Misses);
}

/// <summary>
/// Buffer Manager: mantiene en memoria un conjunto acotado de páginas ("frames") y decide
/// cuáles desalojar cuando se llena, delegando la elección en un <see cref="IReplacementStrategy"/>.
///
/// Protocolo de uso:
///   var page = pool.FetchPage(id);     // pin
///   try { ... leer o modificar ... }
///   finally { pool.UnpinPage(page, dirty: huboCambios); }
///
/// Una página pinneada nunca se desaloja. Antes de escribir una página sucia a disco se
/// invoca <see cref="FlushLogUpTo"/> con su pageLSN: esa es la regla WAL (Write-Ahead Logging).
/// </summary>
public sealed class BufferPool
{
    private readonly DiskManager _disk;
    private readonly Page?[] _frames;
    private readonly Dictionary<PageId, int> _pageTable = new();
    private readonly Stack<int> _freeFrames = new();
    private readonly IReplacementStrategy _strategy;
    private readonly object _sync = new();

    /// <summary>Gancho para la regla WAL: debe garantizar que el log esté en disco hasta ese LSN.</summary>
    public Action<long>? FlushLogUpTo { get; set; }

    public BufferStats Stats { get; } = new();
    public int Capacity => _frames.Length;
    public string StrategyName => _strategy.Name;

    public BufferPool(DiskManager disk, int capacity, IReplacementStrategy strategy)
    {
        if (capacity < 1) throw new DbException("El buffer pool necesita al menos un frame");
        _disk = disk;
        _frames = new Page?[capacity];
        _strategy = strategy;
        _strategy.Initialize(capacity);
        for (int i = capacity - 1; i >= 0; i--) _freeFrames.Push(i);
    }

    /// <summary>Devuelve la página pedida, pinneada. La trae de disco si no está en memoria.</summary>
    public Page FetchPage(PageId id)
    {
        lock (_sync)
        {
            if (_pageTable.TryGetValue(id, out int frame))
            {
                Stats.Hits++;
                var cached = _frames[frame]!;
                cached.PinCount++;
                _strategy.OnAccess(frame);
                return cached;
            }

            Stats.Misses++;
            frame = TakeFrame();
            var page = new Page(id);
            _disk.ReadPage(id, page.Data);
            page.PinCount = 1;
            _frames[frame] = page;
            _pageTable[id] = frame;
            _strategy.OnLoad(frame);
            return page;
        }
    }

    /// <summary>Crea una página nueva al final del archivo y la devuelve pinneada.</summary>
    public Page NewPage(int fileId)
    {
        lock (_sync)
        {
            int pageNo = _disk.AllocatePage(fileId);
            return FetchPage(new PageId(fileId, pageNo));
        }
    }

    public void UnpinPage(Page page, bool dirty)
    {
        lock (_sync)
        {
            if (page.PinCount <= 0) throw new InvalidOperationException($"La página {page.Id} no está pinneada");
            page.PinCount--;
            if (dirty) page.IsDirty = true;
        }
    }

    private int TakeFrame()
    {
        if (_freeFrames.Count > 0) return _freeFrames.Pop();

        int victim = _strategy.PickVictim(f => _frames[f] is { PinCount: 0 });
        if (victim < 0)
            throw new DbException("Buffer pool lleno: todas las páginas están pinneadas");

        var old = _frames[victim]!;
        if (old.IsDirty) WritePage(old);
        _pageTable.Remove(old.Id);
        _frames[victim] = null;
        _strategy.OnRemove(victim);
        Stats.Evictions++;
        return victim;
    }

    private void WritePage(Page page)
    {
        lock (page)
        {
            FlushLogUpTo?.Invoke(page.Lsn); // regla WAL: primero el log, después la página
            _disk.WritePage(page.Id, page.Data);
            page.IsDirty = false;
        }
    }

    /// <summary>Escribe a disco todas las páginas sucias (se usa en los checkpoints).</summary>
    public void FlushAll()
    {
        lock (_sync)
        {
            foreach (var page in _frames)
                if (page is { IsDirty: true }) WritePage(page);
            _disk.Sync();
        }
    }

    /// <summary>Descarta (sin escribir) todas las páginas de un archivo. Se usa al borrar una tabla.</summary>
    public void DiscardFile(int fileId)
    {
        lock (_sync)
        {
            for (int f = 0; f < _frames.Length; f++)
            {
                var page = _frames[f];
                if (page is null || page.Id.FileId != fileId) continue;
                _pageTable.Remove(page.Id);
                _frames[f] = null;
                _strategy.OnRemove(f);
                _freeFrames.Push(f);
            }
        }
    }

    /// <summary>Foto del contenido del pool, para inspeccionarlo desde la consola.</summary>
    public List<(int Frame, PageId Id, int PinCount, bool Dirty)> Snapshot()
    {
        lock (_sync)
        {
            var result = new List<(int, PageId, int, bool)>();
            for (int f = 0; f < _frames.Length; f++)
                if (_frames[f] is { } p) result.Add((f, p.Id, p.PinCount, p.IsDirty));
            return result;
        }
    }
}
