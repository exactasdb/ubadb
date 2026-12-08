using UbaDb.Common;

namespace UbaDb.Storage;

/// <summary>
/// Capa más baja del motor: lee y escribe páginas completas en archivos.
/// Cada tabla vive en su propio archivo (table_N.dat), que es una secuencia de páginas
/// de <see cref="Page.Size"/> bytes. No sabe nada sobre el contenido de las páginas.
/// </summary>
public sealed class DiskManager : IDisposable
{
    private readonly string _directory;
    private readonly Dictionary<int, FileStream> _files = new();
    private readonly object _sync = new();

    public long PageReads { get; private set; }
    public long PageWrites { get; private set; }

    public DiskManager(string directory)
    {
        _directory = directory;
        Directory.CreateDirectory(directory);
    }

    private string PathFor(int fileId) => Path.Combine(_directory, $"table_{fileId}.dat");

    private FileStream Stream(int fileId)
    {
        if (_files.TryGetValue(fileId, out var fs)) return fs;
        var path = PathFor(fileId);
        if (!File.Exists(path)) throw new DbException($"No existe el archivo de datos {path}");
        fs = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
        _files[fileId] = fs;
        return fs;
    }

    public bool FileExists(int fileId)
    {
        lock (_sync) return _files.ContainsKey(fileId) || File.Exists(PathFor(fileId));
    }

    /// <summary>
    /// Crea el archivo de una tabla nueva. Falla si ya existe, en lugar de vaciarlo: un archivo
    /// existente puede tener datos confirmados que el catálogo todavía no registra.
    /// </summary>
    public void CreateFile(int fileId)
    {
        lock (_sync)
        {
            var path = PathFor(fileId);
            if (File.Exists(path)) throw new DbException($"Ya existe el archivo de datos {path}");
            _files[fileId] = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read);
        }
    }

    /// <summary>Mayor número de archivo de tabla presente en el directorio (0 si no hay ninguno).</summary>
    public int MaxFileId()
    {
        lock (_sync)
        {
            int max = 0;
            foreach (var path in Directory.EnumerateFiles(_directory, "table_*.dat"))
            {
                var name = Path.GetFileNameWithoutExtension(path);
                if (int.TryParse(name.AsSpan("table_".Length), out int id) && id > max) max = id;
            }
            return max;
        }
    }

    public void DeleteFile(int fileId)
    {
        lock (_sync)
        {
            if (_files.Remove(fileId, out var fs)) fs.Dispose();
            File.Delete(PathFor(fileId));
        }
    }

    public int GetPageCount(int fileId)
    {
        lock (_sync) return (int)(Stream(fileId).Length / Page.Size);
    }

    /// <summary>Lee una página. Si está más allá del fin del archivo devuelve una página en blanco.</summary>
    public void ReadPage(PageId id, byte[] buffer)
    {
        lock (_sync)
        {
            var fs = Stream(id.FileId);
            Array.Clear(buffer);
            long offset = (long)id.PageNo * Page.Size;
            if (offset < fs.Length)
            {
                fs.Seek(offset, SeekOrigin.Begin);
                fs.ReadAtLeast(buffer.AsSpan(0, Page.Size), Page.Size, throwOnEndOfStream: false);
            }
            PageReads++;
        }
    }

    public void WritePage(PageId id, byte[] buffer)
    {
        lock (_sync)
        {
            var fs = Stream(id.FileId);
            fs.Seek((long)id.PageNo * Page.Size, SeekOrigin.Begin);
            fs.Write(buffer, 0, Page.Size);
            fs.Flush();
            PageWrites++;
        }
    }

    /// <summary>Agrega una página en blanco al final del archivo y devuelve su número.</summary>
    public int AllocatePage(int fileId)
    {
        lock (_sync)
        {
            var fs = Stream(fileId);
            int pageNo = (int)(fs.Length / Page.Size);
            fs.SetLength((long)(pageNo + 1) * Page.Size);
            return pageNo;
        }
    }

    /// <summary>Fuerza a que el sistema operativo baje todo a disco (fsync).</summary>
    public void Sync()
    {
        lock (_sync)
        {
            foreach (var fs in _files.Values) fs.Flush(flushToDisk: true);
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            foreach (var fs in _files.Values) fs.Dispose();
            _files.Clear();
        }
    }
}
