using UbaDb.Common;
using UbaDb.Index;
using UbaDb.Storage;
using UbaDb.Transactions;
using UbaDb.Wal;

namespace UbaDb.Catalog;

/// <summary>
/// Tabla "viva": une la definición del catálogo, el heap file donde están las filas y los
/// índices. Toda modificación de datos pasa por acá, y es donde se verifican las
/// restricciones (tipos, NOT NULL, UNIQUE) y se mantienen los índices sincronizados.
/// </summary>
public sealed class Table
{
    public TableDef Def { get; }
    public HeapFile Heap { get; }
    public Dictionary<string, BPlusTree> Indexes { get; } = new(StringComparer.OrdinalIgnoreCase);

    private readonly DbType[] _types;
    private readonly int _btreeOrder;

    public string Name => Def.Name;

    public Table(TableDef def, HeapFile heap, int btreeOrder)
    {
        Def = def;
        Heap = heap;
        _btreeOrder = btreeOrder;
        _types = def.Columns.Select(c => c.Type).ToArray();
    }

    public Schema SchemaFor(string alias) =>
        new(Def.Columns.Select(c => new Column(c.Name, c.Type, alias)));

    public int ColumnIndex(string name)
    {
        int i = Def.Columns.FindIndex(c => c.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (i < 0) throw new DbException($"La tabla '{Name}' no tiene una columna '{name}'");
        return i;
    }

    public IndexDef? IndexOn(string column) =>
        Def.Indexes.FirstOrDefault(i => i.Column.Equals(column, StringComparison.OrdinalIgnoreCase));

    public object?[] Decode(byte[] data) => RowSerializer.Deserialize(data, _types);

    // ---------- Lectura ----------

    public IEnumerable<(RecordId Rid, object?[] Row)> Scan()
    {
        foreach (var (rid, data) in Heap.Scan())
            yield return (rid, Decode(data));
    }

    public object?[]? Get(RecordId rid)
    {
        var data = Heap.Get(rid);
        return data is null ? null : Decode(data);
    }

    // ---------- Modificación ----------

    // Invariante que necesita el ROLLBACK: cada operación sobre el heap file (que deja un
    // registro en el log) va seguida de inmediato por su cambio en los índices. Así, si algo
    // falla a mitad de camino, UndoIndexChanges deshace exactamente los cambios de índice que
    // se llegaron a aplicar. Por eso todas las validaciones se hacen antes de tocar el heap.

    public RecordId Insert(Transaction txn, object?[] values)
    {
        var row = Validate(values);
        var data = Encode(row);
        CheckUnique(new[] { (Rid: (RecordId?)null, OldRow: (object?[]?)null, NewRow: row) });
        var rid = Heap.Insert(txn, data);
        AddToIndexes(row, rid);
        return rid;
    }

    public void Delete(Transaction txn, RecordId rid, object?[] row)
    {
        Heap.Delete(txn, rid);
        RemoveFromIndexes(row, rid);
    }

    public void Update(Transaction txn, RecordId rid, object?[] oldRow, object?[] newValues) =>
        UpdateMany(txn, new[] { (rid, oldRow, newValues) });

    /// <summary>
    /// Modifica varias filas como una sola sentencia. Las restricciones UNIQUE se verifican
    /// sobre el estado final, como pide SQL: <c>UPDATE t SET id = id + 1</c> es válido aunque
    /// en un estado intermedio dos filas tengan la misma clave.
    /// </summary>
    public void UpdateMany(Transaction txn, IReadOnlyList<(RecordId Rid, object?[] OldRow, object?[] NewValues)> changes)
    {
        // 1. Validar y serializar todo antes de modificar nada.
        var prepared = changes
            .Select(c =>
            {
                var newRow = Validate(c.NewValues);
                return (c.Rid, c.OldRow, NewRow: newRow, Data: Encode(newRow));
            })
            .ToList();
        CheckUnique(prepared.Select(p => (Rid: (RecordId?)p.Rid, OldRow: (object?[]?)p.OldRow, p.NewRow)).ToList());

        // 2. Aplicar fila por fila. Los árboles B+ admiten varios RID por clave, así que un
        //    estado intermedio con claves repetidas no es un problema.
        foreach (var (rid, oldRow, newRow, data) in prepared)
        {
            if (Heap.Update(txn, rid, data))
            {
                RemoveFromIndexes(oldRow, rid);
                AddToIndexes(newRow, rid);
                continue;
            }

            // No entra en su página: se mueve a otra (cambia el RID). Cada paso del heap
            // va seguido de su cambio en los índices (ver la invariante de arriba).
            Heap.Delete(txn, rid);
            RemoveFromIndexes(oldRow, rid);
            var newRid = Heap.Insert(txn, data);
            AddToIndexes(newRow, newRid);
        }
    }

    /// <summary>Serializa la fila y rechaza las que no entran en una página.</summary>
    private byte[] Encode(object?[] row)
    {
        var data = RowSerializer.Serialize(row, _types);
        if (data.Length > SlottedPage.MaxRecordSize)
            throw new DbException(
                $"La fila ocupa {data.Length} bytes y el máximo soportado es {SlottedPage.MaxRecordSize}");
        return data;
    }

    private object?[] Validate(object?[] values)
    {
        if (values.Length != Def.Columns.Count)
            throw new DbException($"La tabla '{Name}' tiene {Def.Columns.Count} columnas y se recibieron {values.Length} valores");

        var row = new object?[values.Length];
        for (int i = 0; i < values.Length; i++)
        {
            var col = Def.Columns[i];
            row[i] = Values.Coerce(values[i], col.Type, col.Name);
            if (row[i] is null && (col.NotNull || col.PrimaryKey))
                throw new ConstraintException($"La columna '{Name}.{col.Name}' no admite NULL");
        }
        return row;
    }

    /// <summary>
    /// Verifica los índices únicos sobre el estado que quedaría después de aplicar todos los
    /// cambios. <c>Rid</c> es null para una fila nueva (INSERT). Las filas del lote se cuentan
    /// con su clave nueva; el índice aporta solo las filas que el lote no modifica.
    /// </summary>
    private void CheckUnique(IReadOnlyList<(RecordId? Rid, object?[]? OldRow, object?[] NewRow)> changes)
    {
        var touched = changes.Where(c => c.Rid is not null).Select(c => c.Rid!.Value).ToHashSet();
        foreach (var index in Def.Indexes.Where(i => i.Unique))
        {
            int col = ColumnIndex(index.Column);
            var tree = Indexes[index.Name];

            // Claves repetidas dentro del propio lote (los NULL no se indexan ni chocan entre sí).
            var keys = changes.Select(c => c.NewRow[col]).Where(k => k is not null).Select(k => k!).ToList();
            keys.Sort(Values.Compare);
            for (int i = 1; i < keys.Count; i++)
                if (Values.Compare(keys[i - 1], keys[i]) == 0) throw Duplicate(index, keys[i]);

            // Claves que chocan con una fila que el lote no modifica.
            foreach (var (_, oldRow, newRow) in changes)
            {
                var key = newRow[col];
                if (key is null) continue;
                if (oldRow is not null && oldRow[col] is not null && Values.Compare(oldRow[col], key) == 0)
                    continue; // la clave no cambió
                if (tree.Find(key).Any(rid => !touched.Contains(rid))) throw Duplicate(index, key);
            }
        }
    }

    private ConstraintException Duplicate(IndexDef index, object key) =>
        new($"Clave duplicada: ya existe una fila con {Name}.{index.Column} = {Values.Format(key)} (índice '{index.Name}')");

    private void AddToIndexes(object?[] row, RecordId rid)
    {
        foreach (var index in Def.Indexes)
        {
            var key = row[ColumnIndex(index.Column)];
            if (key is not null) Indexes[index.Name].Insert(key, rid);
        }
    }

    private void RemoveFromIndexes(object?[] row, RecordId rid)
    {
        foreach (var index in Def.Indexes)
        {
            var key = row[ColumnIndex(index.Column)];
            if (key is not null) Indexes[index.Name].Remove(key, rid);
        }
    }

    // ---------- Índices ----------

    /// <summary>Construye (o reconstruye) un índice recorriendo toda la tabla.</summary>
    public void BuildIndex(IndexDef index)
    {
        var tree = new BPlusTree(_btreeOrder);
        int col = ColumnIndex(index.Column);
        foreach (var (rid, row) in Scan())
        {
            var key = row[col];
            if (key is null) continue;
            if (index.Unique && tree.ContainsKey(key))
                throw new ConstraintException(
                    $"No se puede crear el índice único '{index.Name}': el valor {Values.Format(key)} está repetido");
            tree.Insert(key, rid);
        }
        Indexes[index.Name] = tree;
    }

    /// <summary>
    /// Mantiene los índices cuando se deshace una operación (ROLLBACK). Recibe el registro de
    /// log original que acaba de ser compensado en el heap file.
    /// </summary>
    public void UndoIndexChanges(LogRecord undone)
    {
        switch (undone.Type)
        {
            case LogRecordType.Insert:
                RemoveFromIndexes(Decode(undone.After!), undone.Rid);
                break;
            case LogRecordType.Delete:
                AddToIndexes(Decode(undone.Before!), undone.Rid);
                break;
            case LogRecordType.Update:
                RemoveFromIndexes(Decode(undone.After!), undone.Rid);
                AddToIndexes(Decode(undone.Before!), undone.Rid);
                break;
        }
    }
}
