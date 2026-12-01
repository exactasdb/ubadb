using UbaDb.Common;

namespace UbaDb.Transactions;

public enum LockMode
{
    Shared = 0,     // S: lectura. Compatible con otros S.
    Exclusive = 1   // X: escritura. Incompatible con todo.
}

/// <summary>
/// Administrador de locks. Implementa Two-Phase Locking estricto (Strict 2PL): los locks se
/// piden a medida que se necesitan y se liberan todos juntos al terminar la transacción.
///
/// La granularidad actual es la tabla (el "recurso" es un string cualquiera, así que se
/// puede bajar a nivel página o registro sin tocar esta clase).
///
/// Deadlocks: cada vez que una transacción tiene que esperar, se actualiza el grafo de
/// espera (wait-for graph) y se busca un ciclo. Si lo hay, se aborta a la que lo cerró.
/// </summary>
public sealed class LockManager
{
    private readonly object _sync = new();
    private readonly Dictionary<string, Dictionary<long, LockMode>> _held = new();
    private readonly Dictionary<long, HashSet<long>> _waitsFor = new();
    private readonly TimeSpan _timeout;

    public LockManager(TimeSpan timeout) => _timeout = timeout;

    public void Acquire(long txnId, string resource, LockMode mode)
    {
        lock (_sync)
        {
            var deadline = DateTime.UtcNow + _timeout;
            while (true)
            {
                if (!_held.TryGetValue(resource, out var holders))
                    _held[resource] = holders = new Dictionary<long, LockMode>();

                // ¿Quiénes me impiden tomar el lock?
                var blockers = holders
                    .Where(h => h.Key != txnId && (mode == LockMode.Exclusive || h.Value == LockMode.Exclusive))
                    .Select(h => h.Key)
                    .ToHashSet();

                if (blockers.Count == 0)
                {
                    _waitsFor.Remove(txnId);
                    // Otorgar (o hacer upgrade de S a X si ya tenía uno más débil).
                    if (!holders.TryGetValue(txnId, out var current) || mode > current)
                        holders[txnId] = mode;
                    return;
                }

                _waitsFor[txnId] = blockers;
                if (ClosesCycle(txnId))
                {
                    _waitsFor.Remove(txnId);
                    throw new DeadlockException(
                        $"Deadlock detectado: la transacción T{txnId} fue abortada al pedir {mode} sobre '{resource}'");
                }

                var remaining = deadline - DateTime.UtcNow;
                if (remaining <= TimeSpan.Zero)
                {
                    _waitsFor.Remove(txnId);
                    throw new LockTimeoutException(
                        $"T{txnId} agotó el tiempo de espera del lock {mode} sobre '{resource}'");
                }
                Monitor.Wait(_sync, remaining);
            }
        }
    }

    /// <summary>¿Existe un camino en el grafo de espera que vuelva a <paramref name="start"/>?</summary>
    private bool ClosesCycle(long start)
    {
        var visited = new HashSet<long>();
        var stack = new Stack<long>(_waitsFor[start]);
        while (stack.Count > 0)
        {
            long txn = stack.Pop();
            if (txn == start) return true;
            if (!visited.Add(txn)) continue;
            if (_waitsFor.TryGetValue(txn, out var next))
                foreach (var n in next) stack.Push(n);
        }
        return false;
    }

    /// <summary>Libera todos los locks de la transacción (fin de la fase de "encogimiento" de 2PL).</summary>
    public void ReleaseAll(long txnId)
    {
        lock (_sync)
        {
            foreach (var resource in _held.Keys.ToList())
            {
                var holders = _held[resource];
                holders.Remove(txnId);
                if (holders.Count == 0) _held.Remove(resource);
            }
            _waitsFor.Remove(txnId);
            Monitor.PulseAll(_sync);
        }
    }

    public List<(string Resource, long TxnId, LockMode Mode)> Snapshot()
    {
        lock (_sync)
        {
            return _held
                .SelectMany(r => r.Value.Select(h => (r.Key, h.Key, h.Value)))
                .OrderBy(x => x.Item1).ThenBy(x => x.Item2)
                .ToList();
        }
    }
}
