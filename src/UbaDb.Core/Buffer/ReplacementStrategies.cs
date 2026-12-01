using UbaDb.Common;

namespace UbaDb.Buffer;

/// <summary>
/// Política de reemplazo del Buffer Pool: decide qué frame desalojar cuando no hay lugar.
/// El Buffer Pool le avisa de cada evento y le pide una víctima cuando la necesita.
///
/// Para agregar una política nueva (por ejemplo LRU-K, 2Q o ARC) alcanza con implementar
/// esta interfaz y registrarla en <see cref="ReplacementStrategies.Create"/>.
/// </summary>
public interface IReplacementStrategy
{
    string Name { get; }

    /// <summary>Se llama una vez, con la cantidad de frames del pool.</summary>
    void Initialize(int capacity);

    /// <summary>Se cargó una página nueva en el frame.</summary>
    void OnLoad(int frame);

    /// <summary>Se accedió a una página que ya estaba en el frame (hit).</summary>
    void OnAccess(int frame);

    /// <summary>La página del frame fue desalojada o descartada.</summary>
    void OnRemove(int frame);

    /// <summary>
    /// Elige el frame a desalojar entre los que cumplen <paramref name="canEvict"/>
    /// (los que no están pinneados). Devuelve -1 si no hay ninguno.
    /// </summary>
    int PickVictim(Func<int, bool> canEvict);
}

/// <summary>FIFO: desaloja la página que hace más tiempo fue cargada.</summary>
public sealed class FifoStrategy : IReplacementStrategy
{
    private readonly LinkedList<int> _queue = new();

    public string Name => "FIFO";
    public void Initialize(int capacity) { }
    public void OnLoad(int frame) => _queue.AddLast(frame);
    public void OnAccess(int frame) { }
    public void OnRemove(int frame) => _queue.Remove(frame);

    public int PickVictim(Func<int, bool> canEvict)
    {
        foreach (var frame in _queue)
            if (canEvict(frame)) return frame;
        return -1;
    }
}

/// <summary>LRU: desaloja la página que hace más tiempo no se usa.</summary>
public sealed class LruStrategy : IReplacementStrategy
{
    private readonly LinkedList<int> _order = new(); // del menos al más recientemente usado
    private readonly Dictionary<int, LinkedListNode<int>> _nodes = new();

    public string Name => "LRU";
    public void Initialize(int capacity) { }

    public void OnLoad(int frame) => _nodes[frame] = _order.AddLast(frame);

    public void OnAccess(int frame)
    {
        if (!_nodes.TryGetValue(frame, out var node)) return;
        _order.Remove(node);
        _order.AddLast(node);
    }

    public void OnRemove(int frame)
    {
        if (_nodes.Remove(frame, out var node)) _order.Remove(node);
    }

    public int PickVictim(Func<int, bool> canEvict)
    {
        foreach (var frame in _order)
            if (canEvict(frame)) return frame;
        return -1;
    }
}

/// <summary>
/// Clock (segunda oportunidad): una aguja recorre los frames en círculo. Si el frame tiene
/// el bit de referencia prendido se lo apaga y sigue; si lo tiene apagado, es la víctima.
/// </summary>
public sealed class ClockStrategy : IReplacementStrategy
{
    private bool[] _present = Array.Empty<bool>();
    private bool[] _referenced = Array.Empty<bool>();
    private int _hand;

    public string Name => "CLOCK";

    public void Initialize(int capacity)
    {
        _present = new bool[capacity];
        _referenced = new bool[capacity];
    }

    public void OnLoad(int frame) { _present[frame] = true; _referenced[frame] = true; }
    public void OnAccess(int frame) => _referenced[frame] = true;
    public void OnRemove(int frame) { _present[frame] = false; _referenced[frame] = false; }

    public int PickVictim(Func<int, bool> canEvict)
    {
        int n = _present.Length;
        for (int step = 0; step < 2 * n; step++)
        {
            int frame = _hand;
            _hand = (_hand + 1) % n;
            if (!_present[frame] || !canEvict(frame)) continue;
            if (_referenced[frame]) { _referenced[frame] = false; continue; }
            return frame;
        }
        return -1;
    }
}

public static class ReplacementStrategies
{
    public static IReplacementStrategy Create(string name) => name.ToLowerInvariant() switch
    {
        "fifo" => new FifoStrategy(),
        "lru" => new LruStrategy(),
        "clock" => new ClockStrategy(),
        _ => throw new DbException($"Política de reemplazo desconocida: '{name}' (opciones: fifo, lru, clock)")
    };
}
