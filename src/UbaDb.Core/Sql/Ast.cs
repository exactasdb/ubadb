using UbaDb.Common;

namespace UbaDb.Sql;

// =====================================================================================
//  Árbol de sintaxis abstracta (AST): la representación en memoria de una sentencia SQL.
//  Lo produce el Parser y lo consume el Planner.
// =====================================================================================

// ---------- Expresiones ----------

/// <summary>
/// Expresión SQL. <c>ToString()</c> devuelve una forma canónica en texto, que se usa para
/// mostrar planes, nombrar columnas y decidir si dos expresiones son la misma.
/// </summary>
public abstract record Expr;

public sealed record Literal(object? Value) : Expr
{
    public override string ToString() =>
        Value is string s ? "'" + s.Replace("'", "''") + "'" : Values.Format(Value);
}

public sealed record ColumnRef(string? Table, string Name) : Expr
{
    public override string ToString() => Table is null ? Name : $"{Table}.{Name}";
}

/// <summary>Referencia directa a la columna N de la entrada (la genera el Planner, no el Parser).</summary>
public sealed record BoundColumn(int Index, string Name) : Expr
{
    public override string ToString() => Name;
}

/// <summary>Operador unario: "-" o "NOT".</summary>
public sealed record Unary(string Op, Expr Operand) : Expr
{
    public override string ToString() => Op == "NOT" ? $"NOT ({Operand})" : $"{Op}{Operand}";
}

/// <summary>Operador binario: + - * / % = &lt;&gt; &lt; &lt;= &gt; &gt;= AND OR LIKE.</summary>
public sealed record Binary(string Op, Expr Left, Expr Right) : Expr
{
    public override string ToString() => Op is "AND" or "OR" ? $"({Left} {Op} {Right})" : $"{Left} {Op} {Right}";
}

public sealed record IsNull(Expr Operand, bool Negated) : Expr
{
    public override string ToString() => $"{Operand} IS {(Negated ? "NOT " : "")}NULL";
}

public sealed record InList(Expr Operand, IReadOnlyList<Expr> Items, bool Negated) : Expr
{
    public override string ToString() => $"{Operand} {(Negated ? "NOT " : "")}IN ({string.Join(", ", Items)})";
}

/// <summary>Llamada a función, escalar (UPPER, ABS, ...) o de agregación (COUNT, SUM, ...).</summary>
public sealed record FuncCall(string Name, IReadOnlyList<Expr> Args, bool Star = false, bool Distinct = false) : Expr
{
    public static readonly HashSet<string> Aggregates = new() { "COUNT", "SUM", "AVG", "MIN", "MAX" };

    public bool IsAggregate => Aggregates.Contains(Name);

    public override string ToString() =>
        Star ? $"{Name}(*)" : $"{Name}({(Distinct ? "DISTINCT " : "")}{string.Join(", ", Args)})";
}

// ---------- Cláusulas del SELECT ----------

/// <summary>Ítem de la lista del SELECT. Si <see cref="Expr"/> es null representa "*" o "tabla.*".</summary>
public sealed record SelectItem(Expr? Expr, string? Alias, string? StarTable = null);

public sealed record OrderItem(Expr Expr, bool Descending);

public abstract record TableRef;
public sealed record BaseTableRef(string Name, string Alias) : TableRef;
public sealed record JoinRef(TableRef Left, TableRef Right, Expr? On) : TableRef;

// ---------- Sentencias ----------

public abstract record Statement;

public sealed record ColumnSpec(string Name, DbType Type, bool NotNull, bool PrimaryKey);
public sealed record CreateTableStmt(string Name, IReadOnlyList<ColumnSpec> Columns, bool IfNotExists) : Statement;
public sealed record DropTableStmt(string Name, bool IfExists) : Statement;
public sealed record CreateIndexStmt(string Name, string Table, string Column, bool Unique) : Statement;
public sealed record DropIndexStmt(string Name) : Statement;

public sealed record InsertStmt(string Table, IReadOnlyList<string>? Columns, IReadOnlyList<IReadOnlyList<Expr>> Rows) : Statement;
public sealed record UpdateStmt(string Table, IReadOnlyList<(string Column, Expr Value)> Sets, Expr? Where) : Statement;
public sealed record DeleteStmt(string Table, Expr? Where) : Statement;

public sealed record SelectStmt(
    bool Distinct,
    IReadOnlyList<SelectItem> Items,
    TableRef? From,
    Expr? Where,
    IReadOnlyList<Expr> GroupBy,
    Expr? Having,
    IReadOnlyList<OrderItem> OrderBy,
    long? Limit,
    long? Offset) : Statement;

public sealed record ExplainStmt(Statement Inner) : Statement;
public sealed record BeginStmt : Statement;
public sealed record CommitStmt : Statement;
public sealed record RollbackStmt : Statement;
public sealed record CheckpointStmt : Statement;

/// <summary>Utilidades para recorrer y transformar expresiones.</summary>
public static class ExprUtil
{
    /// <summary>
    /// Reconstruye la expresión aplicando <paramref name="f"/> a cada nodo (de arriba hacia abajo).
    /// Si <paramref name="f"/> devuelve algo distinto de null, ese resultado reemplaza al nodo
    /// y no se sigue bajando por él.
    /// </summary>
    public static Expr Transform(Expr e, Func<Expr, Expr?> f)
    {
        var replaced = f(e);
        if (replaced is not null) return replaced;
        return e switch
        {
            Unary u => u with { Operand = Transform(u.Operand, f) },
            Binary b => b with { Left = Transform(b.Left, f), Right = Transform(b.Right, f) },
            IsNull n => n with { Operand = Transform(n.Operand, f) },
            InList i => i with { Operand = Transform(i.Operand, f), Items = i.Items.Select(x => Transform(x, f)).ToList() },
            FuncCall c => c with { Args = c.Args.Select(x => Transform(x, f)).ToList() },
            _ => e
        };
    }

    /// <summary>Visita todos los nodos de la expresión.</summary>
    public static void Visit(Expr e, Action<Expr> visitor)
    {
        Transform(e, node => { visitor(node); return null; });
    }

    public static List<ColumnRef> ColumnRefs(Expr e)
    {
        var result = new List<ColumnRef>();
        Visit(e, node => { if (node is ColumnRef c) result.Add(c); });
        return result;
    }

    public static bool ContainsAggregate(Expr e)
    {
        bool found = false;
        Visit(e, node => { if (node is FuncCall { IsAggregate: true }) found = true; });
        return found;
    }

    /// <summary>Separa "a AND b AND c" en la lista [a, b, c].</summary>
    public static List<Expr> SplitConjuncts(Expr? e)
    {
        var result = new List<Expr>();
        void Walk(Expr x)
        {
            if (x is Binary { Op: "AND" } b) { Walk(b.Left); Walk(b.Right); }
            else result.Add(x);
        }
        if (e is not null) Walk(e);
        return result;
    }

    /// <summary>Une una lista de condiciones con AND (null si la lista está vacía).</summary>
    public static Expr? JoinConjuncts(IEnumerable<Expr> conjuncts)
    {
        Expr? result = null;
        foreach (var c in conjuncts) result = result is null ? c : new Binary("AND", result, c);
        return result;
    }
}
