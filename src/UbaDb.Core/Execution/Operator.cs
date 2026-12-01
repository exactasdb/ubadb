using System.Text;
using UbaDb.Common;
using UbaDb.Storage;

namespace UbaDb.Execution;

/// <summary>Nodo de un plan (lógico o físico) que se puede mostrar como árbol con EXPLAIN.</summary>
public interface IPlanNode
{
    string Describe();
    IEnumerable<IPlanNode> PlanChildren { get; }
}

public static class PlanPrinter
{
    public static string Print(IPlanNode root)
    {
        var sb = new StringBuilder();
        void Walk(IPlanNode node, int depth)
        {
            sb.Append(new string(' ', depth * 2)).Append(depth == 0 ? "" : "-> ").AppendLine(node.Describe());
            foreach (var child in node.PlanChildren) Walk(child, depth + 1);
        }
        Walk(root, 0);
        return sb.ToString().TrimEnd();
    }
}

/// <summary>
/// Operador físico del modelo de iteradores ("Volcano"). Cada operador produce filas de a
/// una y se las pide a sus hijos de la misma forma:
///
///   Open()  : prepara la ejecución
///   Next()  : devuelve la próxima fila, o null si no hay más
///   Close() : libera recursos
///
/// Un plan de ejecución es un árbol de operadores; ejecutar la consulta es llamar a
/// Next() sobre la raíz hasta que devuelva null.
/// </summary>
public abstract class Operator : IPlanNode
{
    /// <summary>Esquema de las filas que produce este operador.</summary>
    public abstract Schema Schema { get; }

    public virtual IReadOnlyList<Operator> Children => Array.Empty<Operator>();
    public IEnumerable<IPlanNode> PlanChildren => Children;

    public abstract void Open();
    public abstract object?[]? Next();

    public virtual void Close()
    {
        foreach (var child in Children) child.Close();
    }

    public abstract string Describe();

    /// <summary>
    /// RID de la última fila devuelta. Sólo lo soportan los scans (y Filter, que lo delega);
    /// lo usan UPDATE y DELETE para saber qué registro modificar.
    /// </summary>
    public virtual RecordId CurrentRid =>
        throw new InvalidOperationException($"{GetType().Name} no expone el RID de sus filas");

    /// <summary>Ejecuta el operador hasta el final y devuelve todas las filas.</summary>
    public List<object?[]> Drain()
    {
        var rows = new List<object?[]>();
        Open();
        try
        {
            while (Next() is { } row) rows.Add(row);
        }
        finally
        {
            Close();
        }
        return rows;
    }
}
