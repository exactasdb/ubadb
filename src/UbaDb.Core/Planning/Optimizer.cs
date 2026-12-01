using UbaDb.Common;
using UbaDb.Sql;

namespace UbaDb.Planning;

/// <summary>
/// Regla de optimización: transforma un plan lógico en otro equivalente (que devuelve las
/// mismas filas) pero, en lo posible, más barato de ejecutar.
/// </summary>
public interface IOptimizerRule
{
    string Name { get; }
    LogicalNode Apply(LogicalNode plan);
}

/// <summary>
/// Optimizador basado en reglas (heurístico): aplica en orden una lista de reglas.
/// Para agregar una optimización nueva alcanza con implementar <see cref="IOptimizerRule"/>
/// y sumarla a <see cref="Rules"/>.
/// </summary>
public sealed class Optimizer
{
    public List<IOptimizerRule> Rules { get; } = new() { new PredicatePushdownRule() };

    public LogicalNode Optimize(LogicalNode plan)
    {
        foreach (var rule in Rules) plan = rule.Apply(plan);
        return plan;
    }
}

/// <summary>
/// "Bajar las selecciones": mueve cada condición lo más cerca posible de las hojas del plan,
/// para descartar filas cuanto antes.
///
///   - Un filtro que sólo usa columnas de una tabla baja hasta quedar sobre el Scan de esa tabla
///     (y ahí el planificador físico puede aprovechar un índice).
///   - Un filtro que relaciona las dos ramas de un Join pasa a ser condición del Join
///     (así un producto cartesiano + WHERE se convierte en un join de verdad).
/// </summary>
public sealed class PredicatePushdownRule : IOptimizerRule
{
    public string Name => "Bajar selecciones (predicate pushdown)";

    public LogicalNode Apply(LogicalNode plan) => Push(plan, new List<Expr>());

    /// <param name="pending">Condiciones que vienen bajando desde más arriba y deben aplicarse en este subárbol.</param>
    private static LogicalNode Push(LogicalNode node, List<Expr> pending)
    {
        switch (node)
        {
            case LogicalFilter filter:
                pending.AddRange(ExprUtil.SplitConjuncts(filter.Predicate));
                return Push(filter.Child, pending);

            case LogicalJoin join:
            {
                pending.AddRange(ExprUtil.SplitConjuncts(join.Condition));
                var toLeft = new List<Expr>();
                var toRight = new List<Expr>();
                var stay = new List<Expr>();
                foreach (var predicate in pending)
                {
                    if (PlanUtil.BindsIn(predicate, join.Left.Schema)) toLeft.Add(predicate);
                    else if (PlanUtil.BindsIn(predicate, join.Right.Schema)) toRight.Add(predicate);
                    else stay.Add(predicate);
                }
                return new LogicalJoin(Push(join.Left, toLeft), Push(join.Right, toRight), ExprUtil.JoinConjuncts(stay));
            }

            case LogicalScan or LogicalSingleRow:
                return Wrap(node, pending);

            default:
            {
                // Aggregate, Sort, Project, etc.: las condiciones no los atraviesan (quedan arriba),
                // pero se sigue optimizando lo que haya debajo.
                var children = node.Children.Select(c => Push(c, new List<Expr>())).ToList();
                return Wrap(node.WithChildren(children), pending);
            }
        }
    }

    private static LogicalNode Wrap(LogicalNode node, List<Expr> predicates)
    {
        var condition = ExprUtil.JoinConjuncts(predicates);
        return condition is null ? node : new LogicalFilter(node, condition);
    }
}

public static class PlanUtil
{
    /// <summary>¿Se puede evaluar la expresión usando únicamente las columnas de este esquema?</summary>
    public static bool BindsIn(Expr expr, Schema schema)
    {
        bool ok = true;
        ExprUtil.Visit(expr, n =>
        {
            if (n is BoundColumn) ok = false;
            else if (n is ColumnRef c)
            {
                try
                {
                    if (schema.TryResolve(c.Table, c.Name) is null) ok = false;
                }
                catch (DbException)
                {
                    ok = false; // ambigua
                }
            }
        });
        return ok;
    }

    /// <summary>¿Es una expresión constante (no depende de ninguna fila)?</summary>
    public static bool IsConstant(Expr expr)
    {
        bool constant = true;
        ExprUtil.Visit(expr, n =>
        {
            if (n is ColumnRef or BoundColumn or FuncCall { IsAggregate: true }) constant = false;
        });
        return constant;
    }
}
