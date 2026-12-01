using UbaDb.Common;
using UbaDb.Sql;

namespace UbaDb.Execution;

/// <summary>
/// Agrupamiento y agregación (GROUP BY) usando una tabla de hash: cada grupo tiene una
/// entrada con el estado parcial de sus agregados, que se actualiza con cada fila.
///
/// Las filas de salida tienen primero las expresiones del GROUP BY y después un valor
/// por cada función de agregación.
/// </summary>
public sealed class HashAggregate : Operator
{
    private readonly Operator _child;
    private readonly IReadOnlyList<Expr> _groupBy;
    private readonly IReadOnlyList<FuncCall> _aggregates;
    private readonly Func<object?[], object?>[] _groupEval;
    private readonly Func<object?[], object?>?[] _argEval;
    private List<object?[]> _results = new();
    private int _pos;

    public HashAggregate(Operator child, IReadOnlyList<Expr> groupBy, IReadOnlyList<FuncCall> aggregates, Schema schema)
    {
        _child = child;
        _groupBy = groupBy;
        _aggregates = aggregates;
        Schema = schema;
        _groupEval = groupBy.Select(g => ExprCompiler.Compile(g, child.Schema)).ToArray();
        _argEval = aggregates.Select(a =>
        {
            if (a.Star) return null;
            if (a.Args.Count != 1) throw new DbException($"{a.Name} espera exactamente un argumento");
            return ExprCompiler.Compile(a.Args[0], child.Schema);
        }).ToArray();
    }

    public override Schema Schema { get; }
    public override IReadOnlyList<Operator> Children => new[] { _child };

    public override void Open()
    {
        var groups = new Dictionary<object?[], Accumulator[]>(RowKeyComparer.Instance);
        var order = new List<object?[]>(); // para devolver los grupos en orden de aparición

        foreach (var row in _child.Drain())
        {
            var key = _groupEval.Select(e => e(row)).ToArray();
            if (!groups.TryGetValue(key, out var accumulators))
            {
                groups[key] = accumulators = NewAccumulators();
                order.Add(key);
            }
            for (int i = 0; i < accumulators.Length; i++)
                accumulators[i].Add(_argEval[i]?.Invoke(row));
        }

        // Sin GROUP BY siempre hay exactamente un grupo, aunque no haya filas: SELECT COUNT(*) da 0.
        if (_groupBy.Count == 0 && groups.Count == 0)
        {
            var key = Array.Empty<object?>();
            groups[key] = NewAccumulators();
            order.Add(key);
        }

        _results = order
            .Select(key => key.Concat(groups[key].Select(a => a.Result())).ToArray())
            .ToList();
        _pos = 0;
    }

    private Accumulator[] NewAccumulators() => _aggregates.Select(a => new Accumulator(a)).ToArray();

    public override object?[]? Next() => _pos < _results.Count ? _results[_pos++] : null;

    public override void Close() => _results = new List<object?[]>();

    public override string Describe()
    {
        string aggs = string.Join(", ", _aggregates);
        return _groupBy.Count == 0
            ? $"HashAggregate ({aggs})"
            : $"HashAggregate (GROUP BY {string.Join(", ", _groupBy)}; {aggs})";
    }

    /// <summary>Estado parcial de una función de agregación para un grupo.</summary>
    private sealed class Accumulator
    {
        private readonly FuncCall _call;
        private readonly HashSet<object?[]>? _distinct;
        private long _count;
        private long _longSum;
        private double _doubleSum;
        private bool _sawDouble;
        private object? _extreme;

        public Accumulator(FuncCall call)
        {
            _call = call;
            if (call.Distinct) _distinct = new HashSet<object?[]>(RowKeyComparer.Instance);
        }

        public void Add(object? value)
        {
            if (_call.Star) { _count++; return; }
            if (value is null) return; // los agregados ignoran los NULL
            if (_distinct is not null && !_distinct.Add(new[] { value })) return;

            _count++;
            switch (_call.Name)
            {
                case "SUM" or "AVG":
                    if (value is long l) _longSum += l;
                    else if (value is double d) { _doubleSum += d; _sawDouble = true; }
                    else throw new DbException($"{_call.Name} sólo se puede aplicar a valores numéricos");
                    break;
                case "MIN":
                    if (_extreme is null || Values.Compare(value, _extreme) < 0) _extreme = value;
                    break;
                case "MAX":
                    if (_extreme is null || Values.Compare(value, _extreme) > 0) _extreme = value;
                    break;
            }
        }

        public object? Result()
        {
            switch (_call.Name)
            {
                case "COUNT":
                    return _count;
                case "SUM":
                    if (_count == 0) return null;
                    return _sawDouble ? _longSum + _doubleSum : (object)_longSum; // suma de enteros => entero
                case "AVG":
                    if (_count == 0) return null;
                    return (_longSum + _doubleSum) / _count;
                default:
                    return _extreme;
            }
        }
    }
}
