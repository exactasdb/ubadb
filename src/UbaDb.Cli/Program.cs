using System.Diagnostics;
using System.Text;
using UbaDb.Common;
using UbaDb.Engine;

// =====================================================================================
//  Consola interactiva de UBADB.
//
//  Uso:  dotnet run --project src/UbaDb.Cli -- [directorio] [--buffer N] [--policy lru|fifo|clock] [--order N]
//
//  Además de SQL acepta comandos que empiezan con punto (.help) para inspeccionar el
//  estado interno del motor: buffer pool, páginas, árboles B+, log y locks.
// =====================================================================================

Console.OutputEncoding = Encoding.UTF8;

string directory = "datos";
var options = new DatabaseOptions();
try
{
    for (int i = 0; i < args.Length; i++)
    {
        switch (args[i])
        {
            case "--buffer": options.BufferPoolSize = int.Parse(args[++i]); break;
            case "--policy": options.ReplacementStrategy = args[++i]; break;
            case "--order": options.BTreeOrder = int.Parse(args[++i]); break;
            case "-h" or "--help":
                Console.WriteLine("Uso: ubadb [directorio] [--buffer N] [--policy lru|fifo|clock] [--order N]");
                return 0;
            default: directory = args[i]; break;
        }
    }
}
catch (Exception)
{
    Console.Error.WriteLine("Argumentos inválidos. Uso: ubadb [directorio] [--buffer N] [--policy lru|fifo|clock] [--order N]");
    return 1;
}

Database db;
try
{
    db = Database.Open(directory, options);
}
catch (DbException ex)
{
    Console.Error.WriteLine($"Error: {ex.Message}");
    return 1;
}

bool interactive = !Console.IsInputRedirected;
var session = db.CreateSession();

Console.WriteLine($"UBADB - motor relacional educativo. Base de datos: {Path.GetFullPath(directory)}");
Console.WriteLine($"Buffer pool: {db.Buffer.Capacity} páginas, política {db.Buffer.StrategyName}. Escribí .help para ver la ayuda.");
if (!db.LastRecovery.NothingToDo)
    Console.WriteLine($"Recuperación ejecutada al abrir -> {db.LastRecovery}");

var pending = new StringBuilder();
bool crashed = false;
while (true)
{
    if (interactive) Console.Write(pending.Length == 0 ? (session.InTransaction ? "ubadb*> " : "ubadb> ") : "   ...> ");
    string? line = Console.ReadLine();
    if (line is null) break;

    if (pending.Length == 0 && line.TrimStart().StartsWith('.'))
    {
        if (!RunMetaCommand(line.Trim())) break;
        continue;
    }

    pending.AppendLine(line);
    if (!line.TrimEnd().EndsWith(';')) continue;

    string sql = pending.ToString();
    pending.Clear();
    RunSql(sql);
}

if (!crashed) db.Dispose();
return 0;

// ---------- SQL ----------

void RunSql(string sql)
{
    bool wasInTransaction = session.InTransaction;
    try
    {
        foreach (var stmt in UbaDb.Sql.Parser.ParseScript(sql))
        {
            var watch = Stopwatch.StartNew();
            var result = session.ExecuteStatement(stmt);
            watch.Stop();
            if (result.HasRows) PrintTable(result.Columns, result.Rows);
            if (result.Message.Length > 0) Console.WriteLine($"{result.Message} ({watch.Elapsed.TotalMilliseconds:0.0} ms)");
        }
    }
    catch (DbException ex)
    {
        Console.WriteLine($"Error: {ex.Message}");
        if (wasInTransaction && !session.InTransaction)
            Console.WriteLine("La transacción en curso fue abortada (ROLLBACK automático).");
    }
}

static void PrintTable(IReadOnlyList<string> columns, List<object?[]> rows)
{
    var cells = rows.Select(r => r.Select(Values.Format).ToArray()).ToList();
    var widths = columns.Select((c, i) => Math.Max(c.Length, cells.Count == 0 ? 0 : cells.Max(r => r[i].Length))).ToArray();

    string Line(IEnumerable<string> values) =>
        "| " + string.Join(" | ", values.Select((v, i) => v.PadRight(widths[i]))) + " |";
    string separator = "+" + string.Join("+", widths.Select(w => new string('-', w + 2))) + "+";

    Console.WriteLine(separator);
    Console.WriteLine(Line(columns));
    Console.WriteLine(separator);
    foreach (var row in cells) Console.WriteLine(Line(row));
    Console.WriteLine(separator);
}

// ---------- Comandos de inspección ----------

bool RunMetaCommand(string line)
{
    var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
    string arg = parts.Length > 1 ? parts[1] : "";
    try
    {
        switch (parts[0].ToLowerInvariant())
        {
            case ".exit" or ".quit" or ".salir":
                return false;

            case ".help" or ".ayuda":
                Console.WriteLine("""
                    Las sentencias SQL terminan con punto y coma. Comandos de inspección:
                      .tables              lista las tablas
                      .schema [tabla]      muestra columnas e índices
                      .buffer              estado del buffer pool (frames, pins, hits/misses)
                      .pages <tabla>       ocupación de cada página del heap file
                      .btree <índice>      dibuja el árbol B+ nivel por nivel
                      .log                 muestra el contenido del log (WAL)
                      .locks               locks otorgados en este momento
                      .read <archivo>      ejecuta un script SQL
                      .crash               simula una caída del sistema (no escribe las páginas sucias)
                      .exit                cierra la base de datos y sale
                    SQL útil: EXPLAIN SELECT ..., BEGIN / COMMIT / ROLLBACK, CHECKPOINT
                    """);
                break;

            case ".tables":
                foreach (var t in db.Tables) Console.WriteLine(t.Name);
                break;

            case ".schema":
                foreach (var t in db.Tables.Where(t => arg == "" || t.Name.Equals(arg, StringComparison.OrdinalIgnoreCase)))
                {
                    Console.WriteLine($"{t.Name} (archivo table_{t.Def.Id}.dat, {t.Heap.PageCount} páginas)");
                    foreach (var c in t.Def.Columns)
                        Console.WriteLine($"    {c.Name,-20} {c.Type.ToString().ToUpperInvariant(),-7}" +
                                          $"{(c.PrimaryKey ? " PRIMARY KEY" : c.NotNull ? " NOT NULL" : "")}");
                    foreach (var ix in t.Def.Indexes)
                        Console.WriteLine($"    índice {ix.Name} sobre ({ix.Column}){(ix.Unique ? " UNIQUE" : "")}");
                }
                break;

            case ".buffer":
            {
                var s = db.Buffer.Stats;
                Console.WriteLine($"Política: {db.Buffer.StrategyName} | capacidad: {db.Buffer.Capacity} | hits: {s.Hits} | " +
                                  $"misses: {s.Misses} | hit ratio: {s.HitRatio:P1} | desalojos: {s.Evictions}");
                Console.WriteLine($"Disco: {db.Disk.PageReads} páginas leídas, {db.Disk.PageWrites} escritas");
                PrintTable(new[] { "frame", "página (archivo:nro)", "pins", "sucia" },
                    db.Buffer.Snapshot().Select(f => new object?[] { (long)f.Frame, f.Id.ToString(), (long)f.PinCount, f.Dirty }).ToList());
                break;
            }

            case ".pages":
            {
                var table = db.FindTable(arg) ?? throw new DbException("Uso: .pages <tabla>");
                PrintTable(new[] { "página", "registros", "bytes libres", "pageLSN" },
                    table.Heap.PageStats().Select(p => new object?[] { (long)p.PageNo, (long)p.Records, (long)p.FreeBytes, p.Lsn }).ToList());
                break;
            }

            case ".btree":
            {
                var found = db.FindIndex(arg) ?? throw new DbException("Uso: .btree <índice>   (ver nombres con .schema)");
                Console.Write(found.Table.Indexes[found.Index.Name].Dump());
                break;
            }

            case ".log":
            {
                var records = db.Log.ReadAll();
                foreach (var r in records) Console.WriteLine(r);
                Console.WriteLine($"{records.Count} registro(s). Próximo LSN: {db.Log.NextLsn}");
                break;
            }

            case ".locks":
                PrintTable(new[] { "recurso", "transacción", "modo" },
                    db.Locks.Snapshot().Select(l => new object?[] { l.Resource, "T" + l.TxnId, l.Mode.ToString() }).ToList());
                break;

            case ".read":
                RunSql(File.ReadAllText(arg));
                break;

            case ".crash":
                db.SimulateCrash();
                crashed = true;
                Console.WriteLine("Caída simulada: las páginas sucias del buffer NO se escribieron a disco.");
                Console.WriteLine("Volvé a abrir la base para ver actuar a la recuperación.");
                return false;

            default:
                Console.WriteLine($"Comando desconocido: {parts[0]}. Escribí .help para ver la ayuda.");
                break;
        }
    }
    catch (Exception ex) when (ex is DbException or IOException)
    {
        Console.WriteLine($"Error: {ex.Message}");
    }
    return true;
}
