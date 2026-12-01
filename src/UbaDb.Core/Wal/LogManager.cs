using System.Buffers.Binary;
using UbaDb.Common;

namespace UbaDb.Wal;

/// <summary>
/// Administra el archivo de log (wal.log), que sólo crece por el final (append-only).
///
/// Formato del archivo:
///   [baseLsn: 8 bytes] [registro] [registro] ...
/// Formato de cada registro:
///   [longitud: 4 bytes] [cuerpo] [checksum: 4 bytes]
///
/// El LSN de un registro es baseLsn + (posición en el archivo - 8). Cuando el log se trunca
/// (checkpoint), baseLsn avanza para que los LSN nunca se repitan: así los pageLSN que
/// quedaron en las páginas siguen siendo comparables con los registros nuevos.
///
/// El checksum permite detectar un registro escrito a medias por una caída del sistema:
/// al abrir, todo lo que esté después del último registro válido se descarta.
/// </summary>
public sealed class LogManager : IDisposable
{
    private const int HeaderSize = 8;

    private readonly string _path;
    private readonly object _sync = new();
    private FileStream _fs;
    private long _baseLsn;
    private long _endOffset;     // posición donde se escribirá el próximo registro
    private long _flushedUpTo;   // todos los registros con LSN menor ya están en disco

    public LogManager(string directory)
    {
        _path = Path.Combine(directory, "wal.log");
        if (!File.Exists(_path) || new FileInfo(_path).Length < HeaderSize)
            WriteEmptyLog(_path, baseLsn: 1);

        _fs = Open();
        var header = new byte[HeaderSize];
        _fs.ReadExactly(header);
        _baseLsn = BinaryPrimitives.ReadInt64LittleEndian(header);

        // Buscar el final válido del log y descartar una posible "cola" corrupta.
        long offset = HeaderSize;
        while (TryReadAt(offset, out _, out long next)) offset = next;
        _endOffset = offset;
        _fs.SetLength(_endOffset);
        _flushedUpTo = NextLsn;
    }

    private FileStream Open() => new(_path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);

    private static void WriteEmptyLog(string path, long baseLsn)
    {
        var header = new byte[HeaderSize];
        BinaryPrimitives.WriteInt64LittleEndian(header, baseLsn);
        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write);
        fs.Write(header);
        fs.Flush(flushToDisk: true);
    }

    /// <summary>LSN que recibirá el próximo registro.</summary>
    public long NextLsn
    {
        get { lock (_sync) return _baseLsn + (_endOffset - HeaderSize); }
    }

    /// <summary>Agrega un registro al final del log y devuelve su LSN. No fuerza la escritura a disco.</summary>
    public long Append(LogRecord record)
    {
        lock (_sync)
        {
            record.Lsn = _baseLsn + (_endOffset - HeaderSize);
            var body = record.Serialize();
            var frame = new byte[4 + body.Length + 4];
            BinaryPrimitives.WriteInt32LittleEndian(frame, body.Length);
            body.CopyTo(frame, 4);
            BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(4 + body.Length), Checksum(body));

            _fs.Seek(_endOffset, SeekOrigin.Begin);
            _fs.Write(frame);
            _endOffset += frame.Length;
            return record.Lsn;
        }
    }

    /// <summary>Garantiza que todos los registros con LSN &lt;= <paramref name="upToLsn"/> estén en disco.</summary>
    public void Flush(long upToLsn = long.MaxValue)
    {
        lock (_sync)
        {
            if (upToLsn < _flushedUpTo) return;
            _fs.Flush(flushToDisk: true);
            _flushedUpTo = _baseLsn + (_endOffset - HeaderSize);
        }
    }

    /// <summary>Lee el registro con el LSN indicado.</summary>
    public LogRecord Read(long lsn)
    {
        lock (_sync)
        {
            long offset = lsn - _baseLsn + HeaderSize;
            if (offset < HeaderSize || !TryReadAt(offset, out var record, out _))
                throw new DbException($"No existe un registro de log con LSN {lsn}");
            return record!;
        }
    }

    /// <summary>Devuelve todos los registros del log, en orden.</summary>
    public List<LogRecord> ReadAll()
    {
        lock (_sync)
        {
            var result = new List<LogRecord>();
            long offset = HeaderSize;
            while (offset < _endOffset && TryReadAt(offset, out var record, out long next))
            {
                result.Add(record!);
                offset = next;
            }
            return result;
        }
    }

    private bool TryReadAt(long offset, out LogRecord? record, out long nextOffset)
    {
        record = null;
        nextOffset = offset;
        long length = _fs.Length;
        if (offset + 4 > length) return false;

        var lenBuf = new byte[4];
        _fs.Seek(offset, SeekOrigin.Begin);
        _fs.ReadExactly(lenBuf);
        int bodyLen = BinaryPrimitives.ReadInt32LittleEndian(lenBuf);
        if (bodyLen <= 0 || offset + 4 + bodyLen + 4 > length) return false;

        var body = new byte[bodyLen];
        _fs.ReadExactly(body);
        var sumBuf = new byte[4];
        _fs.ReadExactly(sumBuf);
        if (BinaryPrimitives.ReadUInt32LittleEndian(sumBuf) != Checksum(body)) return false;

        record = LogRecord.Deserialize(body, _baseLsn + (offset - HeaderSize));
        nextOffset = offset + 4 + bodyLen + 4;
        return true;
    }

    private static uint Checksum(byte[] data)
    {
        uint sum = 17;
        foreach (byte b in data) sum = sum * 31 + b;
        return sum;
    }

    /// <summary>
    /// Vacía el log. Sólo es correcto hacerlo cuando todas las páginas sucias ya están en
    /// disco y no hay transacciones activas (es decir, cuando ya no hace falta nada del log).
    /// </summary>
    public void Truncate()
    {
        lock (_sync)
        {
            long newBase = _baseLsn + (_endOffset - HeaderSize);
            _fs.Dispose();
            string tmp = _path + ".tmp";
            WriteEmptyLog(tmp, newBase);
            File.Move(tmp, _path, overwrite: true); // reemplazo atómico
            _fs = Open();
            _baseLsn = newBase;
            _endOffset = HeaderSize;
            _flushedUpTo = newBase;
        }
    }

    public void Dispose()
    {
        lock (_sync) _fs.Dispose();
    }
}
