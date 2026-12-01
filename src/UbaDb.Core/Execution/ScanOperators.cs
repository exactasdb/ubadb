using UbaDb.Catalog;
using UbaDb.Common;
using UbaDb.Index;
using UbaDb.Storage;

namespace UbaDb.Execution;

/// <summary>Recorrido secuencial: lee todas las filas de la tabla, página por página.</summary>
public sealed class SeqScan : Operator
{
    private readonly Table _table;
    private readonly string _alias;
    private IEnumerator<(RecordId Rid, object?[] Row)>? _rows;
    private RecordId _rid;

    public SeqScan(Table table, string alias)
    {
        _table = table;
        _alias = alias;
        Schema = table.SchemaFor(alias);
    }

    public override Schema Schema { get; }
    public override RecordId CurrentRid => _rid;

    public override void Open() => _rows = _table.Scan().GetEnumerator();

    public override object?[]? Next()
    {
        if (_rows is null || !_rows.MoveNext()) return null;
        _rid = _rows.Current.Rid;
        return _rows.Current.Row;
    }

    public override void Close()
    {
        _rows?.Dispose();
        _rows = null;
    }

    public override string Describe() =>
        _alias.Equals(_table.Name, StringComparison.OrdinalIgnoreCase)
            ? $"SeqScan {_table.Name}"
            : $"SeqScan {_table.Name} AS {_alias}";
}

/// <summary>
/// Recorrido por índice: busca en el árbol B+ los RIDs cuya clave cae en el rango pedido
/// y trae cada fila del heap file.
/// </summary>
public sealed class IndexScan : Operator
{
    private readonly Table _table;
    private readonly IndexDef _index;
    private readonly BPlusTree _tree;
    private readonly object? _low, _high;
    private readonly bool _lowInclusive, _highInclusive;
    private IEnumerator<(object Key, RecordId Rid)>? _entries;
    private RecordId _rid;

    public IndexScan(Table table, string alias, IndexDef index,
        object? low, bool lowInclusive, object? high, bool highInclusive)
    {
        _table = table;
        _index = index;
        _tree = table.Indexes[index.Name];
        _low = low;
        _lowInclusive = lowInclusive;
        _high = high;
        _highInclusive = highInclusive;
        Schema = table.SchemaFor(alias);
    }

    public override Schema Schema { get; }
    public override RecordId CurrentRid => _rid;

    public override void Open() =>
        _entries = _tree.Range(_low, _lowInclusive, _high, _highInclusive).GetEnumerator();

    public override object?[]? Next()
    {
        while (_entries is not null && _entries.MoveNext())
        {
            var row = _table.Get(_entries.Current.Rid);
            if (row is null) continue;
            _rid = _entries.Current.Rid;
            return row;
        }
        return null;
    }

    public override void Close()
    {
        _entries?.Dispose();
        _entries = null;
    }

    public override string Describe()
    {
        string col = _index.Column;
        string condition;
        if (_low is not null && _high is not null && _lowInclusive && _highInclusive && Values.Compare(_low, _high) == 0)
            condition = $"{col} = {Values.Format(_low)}";
        else
        {
            var parts = new List<string>();
            if (_low is not null) parts.Add($"{col} {(_lowInclusive ? ">=" : ">")} {Values.Format(_low)}");
            if (_high is not null) parts.Add($"{col} {(_highInclusive ? "<=" : "<")} {Values.Format(_high)}");
            condition = string.Join(" AND ", parts);
        }
        return $"IndexScan {_table.Name} usando {_index.Name} ({condition})";
    }
}

/// <summary>Produce exactamente una fila sin columnas. Se usa para SELECT sin FROM.</summary>
public sealed class SingleRow : Operator
{
    private bool _done;

    public override Schema Schema => Schema.Empty;
    public override void Open() => _done = false;

    public override object?[]? Next()
    {
        if (_done) return null;
        _done = true;
        return Array.Empty<object?>();
    }

    public override string Describe() => "SingleRow";
}
