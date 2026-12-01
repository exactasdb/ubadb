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

    public RecordId Insert(Transaction txn, object?[] values)
    {
        var row = Validate(values);
        CheckUnique(row, oldRow: null);
        var rid = Heap.Insert(txn, RowSerializer.Serialize(row, _types));
        AddToIndexes(row, rid);
        return rid;
    }

    public void Delete(Transaction txn, RecordId rid, object?[] row)
    {
        Heap.Delete(txn, rid);
        RemoveFromIndexes(row, rid);
    }

    public void Update(Transaction txn, RecordId rid, object?[] oldRow, object?[] newValues)
    {
        var newRow = Validate(newValues);
        CheckUnique(newRow, oldRow);
        var data = RowSerializer.Serialize(newRow, _types);

        var newRid = rid;
        if (!Heap.Update(txn, rid, data))
        {
            // No entra en su página: se mueve a otra (cambia el RID).
            Heap.Delete(txn, rid);
            newRid = Heap.Insert(txn, data);
        }
        RemoveFromIndexes(oldRow, rid);
        AddToIndexes(newRow, newRid);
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

    private void CheckUnique(object?[] newRow, object?[]? oldRow)
    {
        foreach (var index in Def.Indexes.Where(i => i.Unique))
        {
            int col = ColumnIndex(index.Column);
            var key = newRow[col];
            if (key is null) continue; // los NULL no se indexan ni chocan entre sí
            if (oldRow is not null && oldRow[col] is not null && Values.Compare(oldRow[col], key) == 0)
                continue; // la clave no cambió
            if (Indexes[index.Name].ContainsKey(key))
                throw new ConstraintException(
                    $"Clave duplicada: ya existe una fila con {Name}.{index.Column} = {Values.Format(key)} (índice '{index.Name}')");
        }
    }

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
