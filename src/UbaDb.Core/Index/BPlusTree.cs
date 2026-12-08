using System.Text;
using UbaDb.Common;
using UbaDb.Storage;

namespace UbaDb.Index;

/// <summary>
/// Árbol B+ que asocia claves con RIDs.
///
///   - Los nodos internos sólo guían la búsqueda: el hijo i contiene las claves menores a
///     Keys[i], y el hijo i+1 las mayores o iguales.
///   - Las hojas contienen las claves con sus RIDs y están enlazadas entre sí, lo que
///     permite recorrer rangos en orden sin volver a subir por el árbol.
///   - Un nodo admite como máximo <c>order</c> claves; al superarlas se divide en dos.
///
/// Simplificaciones:
///   - Vive en memoria y se reconstruye a partir de la tabla al abrir la base de datos.
///   - El borrado es "perezoso": quita la entrada de la hoja pero no fusiona ni redistribuye nodos.
/// </summary>
public sealed class BPlusTree
{
    private abstract class Node
    {
        public List<object> Keys = new();
    }

    private sealed class Leaf : Node
    {
        public List<List<RecordId>> Rids = new(); // Rids[i] = registros con la clave Keys[i]
        public Leaf? Next;
    }

    private sealed class Inner : Node
    {
        public List<Node> Children = new();
    }

    private readonly int _order;
    private Node _root = new Leaf();

    public int Height { get; private set; } = 1;
    public int EntryCount { get; private set; }

    public BPlusTree(int order = 64)
    {
        if (order < 3) throw new DbException("El orden del árbol B+ debe ser al menos 3");
        _order = order;
    }

    // ---------- Búsqueda ----------

    /// <summary>Primer índice i tal que keys[i] >= key.</summary>
    private static int LowerBound(List<object> keys, object key)
    {
        int lo = 0, hi = keys.Count;
        while (lo < hi)
        {
            int mid = (lo + hi) / 2;
            if (Values.Compare(keys[mid], key) < 0) lo = mid + 1; else hi = mid;
        }
        return lo;
    }

    /// <summary>Primer índice i tal que keys[i] > key.</summary>
    private static int UpperBound(List<object> keys, object key)
    {
        int lo = 0, hi = keys.Count;
        while (lo < hi)
        {
            int mid = (lo + hi) / 2;
            if (Values.Compare(keys[mid], key) <= 0) lo = mid + 1; else hi = mid;
        }
        return lo;
    }

    private Leaf FindLeaf(object key)
    {
        var node = _root;
        while (node is Inner inner)
            node = inner.Children[UpperBound(inner.Keys, key)];
        return (Leaf)node;
    }

    private Leaf LeftmostLeaf()
    {
        var node = _root;
        while (node is Inner inner) node = inner.Children[0];
        return (Leaf)node;
    }

    /// <summary>Devuelve los RIDs asociados a la clave (vacío si no existe).</summary>
    public IReadOnlyList<RecordId> Find(object key)
    {
        var leaf = FindLeaf(key);
        int i = LowerBound(leaf.Keys, key);
        if (i < leaf.Keys.Count && Values.Compare(leaf.Keys[i], key) == 0) return leaf.Rids[i];
        return Array.Empty<RecordId>();
    }

    public bool ContainsKey(object key) => Find(key).Count > 0;

    /// <summary>Recorre en orden las entradas con clave dentro del rango (los extremos null son abiertos).</summary>
    public IEnumerable<(object Key, RecordId Rid)> Range(object? low, bool lowInclusive, object? high, bool highInclusive)
    {
        var leaf = low is null ? LeftmostLeaf() : FindLeaf(low);
        while (leaf is not null)
        {
            for (int i = 0; i < leaf.Keys.Count; i++)
            {
                var key = leaf.Keys[i];
                if (low is not null)
                {
                    int c = Values.Compare(key, low);
                    if (c < 0 || (c == 0 && !lowInclusive)) continue;
                }
                if (high is not null)
                {
                    int c = Values.Compare(key, high);
                    if (c > 0 || (c == 0 && !highInclusive)) yield break;
                }
                foreach (var rid in leaf.Rids[i].ToArray()) yield return (key, rid);
            }
            leaf = leaf.Next;
        }
    }

    // ---------- Inserción ----------

    /// <summary>
    /// Agrega la entrada (clave, rid). Si ya existía no hace nada y devuelve false: así un
    /// error de sincronización entre la tabla y el índice no duplica entradas.
    /// </summary>
    public bool Insert(object key, RecordId rid)
    {
        var leaf = FindLeaf(key);
        int pos = LowerBound(leaf.Keys, key);
        if (pos < leaf.Keys.Count && Values.Compare(leaf.Keys[pos], key) == 0 && leaf.Rids[pos].Contains(rid))
            return false;

        var split = InsertInto(_root, key, rid);
        if (split is not null)
        {
            // La raíz se dividió: el árbol crece un nivel.
            var newRoot = new Inner();
            newRoot.Keys.Add(split.Value.Key);
            newRoot.Children.Add(_root);
            newRoot.Children.Add(split.Value.Right);
            _root = newRoot;
            Height++;
        }
        EntryCount++;
        return true;
    }

    /// <summary>Inserta en el subárbol. Si el nodo se divide, devuelve la clave separadora y el nuevo hermano derecho.</summary>
    private (object Key, Node Right)? InsertInto(Node node, object key, RecordId rid)
    {
        if (node is Leaf leaf)
        {
            int i = LowerBound(leaf.Keys, key);
            if (i < leaf.Keys.Count && Values.Compare(leaf.Keys[i], key) == 0)
            {
                leaf.Rids[i].Add(rid); // clave duplicada: se agrega a la lista
                return null;
            }
            leaf.Keys.Insert(i, key);
            leaf.Rids.Insert(i, new List<RecordId> { rid });
            if (leaf.Keys.Count <= _order) return null;

            // División de hoja: la mitad derecha pasa a una hoja nueva y su primera clave SE COPIA al padre.
            int mid = leaf.Keys.Count / 2;
            var right = new Leaf
            {
                Keys = leaf.Keys.GetRange(mid, leaf.Keys.Count - mid),
                Rids = leaf.Rids.GetRange(mid, leaf.Rids.Count - mid),
                Next = leaf.Next
            };
            leaf.Keys.RemoveRange(mid, leaf.Keys.Count - mid);
            leaf.Rids.RemoveRange(mid, leaf.Rids.Count - mid);
            leaf.Next = right;
            return (right.Keys[0], right);
        }

        var inner = (Inner)node;
        int idx = UpperBound(inner.Keys, key);
        var childSplit = InsertInto(inner.Children[idx], key, rid);
        if (childSplit is null) return null;

        inner.Keys.Insert(idx, childSplit.Value.Key);
        inner.Children.Insert(idx + 1, childSplit.Value.Right);
        if (inner.Keys.Count <= _order) return null;

        // División de nodo interno: la clave del medio SUBE al padre (no queda en ninguno de los dos).
        int m = inner.Keys.Count / 2;
        var up = inner.Keys[m];
        var rightInner = new Inner
        {
            Keys = inner.Keys.GetRange(m + 1, inner.Keys.Count - m - 1),
            Children = inner.Children.GetRange(m + 1, inner.Children.Count - m - 1)
        };
        inner.Keys.RemoveRange(m, inner.Keys.Count - m);
        inner.Children.RemoveRange(m + 1, inner.Children.Count - m - 1);
        return (up, rightInner);
    }

    // ---------- Borrado ----------

    /// <summary>Quita la entrada (clave, rid). Borrado perezoso: no reequilibra el árbol.</summary>
    public bool Remove(object key, RecordId rid)
    {
        var leaf = FindLeaf(key);
        int i = LowerBound(leaf.Keys, key);
        if (i >= leaf.Keys.Count || Values.Compare(leaf.Keys[i], key) != 0) return false;
        if (!leaf.Rids[i].Remove(rid)) return false;
        if (leaf.Rids[i].Count == 0)
        {
            leaf.Keys.RemoveAt(i);
            leaf.Rids.RemoveAt(i);
        }
        EntryCount--;
        return true;
    }

    // ---------- Visualización ----------

    /// <summary>Devuelve el árbol nivel por nivel, para verlo desde la consola.</summary>
    public string Dump()
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Árbol B+ (orden {_order}, altura {Height}, entradas {EntryCount})");
        var level = new List<Node> { _root };
        int depth = 0;
        while (level.Count > 0)
        {
            sb.Append($"Nivel {depth}: ");
            var next = new List<Node>();
            foreach (var node in level)
            {
                sb.Append('[').Append(string.Join(" ", node.Keys.Select(Values.Format))).Append("] ");
                if (node is Inner inner) next.AddRange(inner.Children);
            }
            sb.AppendLine();
            level = next;
            depth++;
        }
        return sb.ToString();
    }
}
