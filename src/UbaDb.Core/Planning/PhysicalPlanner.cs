using UbaDb.Catalog;
using UbaDb.Common;
using UbaDb.Execution;
using UbaDb.Sql;

namespace UbaDb.Planning;

/// <summary>
/// Convierte el plan lógico en un plan físico: elige el algoritmo concreto de cada operador.
///
/// Decisiones que toma hoy (todas heurísticas, sin estimar costos):
///   - Filter sobre Scan con "columna = constante" o un rango sobre una columna indexada => IndexScan.
///   - Join con al menos una igualdad entre ambos lados => HashJoin; si no => NestedLoopJoin.
///
/// Un optimizador basado en costos elegiría usando estadísticas.
/// </summary>
public sealed class PhysicalPlanner
{
    public Operator Build(LogicalNode node)
    {
        switch (node)
        {
            case LogicalScan scan:
                return new SeqScan(scan.Table, scan.Alias);
            case LogicalSingleRow:
                return new SingleRow();
            case LogicalFilter filter:
                return BuildFilter(filter);
            case LogicalJoin join:
                return BuildJoin(join);
            case LogicalAggregate agg:
                return new HashAggregate(Build(agg.Child), agg.GroupBy, agg.Aggregates, agg.Schema);
            case LogicalSort sort:
                return new Sort(Build(sort.Child), sort.Keys);
            case LogicalProject project:
                return new Project(Build(project.Child), project.Items, project.Schema);
            case LogicalDistinct distinct:
                return new Distinct(Build(distinct.Child));
            case LogicalLimit limit:
                return new Limit(Build(limit.Child), limit.Limit, limit.Offset);
            default:
                throw new DbException($"Nodo lógico no soportado: {node.GetType().Name}");
        }
    }

    // ---------- Selección de método de acceso ----------

    private Operator BuildFilter(LogicalFilter filter)
    {
        if (filter.Child is not LogicalScan scan)
            return new Filter(Build(filter.Child), filter.Predicate);

        var conjuncts = ExprUtil.SplitConjuncts(filter.Predicate);
        var candidates = conjuncts
            .Select(c => (Conjunct: c, Sarg: TryGetIndexCondition(c, scan)))
            .Where(x => x.Sarg is not null)
            .Select(x => (x.Conjunct, Sarg: x.Sarg!.Value))
            .ToList();

        if (candidates.Count == 0)
            return new Filter(new SeqScan(scan.Table, scan.Alias), filter.Predicate);

        // Se prefiere una igualdad (lo más selectivo); si no hay, se arma un rango con todas
        // las condiciones que haya sobre la primera columna indexada que aparezca.
        var chosen = candidates.Any(c => c.Sarg.Op == "=")
            ? candidates.Where(c => c.Sarg.Op == "=").Take(1).ToList()
            : candidates.Where(c => c.Sarg.Index == candidates[0].Sarg.Index).ToList();

        var index = chosen[0].Sarg.Index;
        object? low = null, high = null;
        bool lowInclusive = false, highInclusive = false;
        foreach (var (_, sarg) in chosen)
        {
            if (sarg.Op is "=" or ">" or ">=")
            {
                bool inclusive = sarg.Op != ">";
                int c = low is null ? 1 : Values.Compare(sarg.Value, low);
                if (c > 0 || (c == 0 && !inclusive)) { low = sarg.Value; lowInclusive = inclusive; }
            }
            if (sarg.Op is "=" or "<" or "<=")
            {
                bool inclusive = sarg.Op != "<";
                int c = high is null ? -1 : Values.Compare(sarg.Value, high);
                if (c < 0 || (c == 0 && !inclusive)) { high = sarg.Value; highInclusive = inclusive; }
            }
        }

        Operator result = new IndexScan(scan.Table, scan.Alias, index, low, lowInclusive, high, highInclusive);

        // Las condiciones que el índice no resuelve se evalúan después con un Filter ("residual").
        var used = chosen.Select(c => c.Conjunct).ToList();
        var residual = ExprUtil.JoinConjuncts(conjuncts.Where(c => !used.Any(u => ReferenceEquals(u, c))));
        return residual is null ? result : new Filter(result, residual);
    }

    /// <summary>
    /// Detecta condiciones de la forma "columna op constante" (o al revés) sobre una columna
    /// con índice. En la jerga se las llama condiciones "sargables".
    /// </summary>
    private static (IndexDef Index, string Op, object Value)? TryGetIndexCondition(Expr conjunct, LogicalScan scan)
    {
        if (conjunct is not Binary { Op: "=" or "<" or "<=" or ">" or ">=" } b) return null;

        ColumnRef column;
        Expr constant;
        string op = b.Op;
        if (b.Left is ColumnRef l && PlanUtil.IsConstant(b.Right))
        {
            column = l;
            constant = b.Right;
        }
        else if (b.Right is ColumnRef r && PlanUtil.IsConstant(b.Left))
        {
            column = r;
            constant = b.Left;
            op = op switch { "<" => ">", "<=" => ">=", ">" => "<", ">=" => "<=", _ => op }; // 5 < x  ==  x > 5
        }
        else return null;

        if (scan.Schema.TryResolve(column.Table, column.Name) is not { } ordinal) return null;
        var index = scan.Table.IndexOn(column.Name);
        if (index is null) return null;

        var value = ExprCompiler.EvaluateConstant(constant);
        if (value is null) return null;

        // El valor tiene que ser comparable con el tipo de la columna.
        bool compatible = scan.Schema.Columns[ordinal].Type switch
        {
            DbType.Int or DbType.Double => Values.IsNumeric(value),
            DbType.Text => value is string,
            DbType.Bool => value is bool,
            _ => false
        };
        return compatible ? (index, op, value) : null;
    }

    // ---------- Selección de algoritmo de join ----------

    private Operator BuildJoin(LogicalJoin join)
    {
        var left = Build(join.Left);
        var right = Build(join.Right);

        var leftKeys = new List<Expr>();
        var rightKeys = new List<Expr>();
        var residual = new List<Expr>();
        foreach (var conjunct in ExprUtil.SplitConjuncts(join.Condition))
        {
            if (conjunct is Binary { Op: "=" } eq && !PlanUtil.IsConstant(eq.Left) && !PlanUtil.IsConstant(eq.Right))
            {
                if (PlanUtil.BindsIn(eq.Left, left.Schema) && PlanUtil.BindsIn(eq.Right, right.Schema))
                {
                    leftKeys.Add(eq.Left);
                    rightKeys.Add(eq.Right);
                    continue;
                }
                if (PlanUtil.BindsIn(eq.Right, left.Schema) && PlanUtil.BindsIn(eq.Left, right.Schema))
                {
                    leftKeys.Add(eq.Right);
                    rightKeys.Add(eq.Left);
                    continue;
                }
            }
            residual.Add(conjunct);
        }

        return leftKeys.Count > 0
            ? new HashJoin(left, right, leftKeys, rightKeys, ExprUtil.JoinConjuncts(residual))
            : new NestedLoopJoin(left, right, join.Condition);
    }
}
