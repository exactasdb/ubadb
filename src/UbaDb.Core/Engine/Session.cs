using UbaDb.Catalog;
using UbaDb.Common;
using UbaDb.Execution;
using UbaDb.Planning;
using UbaDb.Sql;
using UbaDb.Storage;
using UbaDb.Transactions;

namespace UbaDb.Engine;

/// <summary>Resultado de ejecutar una sentencia.</summary>
public sealed class QueryResult
{
    /// <summary>Nombres de las columnas (vacío si la sentencia no devuelve filas).</summary>
    public IReadOnlyList<string> Columns { get; init; } = Array.Empty<string>();
    public List<object?[]> Rows { get; init; } = new();
    public int RowsAffected { get; init; }
    public string Message { get; init; } = "";
    public bool HasRows => Columns.Count > 0;
}

/// <summary>
/// Una sesión ejecuta sentencias SQL. Fuera de un BEGIN ... COMMIT cada sentencia corre en
/// su propia transacción (autocommit).
///
/// Camino de una consulta:
///   texto --Parser--> AST --Planner--> plan lógico --Optimizer--> plan lógico optimizado
///         --PhysicalPlanner--> árbol de operadores --Next()--> filas
/// </summary>
public sealed class Session
{
    private readonly Database _db;
    private Transaction? _txn; // transacción explícita en curso (null = autocommit)

    internal Session(Database db) => _db = db;

    public bool InTransaction => _txn is not null;

    /// <summary>Ejecuta una o más sentencias y devuelve el resultado de la última.</summary>
    public QueryResult Execute(string sql)
    {
        var results = ExecuteScript(sql);
        if (results.Count == 0) throw new SqlSyntaxException("No se recibió ninguna sentencia SQL");
        return results[^1];
    }

    /// <summary>Ejecuta todas las sentencias del texto y devuelve un resultado por cada una.</summary>
    public List<QueryResult> ExecuteScript(string sql) =>
        Parser.ParseScript(sql).Select(ExecuteStatement).ToList();

    public QueryResult ExecuteStatement(Statement stmt)
    {
        // --- Control de transacciones ---
        switch (stmt)
        {
            case BeginStmt:
                if (_txn is not null) throw new DbException("Ya hay una transacción en curso");
                _txn = _db.Transactions.Begin();
                return Message($"BEGIN (transacción T{_txn.Id})");

            case CommitStmt:
                if (_txn is null) throw new DbException("No hay ninguna transacción en curso");
                _db.Transactions.Commit(_txn);
                _txn = null;
                return Message("COMMIT");

            case RollbackStmt:
                if (_txn is null) throw new DbException("No hay ninguna transacción en curso");
                _db.Transactions.Rollback(_txn);
                _txn = null;
                return Message("ROLLBACK");

            case CheckpointStmt:
                return Message(_db.Checkpoint()
                    ? "CHECKPOINT: páginas escritas a disco y log truncado"
                    : "CHECKPOINT: páginas escritas a disco (el log no se truncó porque hay transacciones activas)");
        }

        bool isDdl = stmt is CreateTableStmt or DropTableStmt or CreateIndexStmt or DropIndexStmt;
        if (isDdl && _txn is not null)
            throw new DbException("Las sentencias DDL (CREATE/DROP) no se pueden ejecutar dentro de una transacción explícita");

        // --- Ejecución dentro de una transacción (explícita o autocommit) ---
        bool autocommit = _txn is null;
        var txn = _txn ?? _db.Transactions.Begin();
        try
        {
            var result = Run(stmt, txn);
            if (autocommit) _db.Transactions.Commit(txn);
            return result;
        }
        catch
        {
            // No hay "savepoints": ante cualquier error se deshace la transacción completa.
            _db.Transactions.Rollback(txn);
            _txn = null;
            throw;
        }
    }

    private static QueryResult Message(string message, int rowsAffected = 0) =>
        new() { Message = message, RowsAffected = rowsAffected };

    private QueryResult Run(Statement stmt, Transaction txn) => stmt switch
    {
        SelectStmt s => RunSelect(s, txn),
        ExplainStmt e => RunExplain(e, txn),
        InsertStmt i => RunInsert(i, txn),
        UpdateStmt u => RunUpdate(u, txn),
        DeleteStmt d => RunDelete(d, txn),
        CreateTableStmt c => RunCreateTable(c),
        DropTableStmt d => RunDropTable(d, txn),
        CreateIndexStmt c => RunCreateIndex(c, txn),
        DropIndexStmt d => RunDropIndex(d, txn),
        _ => throw new DbException($"Sentencia no soportada: {stmt.GetType().Name}")
    };

    /// <summary>Busca la tabla y toma el lock correspondiente en nombre de la transacción.</summary>
    private Table Resolve(string name, LockMode mode, Transaction txn)
    {
        var table = _db.FindTable(name) ?? throw new DbException($"No existe la tabla '{name}'");
        _db.Locks.Acquire(txn.Id, "tabla:" + table.Name.ToLowerInvariant(), mode);
        if (!ReferenceEquals(_db.FindTable(name), table))
            throw new DbException($"La tabla '{name}' fue eliminada por otra transacción");
        return table;
    }

    // ---------- Consultas ----------

    private (LogicalNode Logical, LogicalNode Optimized, Operator Physical) PlanSelect(SelectStmt select, Transaction txn)
    {
        var planner = new Planner(name => Resolve(name, LockMode.Shared, txn));
        var logical = planner.Plan(select);
        var optimized = _db.Optimizer.Optimize(logical);
        var physical = new PhysicalPlanner().Build(optimized);
        return (logical, optimized, physical);
    }

    private QueryResult RunSelect(SelectStmt select, Transaction txn)
    {
        var plan = PlanSelect(select, txn).Physical;
        var rows = plan.Drain();
        return new QueryResult
        {
            Columns = plan.Schema.Columns.Select(c => c.Name).ToList(),
            Rows = rows,
            Message = $"{rows.Count} fila(s)"
        };
    }

    private QueryResult RunExplain(ExplainStmt explain, Transaction txn)
    {
        if (explain.Inner is not SelectStmt select)
            throw new DbException("EXPLAIN sólo está disponible para sentencias SELECT");

        var (logical, optimized, physical) = PlanSelect(select, txn);
        var lines = new List<string> { "== Plan lógico (sin optimizar) ==" };
        lines.AddRange(PlanPrinter.Print(logical).Split('\n'));
        lines.Add("");
        lines.Add("== Plan lógico optimizado ==");
        lines.AddRange(PlanPrinter.Print(optimized).Split('\n'));
        lines.Add("");
        lines.Add("== Plan físico ==");
        lines.AddRange(PlanPrinter.Print(physical).Split('\n'));

        return new QueryResult
        {
            Columns = new[] { "plan" },
            Rows = lines.Select(l => new object?[] { l.TrimEnd('\r') }).ToList()
        };
    }

    // ---------- Modificación de datos ----------

    private QueryResult RunInsert(InsertStmt insert, Transaction txn)
    {
        var table = Resolve(insert.Table, LockMode.Exclusive, txn);
        int columnCount = table.Def.Columns.Count;

        int[] targets = insert.Columns is null
            ? Enumerable.Range(0, columnCount).ToArray()
            : insert.Columns.Select(table.ColumnIndex).ToArray();
        if (targets.Distinct().Count() != targets.Length)
            throw new DbException("Hay columnas repetidas en la lista del INSERT");

        foreach (var rowExprs in insert.Rows)
        {
            if (rowExprs.Count != targets.Length)
                throw new DbException($"Se esperaban {targets.Length} valores y se recibieron {rowExprs.Count}");
            var values = new object?[columnCount]; // las columnas no mencionadas quedan en NULL
            for (int i = 0; i < targets.Length; i++)
                values[targets[i]] = ExprCompiler.EvaluateConstant(rowExprs[i]);
            table.Insert(txn, values);
        }
        return Message($"{insert.Rows.Count} fila(s) insertada(s)", insert.Rows.Count);
    }

    private QueryResult RunUpdate(UpdateStmt update, Transaction txn)
    {
        var table = Resolve(update.Table, LockMode.Exclusive, txn);
        var schema = table.SchemaFor(table.Name);
        var sets = update.Sets
            .Select(s => (Column: table.ColumnIndex(s.Column), Eval: ExprCompiler.Compile(s.Value, schema)))
            .ToList();

        // Primero se determinan TODAS las filas a modificar y recién después se modifican. Si se
        // hiciera al mismo tiempo, el scan podría volver a encontrarse con una fila que él mismo
        // acaba de mover ("problema de Halloween").
        // La unicidad se verifica sobre el estado final de la sentencia, no fila por fila.
        var targets = FindTargets(table, update.Where);
        var changes = targets
            .Select(t =>
            {
                var newRow = (object?[])t.Row.Clone();
                foreach (var (column, eval) in sets) newRow[column] = eval(t.Row);
                return (t.Rid, OldRow: t.Row, NewValues: newRow);
            })
            .ToList();
        table.UpdateMany(txn, changes);
        return Message($"{targets.Count} fila(s) modificada(s)", targets.Count);
    }

    private QueryResult RunDelete(DeleteStmt delete, Transaction txn)
    {
        var table = Resolve(delete.Table, LockMode.Exclusive, txn);
        var targets = FindTargets(table, delete.Where);
        foreach (var (rid, row) in targets) table.Delete(txn, rid, row);
        return Message($"{targets.Count} fila(s) eliminada(s)", targets.Count);
    }

    /// <summary>Ejecuta "SELECT * FROM tabla WHERE ..." y devuelve las filas junto con sus RIDs.</summary>
    private List<(RecordId Rid, object?[] Row)> FindTargets(Table table, Expr? where)
    {
        LogicalNode logical = new LogicalScan(table, table.Name);
        if (where is not null)
            logical = new LogicalFilter(logical, Planner.Qualify(where, logical.Schema));
        var plan = new PhysicalPlanner().Build(_db.Optimizer.Optimize(logical));

        var result = new List<(RecordId, object?[])>();
        plan.Open();
        try
        {
            while (plan.Next() is { } row) result.Add((plan.CurrentRid, row));
        }
        finally
        {
            plan.Close();
        }
        return result;
    }

    // ---------- DDL ----------

    private QueryResult RunCreateTable(CreateTableStmt create)
    {
        if (_db.FindTable(create.Name) is not null)
        {
            if (create.IfNotExists) return Message($"La tabla '{create.Name}' ya existe");
            throw new DbException($"Ya existe una tabla llamada '{create.Name}'");
        }
        if (create.Columns.Select(c => c.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != create.Columns.Count)
            throw new DbException("Hay nombres de columna repetidos");
        if (create.Columns.Count(c => c.PrimaryKey) > 1)
            throw new DbException("Sólo se admite una columna como PRIMARY KEY; las claves compuestas todavía no están implementadas");

        // Database vuelve a comprobar el nombre dentro del lock del catálogo: entre la
        // comprobación de arriba y este punto otra sesión pudo haber creado la tabla.
        if (_db.CreateTable(create) is null)
        {
            if (create.IfNotExists) return Message($"La tabla '{create.Name}' ya existe");
            throw new DbException($"Ya existe una tabla llamada '{create.Name}'");
        }
        return Message($"Tabla '{create.Name}' creada");
    }

    private QueryResult RunDropTable(DropTableStmt drop, Transaction txn)
    {
        if (_db.FindTable(drop.Name) is null)
        {
            if (drop.IfExists) return Message($"La tabla '{drop.Name}' no existe");
            throw new DbException($"No existe la tabla '{drop.Name}'");
        }
        var table = Resolve(drop.Name, LockMode.Exclusive, txn);
        _db.DropTable(table);
        return Message($"Tabla '{drop.Name}' eliminada");
    }

    private QueryResult RunCreateIndex(CreateIndexStmt create, Transaction txn)
    {
        if (_db.FindIndex(create.Name) is not null)
            throw new DbException($"Ya existe un índice llamado '{create.Name}'");
        var table = Resolve(create.Table, LockMode.Exclusive, txn);
        string column = table.Def.Columns[table.ColumnIndex(create.Column)].Name;
        if (table.IndexOn(column) is { } existing)
            throw new DbException($"La columna '{column}' ya está indexada por '{existing.Name}'");

        _db.CreateIndex(table, new IndexDef { Name = create.Name, Column = column, Unique = create.Unique });
        return Message($"Índice '{create.Name}' creado sobre {table.Name}({column})");
    }

    private QueryResult RunDropIndex(DropIndexStmt drop, Transaction txn)
    {
        var found = _db.FindIndex(drop.Name) ?? throw new DbException($"No existe el índice '{drop.Name}'");
        var table = Resolve(found.Table.Name, LockMode.Exclusive, txn);
        if (table.Def.Columns.Any(c => c.PrimaryKey && c.Name.Equals(found.Index.Column, StringComparison.OrdinalIgnoreCase))
            && found.Index.Name.StartsWith("pk_", StringComparison.OrdinalIgnoreCase))
            throw new DbException("No se puede eliminar el índice de la clave primaria");
        _db.DropIndex(table, found.Index);
        return Message($"Índice '{drop.Name}' eliminado");
    }
}
