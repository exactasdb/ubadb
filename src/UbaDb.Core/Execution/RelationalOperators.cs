using UbaDb.Common;
using UbaDb.Sql;
using UbaDb.Storage;

namespace UbaDb.Execution;

/// <summary>Selección (σ): deja pasar sólo las filas que cumplen la condición.</summary>
public sealed class Filter : Operator
{
    private readonly Operator _child;
    private readonly Expr _predicate;
    private readonly Func<object?[], bool> _test;

    public Filter(Operator child, Expr predicate)
    {
        _child = child;
        _predicate = predicate;
        _test = ExprCompiler.CompilePredicate(predicate, child.Schema);
    }

    public override Schema Schema => _child.Schema;
    public override IReadOnlyList<Operator> Children => new[] { _child };
    public override RecordId CurrentRid => _child.CurrentRid;

    public override void Open() => _child.Open();

    public override object?[]? Next()
    {
        while (_child.Next() is { } row)
            if (_test(row)) return row;
        return null;
    }

    public override string Describe() => $"Filter ({_predicate})";
}

/// <summary>Proyección (π): calcula las expresiones de la lista del SELECT.</summary>
public sealed class Project : Operator
{
    private readonly Operator _child;
    private readonly IReadOnlyList<(Expr Expr, string Name)> _items;
    private readonly Func<object?[], object?>[] _evaluators;

    public Project(Operator child, IReadOnlyList<(Expr Expr, string Name)> items, Schema schema)
    {
        _child = child;
        _items = items;
        Schema = schema;
        _evaluators = items.Select(i => ExprCompiler.Compile(i.Expr, child.Schema)).ToArray();
    }

    public override Schema Schema { get; }
    public override IReadOnlyList<Operator> Children => new[] { _child };

    public override void Open() => _child.Open();

    public override object?[]? Next()
    {
        if (_child.Next() is not { } row) return null;
        var result = new object?[_evaluators.Length];
        for (int i = 0; i < result.Length; i++) result[i] = _evaluators[i](row);
        return result;
    }

    public override string Describe() => $"Project ({string.Join(", ", _items.Select(i => i.Expr.ToString()))})";
}

/// <summary>
/// Join por ciclos anidados: por cada fila de la izquierda recorre todas las de la derecha.
/// Sirve para cualquier condición, pero cuesta |izq| x |der| comparaciones.
/// (La entrada derecha se materializa en memoria al abrir.)
/// </summary>
public sealed class NestedLoopJoin : Operator
{
    private readonly Operator _left, _right;
    private readonly Expr? _condition;
    private readonly Func<object?[], bool>? _test;
    private List<object?[]> _rightRows = new();
    private object?[]? _leftRow;
    private int _rightPos;

    public NestedLoopJoin(Operator left, Operator right, Expr? condition)
    {
        _left = left;
        _right = right;
        _condition = condition;
        Schema = Schema.Concat(left.Schema, right.Schema);
        _test = condition is null ? null : ExprCompiler.CompilePredicate(condition, Schema);
    }

    public override Schema Schema { get; }
    public override IReadOnlyList<Operator> Children => new[] { _left, _right };

    public override void Open()
    {
        _rightRows = _right.Drain();
        _left.Open();
        _leftRow = null;
        _rightPos = 0;
    }

    public override object?[]? Next()
    {
        while (true)
        {
            if (_leftRow is null)
            {
                _leftRow = _left.Next();
                if (_leftRow is null) return null;
                _rightPos = 0;
            }

            while (_rightPos < _rightRows.Count)
            {
                var joined = Concat(_leftRow, _rightRows[_rightPos++]);
                if (_test is null || _test(joined)) return joined;
            }
            _leftRow = null;
        }
    }

    public override void Close() => _left.Close();

    public override string Describe() =>
        _condition is null ? "NestedLoopJoin (producto cartesiano)" : $"NestedLoopJoin ({_condition})";

    internal static object?[] Concat(object?[] a, object?[] b)
    {
        var result = new object?[a.Length + b.Length];
        a.CopyTo(result, 0);
        b.CopyTo(result, a.Length);
        return result;
    }
}

/// <summary>
/// Hash join para condiciones de igualdad. Fase de construcción (build): arma una tabla de
/// hash con la entrada derecha. Fase de prueba (probe): por cada fila de la izquierda busca
/// sus coincidencias en la tabla. Cuesta aproximadamente |izq| + |der|.
/// </summary>
public sealed class HashJoin : Operator
{
    private readonly Operator _left, _right;
    private readonly IReadOnlyList<Expr> _leftKeys, _rightKeys;
    private readonly Expr? _residual;
    private readonly Func<object?[], object?>[] _leftEval, _rightEval;
    private readonly Func<object?[], bool>? _residualTest;
    private Dictionary<object?[], List<object?[]>> _table = new(RowKeyComparer.Instance);
    private object?[]? _leftRow;
    private List<object?[]>? _matches;
    private int _matchPos;

    public HashJoin(Operator left, Operator right,
        IReadOnlyList<Expr> leftKeys, IReadOnlyList<Expr> rightKeys, Expr? residual)
    {
        _left = left;
        _right = right;
        _leftKeys = leftKeys;
        _rightKeys = rightKeys;
        _residual = residual;
        Schema = Schema.Concat(left.Schema, right.Schema);
        _leftEval = leftKeys.Select(k => ExprCompiler.Compile(k, left.Schema)).ToArray();
        _rightEval = rightKeys.Select(k => ExprCompiler.Compile(k, right.Schema)).ToArray();
        _residualTest = residual is null ? null : ExprCompiler.CompilePredicate(residual, Schema);
    }

    public override Schema Schema { get; }
    public override IReadOnlyList<Operator> Children => new[] { _left, _right };

    private static object?[]? Key(Func<object?[], object?>[] evaluators, object?[] row)
    {
        var key = new object?[evaluators.Length];
        for (int i = 0; i < key.Length; i++)
        {
            key[i] = evaluators[i](row);
            if (key[i] is null) return null; // NULL nunca es igual a nada: la fila no puede hacer join
        }
        return key;
    }

    public override void Open()
    {
        // Build
        _table = new Dictionary<object?[], List<object?[]>>(RowKeyComparer.Instance);
        foreach (var row in _right.Drain())
        {
            var key = Key(_rightEval, row);
            if (key is null) continue;
            if (!_table.TryGetValue(key, out var bucket)) _table[key] = bucket = new List<object?[]>();
            bucket.Add(row);
        }

        _left.Open();
        _leftRow = null;
        _matches = null;
    }

    public override object?[]? Next()
    {
        // Probe
        while (true)
        {
            if (_matches is null)
            {
                _leftRow = _left.Next();
                if (_leftRow is null) return null;
                var key = Key(_leftEval, _leftRow);
                if (key is null || !_table.TryGetValue(key, out _matches))
                {
                    _matches = null;
                    continue;
                }
                _matchPos = 0;
            }

            while (_matchPos < _matches.Count)
            {
                var joined = NestedLoopJoin.Concat(_leftRow!, _matches[_matchPos++]);
                if (_residualTest is null || _residualTest(joined)) return joined;
            }
            _matches = null;
        }
    }

    public override void Close() => _left.Close();

    public override string Describe()
    {
        var pairs = _leftKeys.Zip(_rightKeys, (l, r) => $"{l} = {r}");
        string text = $"HashJoin ({string.Join(" AND ", pairs)})";
        return _residual is null ? text : $"{text} residual ({_residual})";
    }
}

/// <summary>Ordenamiento en memoria (operador bloqueante: necesita toda la entrada antes de producir filas).</summary>
public sealed class Sort : Operator
{
    private readonly Operator _child;
    private readonly IReadOnlyList<OrderItem> _keys;
    private readonly Func<object?[], object?>[] _evaluators;
    private List<object?[]> _sorted = new();
    private int _pos;

    public Sort(Operator child, IReadOnlyList<OrderItem> keys)
    {
        _child = child;
        _keys = keys;
        _evaluators = keys.Select(k => ExprCompiler.Compile(k.Expr, child.Schema)).ToArray();
    }

    public override Schema Schema => _child.Schema;
    public override IReadOnlyList<Operator> Children => new[] { _child };

    public override void Open()
    {
        var entries = _child.Drain()
            .Select((row, index) => (Keys: _evaluators.Select(e => e(row)).ToArray(), Row: row, Index: index))
            .ToList();

        entries.Sort((a, b) =>
        {
            for (int i = 0; i < _keys.Count; i++)
            {
                int c = Values.Compare(a.Keys[i], b.Keys[i]);
                if (c != 0) return _keys[i].Descending ? -c : c;
            }
            return a.Index.CompareTo(b.Index); // empate: se conserva el orden de llegada (orden estable)
        });

        _sorted = entries.Select(e => e.Row).ToList();
        _pos = 0;
    }

    public override object?[]? Next() => _pos < _sorted.Count ? _sorted[_pos++] : null;

    public override void Close() => _sorted = new List<object?[]>();

    public override string Describe() =>
        $"Sort ({string.Join(", ", _keys.Select(k => k.Expr + (k.Descending ? " DESC" : "")))})";
}

/// <summary>Elimina filas duplicadas usando una tabla de hash (conserva el orden de llegada).</summary>
public sealed class Distinct : Operator
{
    private readonly Operator _child;
    private HashSet<object?[]> _seen = new(RowKeyComparer.Instance);

    public Distinct(Operator child) => _child = child;

    public override Schema Schema => _child.Schema;
    public override IReadOnlyList<Operator> Children => new[] { _child };

    public override void Open()
    {
        _seen = new HashSet<object?[]>(RowKeyComparer.Instance);
        _child.Open();
    }

    public override object?[]? Next()
    {
        while (_child.Next() is { } row)
            if (_seen.Add(row)) return row;
        return null;
    }

    public override string Describe() => "Distinct";
}

/// <summary>LIMIT / OFFSET: saltea las primeras filas y corta al llegar al límite.</summary>
public sealed class Limit : Operator
{
    private readonly Operator _child;
    private readonly long? _limit;
    private readonly long _offset;
    private long _returned;

    public Limit(Operator child, long? limit, long offset)
    {
        _child = child;
        _limit = limit;
        _offset = offset;
    }

    public override Schema Schema => _child.Schema;
    public override IReadOnlyList<Operator> Children => new[] { _child };

    public override void Open()
    {
        _child.Open();
        _returned = 0;
        for (long i = 0; i < _offset; i++)
            if (_child.Next() is null) break;
    }

    public override object?[]? Next()
    {
        if (_limit is not null && _returned >= _limit) return null;
        var row = _child.Next();
        if (row is not null) _returned++;
        return row;
    }

    public override string Describe() =>
        _limit is null ? $"Limit (OFFSET {_offset})" : $"Limit ({_limit}{(_offset > 0 ? $" OFFSET {_offset}" : "")})";
}
