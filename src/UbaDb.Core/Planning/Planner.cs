using UbaDb.Catalog;
using UbaDb.Common;
using UbaDb.Sql;

namespace UbaDb.Planning;

/// <summary>
/// Traduce el AST de un SELECT a un plan lógico "canónico", sin optimizar. También hace el
/// análisis semántico: verifica que existan las tablas y columnas, expande los "*", etc.
///
/// El plan siempre tiene esta forma (de abajo hacia arriba):
///   Scans y Joins del FROM -> Filter (WHERE) -> Aggregate (GROUP BY) -> Filter (HAVING)
///   -> Sort (ORDER BY) -> Project (lista del SELECT) -> Distinct -> Limit
/// </summary>
public sealed class Planner
{
    private readonly Func<string, Table> _resolveTable;

    /// <param name="resolveTable">Busca una tabla por nombre (y toma los locks que correspondan).</param>
    public Planner(Func<string, Table> resolveTable) => _resolveTable = resolveTable;

    public LogicalNode Plan(SelectStmt select)
    {
        LogicalNode node = select.From is null ? new LogicalSingleRow() : PlanFrom(select.From, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        var input = node.Schema;

        // WHERE
        if (select.Where is not null)
        {
            if (ExprUtil.ContainsAggregate(select.Where))
                throw new DbException("No se pueden usar funciones de agregación en el WHERE (usá HAVING)");
            node = new LogicalFilter(node, Qualify(select.Where, input));
        }

        // Lista del SELECT: se expanden los "*" y se le pone nombre a cada columna de salida.
        var items = new List<(Expr Expr, string Name)>();
        var aliases = new Dictionary<string, Expr>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in select.Items)
        {
            if (item.Expr is null)
            {
                var columns = input.Columns
                    .Where(c => item.StarTable is null || string.Equals(c.Table, item.StarTable, StringComparison.OrdinalIgnoreCase))
                    .ToList();
                if (columns.Count == 0)
                    throw new DbException(item.StarTable is null
                        ? "SELECT * necesita una cláusula FROM"
                        : $"No existe la tabla o alias '{item.StarTable}' en el FROM");
                items.AddRange(columns.Select(c => ((Expr)new ColumnRef(c.Table, c.Name), c.Name)));
            }
            else
            {
                var expr = Qualify(item.Expr, input);
                string name = item.Alias ?? (item.Expr is ColumnRef c ? c.Name : item.Expr.ToString());
                items.Add((expr, name));
                if (item.Alias is not null) aliases[item.Alias] = expr;
            }
        }

        // ORDER BY: admite alias de la lista del SELECT y posiciones (ORDER BY 2).
        var orderBy = select.OrderBy.Select(o =>
        {
            Expr expr;
            if (o.Expr is Literal { Value: long position })
            {
                if (position < 1 || position > items.Count)
                    throw new DbException($"ORDER BY {position}: no existe esa posición en la lista del SELECT");
                expr = items[(int)position - 1].Expr;
            }
            else if (o.Expr is ColumnRef { Table: null } c && aliases.TryGetValue(c.Name, out var aliased))
                expr = aliased;
            else
                expr = Qualify(o.Expr, input);
            return new OrderItem(expr, o.Descending);
        }).ToList();

        var having = select.Having is null ? null : Qualify(select.Having, input);
        var groupBy = select.GroupBy.Select(g => Qualify(g, input)).ToList();

        // GROUP BY y funciones de agregación
        var aggregates = new List<FuncCall>();
        void Collect(Expr e) => ExprUtil.Visit(e, n =>
        {
            if (n is FuncCall { IsAggregate: true } f && aggregates.All(a => a.ToString() != f.ToString()))
                aggregates.Add(f);
        });
        foreach (var (expr, _) in items) Collect(expr);
        if (having is not null) Collect(having);
        foreach (var o in orderBy) Collect(o.Expr);

        if (groupBy.Count > 0 || aggregates.Count > 0)
        {
            if (groupBy.Any(ExprUtil.ContainsAggregate))
                throw new DbException("No se pueden usar funciones de agregación en el GROUP BY");
            foreach (var agg in aggregates)
                if (agg.Args.Any(ExprUtil.ContainsAggregate))
                    throw new DbException($"No se pueden anidar funciones de agregación: {agg}");

            node = new LogicalAggregate(node, groupBy, aggregates);

            // Por encima del Aggregate sólo existen las columnas de agrupamiento y los agregados:
            // las expresiones se reescriben para que hagan referencia a esas columnas de salida.
            var groupTexts = groupBy.Select(g => g.ToString()).ToList();
            var aggTexts = aggregates.Select(a => a.ToString()).ToList();
            Expr Rewrite(Expr e) => ExprUtil.Transform(e, n =>
            {
                string text = n.ToString();
                int g = groupTexts.IndexOf(text);
                if (g >= 0) return new BoundColumn(g, text);
                if (n is FuncCall { IsAggregate: true })
                    return new BoundColumn(groupBy.Count + aggTexts.IndexOf(text), text);
                if (n is ColumnRef c)
                    throw new DbException(
                        $"La columna '{c}' debe aparecer en el GROUP BY o usarse dentro de una función de agregación");
                return null;
            });

            items = items.Select(i => (Rewrite(i.Expr), i.Name)).ToList();
            having = having is null ? null : Rewrite(having);
            orderBy = orderBy.Select(o => new OrderItem(Rewrite(o.Expr), o.Descending)).ToList();
        }

        if (having is not null) node = new LogicalFilter(node, having);
        if (orderBy.Count > 0) node = new LogicalSort(node, orderBy);
        node = new LogicalProject(node, items);
        if (select.Distinct) node = new LogicalDistinct(node);
        if (select.Limit is not null || select.Offset is not null)
            node = new LogicalLimit(node, select.Limit, select.Offset ?? 0);
        return node;
    }

    private LogicalNode PlanFrom(TableRef tableRef, HashSet<string> aliases)
    {
        switch (tableRef)
        {
            case BaseTableRef t:
                if (!aliases.Add(t.Alias))
                    throw new DbException($"La tabla o alias '{t.Alias}' aparece más de una vez en el FROM; usá alias distintos");
                return new LogicalScan(_resolveTable(t.Name), t.Alias);

            case JoinRef j:
                var left = PlanFrom(j.Left, aliases);
                var right = PlanFrom(j.Right, aliases);
                var schema = Schema.Concat(left.Schema, right.Schema);
                return new LogicalJoin(left, right, j.On is null ? null : Qualify(j.On, schema));

            default:
                throw new DbException("Referencia a tabla no soportada");
        }
    }

    /// <summary>
    /// Verifica que todas las columnas de la expresión existan en el esquema y las reescribe
    /// en forma calificada (tabla.columna), para que no queden referencias ambiguas.
    /// </summary>
    public static Expr Qualify(Expr expr, Schema schema) => ExprUtil.Transform(expr, n =>
    {
        if (n is not ColumnRef c) return null;
        var column = schema.Columns[schema.Resolve(c.Table, c.Name)];
        return new ColumnRef(column.Table, column.Name);
    });
}
