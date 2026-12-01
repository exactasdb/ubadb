using System.Buffers.Binary;

namespace UbaDb.Storage;

/// <summary>Identifica una página en disco: archivo (uno por tabla) + número de página.</summary>
public readonly record struct PageId(int FileId, int PageNo)
{
    public override string ToString() => $"{FileId}:{PageNo}";
}

/// <summary>Identifica un registro (RID): página + número de slot dentro de la página.</summary>
public readonly record struct RecordId(PageId Page, int Slot)
{
    public override string ToString() => $"({Page}:{Slot})";
}

/// <summary>
/// Página en memoria: un bloque de <see cref="Size"/> bytes más los metadatos que
/// necesita el Buffer Manager (pin count y dirty bit).
///
/// Los primeros 8 bytes de toda página guardan el pageLSN: el LSN del último registro
/// de log que la modificó. Es la pieza clave del protocolo WAL y de la recuperación.
/// </summary>
public sealed class Page
{
    public const int Size = 4096;

    public PageId Id { get; }
    public byte[] Data { get; } = new byte[Size];

    /// <summary>Cantidad de usuarios que tienen la página "tomada". Si es > 0 no se puede desalojar.</summary>
    public int PinCount { get; set; }

    /// <summary>true si la página fue modificada y todavía no se escribió a disco.</summary>
    public bool IsDirty { get; set; }

    public Page(PageId id) => Id = id;

    public long Lsn
    {
        get => BinaryPrimitives.ReadInt64LittleEndian(Data);
        set => BinaryPrimitives.WriteInt64LittleEndian(Data, value);
    }
}
