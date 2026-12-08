using UbaDb.Buffer;
using UbaDb.Catalog;
using UbaDb.Common;
using UbaDb.Planning;
using UbaDb.Recovery;
using UbaDb.Sql;
using UbaDb.Storage;
using UbaDb.Transactions;
using UbaDb.Wal;

namespace UbaDb.Engine;

public sealed class DatabaseOptions
{
    /// <summary>Cantidad de páginas (frames) que el buffer pool mantiene en memoria.</summary>
    public int BufferPoolSize { get; set; } = 64;

    /// <summary>Política de reemplazo del buffer pool: "lru", "fifo" o "clock".</summary>
    public string ReplacementStrategy { get; set; } = "lru";

    /// <summary>Cantidad máxima de claves por nodo de los árboles B+.</summary>
    public int BTreeOrder { get; set; } = 64;

    /// <summary>Tiempo máximo de espera para obtener un lock.</summary>
    public int LockTimeoutMs { get; set; } = 10_000;
}

/// <summary>
/// Punto de entrada del motor: arma y conecta todos los módulos.
///
///   SQL --> Parser --> Planner --> Optimizer --> PhysicalPlanner --> Operadores
///                                                                       |
///            LockManager / TransactionManager                    Table (heap + índices B+)
///                                                                       |
///                         LogManager (WAL) <------------------ BufferPool --> DiskManager
///
/// Una base de datos es un directorio con: catalog.json (catálogo), wal.log (log) y un
/// archivo table_N.dat por tabla.
/// </summary>
public sealed class Database : IDisposable
{
    private readonly string _catalogPath;
    private readonly CatalogData _catalog;
    private readonly Dictionary<string, Table> _tables = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _catalogSync = new();
    private bool _closed;

    public DatabaseOptions Options { get; }
    public DiskManager Disk { get; }
    public BufferPool Buffer { get; }
    public LogManager Log { get; }
    public LockManager Locks { get; }
    public RecoveryManager Recovery { get; }
    public TransactionManager Transactions { get; }
    public Optimizer Optimizer { get; } = new();

    /// <summary>Resultado de la recuperación que se ejecutó al abrir la base.</summary>
    public RecoveryReport LastRecovery { get; }

    public static Database Open(string directory, DatabaseOptions? options = null) =>
        new(directory, options ?? new DatabaseOptions());

    private Database(string directory, DatabaseOptions options)
    {
        Options = options;
        Directory.CreateDirectory(directory);
        _catalogPath = Path.Combine(directory, "catalog.json");

        Disk = new DiskManager(directory);
        Log = new LogManager(directory);
        Buffer = new BufferPool(Disk, options.BufferPoolSize, ReplacementStrategies.Create(options.ReplacementStrategy))
        {
            FlushLogUpTo = lsn => Log.Flush(lsn)
        };
        Recovery = new RecoveryManager(Log, Buffer, Disk);
        Locks = new LockManager(TimeSpan.FromMilliseconds(options.LockTimeoutMs));
        Transactions = new TransactionManager(Log, Locks, Recovery) { OnUndo = OnUndo };
        _catalog = CatalogData.Load(_catalogPath);

        // Un Id de tabla no se reutiliza nunca, aunque el catálogo haya quedado atrás de los
        // archivos (por ejemplo, una caída entre crear el archivo y guardar el catálogo).
        _catalog.NextTableId = Math.Max(_catalog.NextTableId, Disk.MaxFileId() + 1);

        // 1. Recuperación: deja los archivos de datos en un estado consistente.
        LastRecovery = Recovery.Recover();
        Buffer.FlushAll();
        Log.Truncate();

        // 2. Se abren las tablas y se reconstruyen los índices (que viven en memoria).
        foreach (var def in _catalog.Tables)
        {
            var table = NewTable(def);
            foreach (var index in def.Indexes) table.BuildIndex(index);
            _tables[def.Name] = table;
        }
    }

    private Table NewTable(TableDef def) =>
        new(def, new HeapFile(def.Id, Buffer, Disk, Log), Options.BTreeOrder);

    /// <summary>Crea una sesión (una "conexión"). Cada sesión tiene su propia transacción en curso.</summary>
    public Session CreateSession() => new(this);

    // ---------- Catálogo ----------

    public IReadOnlyList<Table> Tables
    {
        get { lock (_catalogSync) return _tables.Values.OrderBy(t => t.Name).ToList(); }
    }

    public Table? FindTable(string name)
    {
        lock (_catalogSync) return _tables.GetValueOrDefault(name);
    }

    public (Table Table, IndexDef Index)? FindIndex(string indexName)
    {
        lock (_catalogSync)
        {
            foreach (var table in _tables.Values)
            {
                var index = table.Def.Indexes.FirstOrDefault(i => i.Name.Equals(indexName, StringComparison.OrdinalIgnoreCase));
                if (index is not null) return (table, index);
            }
            return null;
        }
    }

    /// <summary>
    /// Crea la tabla. Devuelve null si ya existe una con ese nombre: la comprobación se hace
    /// acá, dentro del lock del catálogo, para que dos sesiones no creen la misma tabla.
    /// </summary>
    internal Table? CreateTable(CreateTableStmt stmt)
    {
        lock (_catalogSync)
        {
            if (_tables.ContainsKey(stmt.Name)) return null;

            var def = new TableDef
            {
                Id = _catalog.NextTableId++,
                Name = stmt.Name,
                Columns = stmt.Columns.Select(c => new ColumnDef
                {
                    Name = c.Name,
                    Type = c.Type,
                    NotNull = c.NotNull || c.PrimaryKey,
                    PrimaryKey = c.PrimaryKey
                }).ToList()
            };

            // La clave primaria se implementa con un índice único.
            var pk = def.Columns.FirstOrDefault(c => c.PrimaryKey);
            if (pk is not null)
                def.Indexes.Add(new IndexDef { Name = $"pk_{def.Name}", Column = pk.Name, Unique = true });

            Disk.CreateFile(def.Id);
            var table = NewTable(def);
            foreach (var index in def.Indexes) table.BuildIndex(index);

            _catalog.Tables.Add(def);
            try
            {
                _catalog.Save(_catalogPath);
            }
            catch
            {
                _catalog.Tables.Remove(def); // el catálogo en memoria no debe adelantarse al de disco
                throw;
            }
            _tables[def.Name] = table;
            return table;
        }
    }

    internal void DropTable(Table table)
    {
        lock (_catalogSync)
        {
            _tables.Remove(table.Name);
            _catalog.Tables.Remove(table.Def);
            _catalog.Save(_catalogPath);
            Buffer.DiscardFile(table.Def.Id);
            Disk.DeleteFile(table.Def.Id);
        }
    }

    internal void CreateIndex(Table table, IndexDef index)
    {
        lock (_catalogSync)
        {
            // El nombre de un índice es único en toda la base, pero el lock X que tomó la sesión
            // es solo sobre esta tabla: la comprobación tiene que hacerse dentro de este lock.
            if (_tables.Values.Any(t => t.Def.Indexes.Any(i => i.Name.Equals(index.Name, StringComparison.OrdinalIgnoreCase))))
                throw new DbException($"Ya existe un índice llamado '{index.Name}'");
            if (table.IndexOn(index.Column) is { } existing)
                throw new DbException($"La columna '{index.Column}' ya está indexada por '{existing.Name}'");

            table.BuildIndex(index); // puede fallar si es UNIQUE y hay valores repetidos
            table.Def.Indexes.Add(index);
            _catalog.Save(_catalogPath);
        }
    }

    internal void DropIndex(Table table, IndexDef index)
    {
        lock (_catalogSync)
        {
            table.Def.Indexes.Remove(index);
            table.Indexes.Remove(index.Name);
            _catalog.Save(_catalogPath);
        }
    }

    /// <summary>Al deshacer una operación sobre el heap file, se corrigen los índices de esa tabla.</summary>
    private void OnUndo(LogRecord undone)
    {
        Table? table;
        lock (_catalogSync)
            table = _tables.Values.FirstOrDefault(t => t.Def.Id == undone.Rid.Page.FileId);
        table?.UndoIndexChanges(undone);
    }

    // ---------- Checkpoint y cierre ----------

    /// <summary>
    /// Checkpoint: escribe a disco todas las páginas sucias. Si además no hay transacciones
    /// activas, el log ya no hace falta y se trunca. Devuelve true si se truncó el log.
    /// </summary>
    public bool Checkpoint()
    {
        bool truncated = Transactions.RunIfIdle(() =>
        {
            Buffer.FlushAll();
            Log.Truncate();
        });
        if (!truncated)
        {
            Log.Flush();
            Buffer.FlushAll();
        }
        return truncated;
    }

    /// <summary>
    /// Simula una caída del sistema: cierra los archivos SIN escribir las páginas sucias del
    /// buffer pool. Al volver a abrir la base, la recuperación debe reconstruir el estado
    /// correcto a partir del log.
    /// </summary>
    public void SimulateCrash()
    {
        if (_closed) return;
        _closed = true;
        Log.Dispose();
        Disk.Dispose();
    }

    public void Dispose()
    {
        if (_closed) return;
        _closed = true;
        Checkpoint();
        Log.Dispose();
        Disk.Dispose();
    }
}
