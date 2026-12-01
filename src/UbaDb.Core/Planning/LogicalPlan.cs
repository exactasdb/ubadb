using UbaDb.Catalog;
using UbaDb.Common;
using UbaDb.Execution;
using UbaDb.Sql;

namespace UbaDb.Planning;

/// <summary>
/// Plan lógico: árbol de operadores del álgebra relacional. Dice QUÉ hay que calcular, pero
/// no CÓMO (por ejemplo, un LogicalJoin no dice si será un hash join o un nested loop).
/// El optimizador transforma un plan lógico en otro equivalente pero más barato.
/// </summary>
public abstract class LogicalNode : IPlanNode
{
    public abstract Schema Schema { get; }
    public virtual IReadOnlyList<LogicalNode> Children => Array.Empty<LogicalNode>();
    public IEnumerable<IPlanNode> PlanChildren => Children;

    /// <summary>Devuelve una copia de este nodo con otros hijos (los nodos son inmutables).</summary>
    public virtual LogicalNode WithChildren(IReadOnlyList<LogicalNode> children) => this;

    public abstract string Describe();
}

public sealed class LogicalScan : LogicalNode
{
    public Table Table { get; }
    public string Alias { get; }
    public override Schema Schema { get; }

    public LogicalScan(Table table, string alias)
    {
        Table = table;
        Alias = alias;
        Schema = table.SchemaFor(alias);
    }

    public override string Describe() =>
        Alias.Equals(Table.Name, StringComparison.OrdinalIgnoreCase) ? $"Scan {Table.Name}" : $"Scan {Table.Name} AS {Alias}";
}

/// <summary>Relación con una única fila sin columnas (SELECT sin FROM).</summary>
public sealed class LogicalSingleRow : LogicalNode
{
    public override Schema Schema => Schema.Empty;
    public override string Describe() => "SingleRow";
}

public sealed class LogicalFilter : LogicalNode
{
    public LogicalNode Child { get; }
    public Expr Predicate { get; }

    public LogicalFilter(LogicalNode child, Expr predicate)
    {
        Child = child;
        Predicate = predicate;
    }

    public override Schema Schema => Child.Schema;
    public override IReadOnlyList<LogicalNode> Children => new[] { Child };
    public override LogicalNode WithChildren(IReadOnlyList<LogicalNode> c) => new LogicalFilter(c[0], Predicate);
    public override string Describe() => $"Filter ({Predicate})";
}

public sealed class LogicalJoin : LogicalNode
{
    public LogicalNode Left { get; }
    public LogicalNode Right { get; }
    public Expr? Condition { get; }
    public override Schema Schema { get; }

    public LogicalJoin(LogicalNode left, LogicalNode right, Expr? condition)
    {
        Left = left;
        Right = right;
        Condition = condition;
        Schema = Schema.Concat(left.Schema, right.Schema);
    }

    public override IReadOnlyList<LogicalNode> Children => new[] { Left, Right };
    public override LogicalNode WithChildren(IReadOnlyList<LogicalNode> c) => new LogicalJoin(c[0], c[1], Condition);
    public override string Describe() => Condition is null ? "Join (producto cartesiano)" : $"Join ({Condition})";
}

public sealed class LogicalAggregate : LogicalNode
{
    public LogicalNode Child { get; }
    public IReadOnlyList<Expr> GroupBy { get; }
    public IReadOnlyList<FuncCall> Aggregates { get; }
    public override Schema Schema { get; }

    public LogicalAggregate(LogicalNode child, IReadOnlyList<Expr> groupBy, IReadOnlyList<FuncCall> aggregates)
    {
        Child = child;
        GroupBy = groupBy;
        Aggregates = aggregates;
        Schema = new Schema(
            groupBy.Select(g => new Column(g.ToString()))
                .Concat(aggregates.Select(a => new Column(a.ToString()))));
    }

    public override IReadOnlyList<LogicalNode> Children => new[] { Child };
    public override LogicalNode WithChildren(IReadOnlyList<LogicalNode> c) => new LogicalAggregate(c[0], GroupBy, Aggregates);

    public override string Describe() => GroupBy.Count == 0
        ? $"Aggregate ({string.Join(", ", Aggregates)})"
        : $"Aggregate (GROUP BY {string.Join(", ", GroupBy)}; {string.Join(", ", Aggregates)})";
}

public sealed class LogicalSort : LogicalNode
{
    public LogicalNode Child { get; }
    public IReadOnlyList<OrderItem> Keys { get; }

    public LogicalSort(LogicalNode child, IReadOnlyList<OrderItem> keys)
    {
        Child = child;
        Keys = keys;
    }

    public override Schema Schema => Child.Schema;
    public override IReadOnlyList<LogicalNode> Children => new[] { Child };
    public override LogicalNode WithChildren(IReadOnlyList<LogicalNode> c) => new LogicalSort(c[0], Keys);
    public override string Describe() => $"Sort ({string.Join(", ", Keys.Select(k => k.Expr + (k.Descending ? " DESC" : "")))})";
}

public sealed class LogicalProject : LogicalNode
{
    public LogicalNode Child { get; }
    public IReadOnlyList<(Expr Expr, string Name)> Items { get; }
    public override Schema Schema { get; }

    public LogicalProject(LogicalNode child, IReadOnlyList<(Expr Expr, string Name)> items)
    {
        Child = child;
        Items = items;
        Schema = new Schema(items.Select(item =>
        {
            // Si el ítem es una columna "pelada" se conservan su tipo y su tabla de origen.
            if (item.Expr is ColumnRef c && child.Schema.TryResolve(c.Table, c.Name) is { } i)
                return new Column(item.Name, child.Schema.Columns[i].Type, child.Schema.Columns[i].Table);
            return new Column(item.Name);
        }));
    }

    public override IReadOnlyList<LogicalNode> Children => new[] { Child };
    public override LogicalNode WithChildren(IReadOnlyList<LogicalNode> c) => new LogicalProject(c[0], Items);
    public override string Describe() => $"Project ({string.Join(", ", Items.Select(i => i.Expr.ToString()))})";
}

public sealed class LogicalDistinct : LogicalNode
{
    public LogicalNode Child { get; }
    public LogicalDistinct(LogicalNode child) => Child = child;

    public override Schema Schema => Child.Schema;
    public override IReadOnlyList<LogicalNode> Children => new[] { Child };
    public override LogicalNode WithChildren(IReadOnlyList<LogicalNode> c) => new LogicalDistinct(c[0]);
    public override string Describe() => "Distinct";
}

public sealed class LogicalLimit : LogicalNode
{
    public LogicalNode Child { get; }
    public long? Limit { get; }
    public long Offset { get; }

    public LogicalLimit(LogicalNode child, long? limit, long offset)
    {
        Child = child;
        Limit = limit;
        Offset = offset;
    }

    public override Schema Schema => Child.Schema;
    public override IReadOnlyList<LogicalNode> Children => new[] { Child };
    public override LogicalNode WithChildren(IReadOnlyList<LogicalNode> c) => new LogicalLimit(c[0], Limit, Offset);
    public override string Describe() => Limit is null ? $"Limit (OFFSET {Offset})" : $"Limit ({Limit}{(Offset > 0 ? $" OFFSET {Offset}" : "")})";
}
