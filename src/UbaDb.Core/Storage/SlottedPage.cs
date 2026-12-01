using System.Buffers.Binary;

namespace UbaDb.Storage;

/// <summary>
/// Organización de página "slotted page" para registros de longitud variable.
///
///   0        8          10        12                                         4096
///   +--------+----------+---------+--------+--------+-----+ ... +------+------+
///   | pageLSN| slotCount| freeEnd | slot 0 | slot 1 | ... | libre| reg 1| reg 0|
///   +--------+----------+---------+--------+--------+-----+ ... +------+------+
///
/// El directorio de slots crece hacia la derecha y los registros hacia la izquierda.
/// Cada slot ocupa 4 bytes: (offset, longitud). Un offset 0 indica slot vacío.
/// Borrar un registro sólo marca el slot como vacío; el espacio se recupera al compactar.
/// Una página llena de ceros es una página vacía válida (freeEnd = 0 se lee como "fin de página").
/// </summary>
public static class SlottedPage
{
    public const int HeaderSize = 12;
    public const int SlotSize = 4;

    /// <summary>Tamaño máximo de un registro (debe entrar en una página junto con su slot).</summary>
    public const int MaxRecordSize = Page.Size - HeaderSize - SlotSize;

    public static int SlotCount(Page p) => BinaryPrimitives.ReadUInt16LittleEndian(p.Data.AsSpan(8));

    private static void SetSlotCount(Page p, int n) =>
        BinaryPrimitives.WriteUInt16LittleEndian(p.Data.AsSpan(8), (ushort)n);

    private static int FreeEnd(Page p)
    {
        int v = BinaryPrimitives.ReadUInt16LittleEndian(p.Data.AsSpan(10));
        return v == 0 ? Page.Size : v;
    }

    private static void SetFreeEnd(Page p, int v) =>
        BinaryPrimitives.WriteUInt16LittleEndian(p.Data.AsSpan(10), (ushort)v);

    private static (int Offset, int Length) GetSlot(Page p, int slot)
    {
        var span = p.Data.AsSpan(HeaderSize + slot * SlotSize);
        return (BinaryPrimitives.ReadUInt16LittleEndian(span), BinaryPrimitives.ReadUInt16LittleEndian(span[2..]));
    }

    private static void SetSlot(Page p, int slot, int offset, int length)
    {
        var span = p.Data.AsSpan(HeaderSize + slot * SlotSize);
        BinaryPrimitives.WriteUInt16LittleEndian(span, (ushort)offset);
        BinaryPrimitives.WriteUInt16LittleEndian(span[2..], (ushort)length);
    }

    public static bool IsLive(Page p, int slot) => slot >= 0 && slot < SlotCount(p) && GetSlot(p, slot).Offset != 0;

    /// <summary>Espacio contiguo disponible entre el directorio de slots y los registros.</summary>
    public static int ContiguousFree(Page p) => FreeEnd(p) - HeaderSize - SlotCount(p) * SlotSize;

    /// <summary>Espacio total disponible si se compactara la página.</summary>
    public static int TotalFree(Page p)
    {
        int count = SlotCount(p);
        int used = 0;
        for (int i = 0; i < count; i++) used += GetSlot(p, i).Length;
        return Page.Size - HeaderSize - count * SlotSize - used;
    }

    /// <summary>Inserta un registro en el primer slot libre. Devuelve el slot o -1 si no entra.</summary>
    public static int Insert(Page p, ReadOnlySpan<byte> data)
    {
        int count = SlotCount(p);
        int slot = count;
        for (int i = 0; i < count; i++)
        {
            if (GetSlot(p, i).Offset == 0) { slot = i; break; }
        }
        return InsertAt(p, slot, data) ? slot : -1;
    }

    /// <summary>
    /// Inserta un registro en un slot específico (lo usan el REDO y el UNDO de la recuperación,
    /// que deben reconstruir el registro exactamente en el mismo RID). Devuelve false si no entra.
    /// </summary>
    public static bool InsertAt(Page p, int slot, ReadOnlySpan<byte> data)
    {
        int count = SlotCount(p);
        if (slot < count && GetSlot(p, slot).Offset != 0)
            throw new InvalidOperationException($"El slot {slot} de la página {p.Id} ya está ocupado");

        int newCount = Math.Max(count, slot + 1);
        int needed = data.Length + (newCount - count) * SlotSize;
        if (TotalFree(p) < needed) return false;
        if (ContiguousFree(p) < needed) Compact(p);

        for (int i = count; i < newCount; i++) SetSlot(p, i, 0, 0);
        SetSlotCount(p, newCount);

        int offset = FreeEnd(p) - data.Length;
        data.CopyTo(p.Data.AsSpan(offset));
        SetFreeEnd(p, offset);
        SetSlot(p, slot, offset, data.Length);
        return true;
    }

    public static byte[]? Get(Page p, int slot)
    {
        if (!IsLive(p, slot)) return null;
        var (offset, length) = GetSlot(p, slot);
        return p.Data.AsSpan(offset, length).ToArray();
    }

    public static bool Delete(Page p, int slot)
    {
        if (!IsLive(p, slot)) return false;
        SetSlot(p, slot, 0, 0);
        return true;
    }

    /// <summary>
    /// Reemplaza el contenido de un registro manteniendo su RID. Devuelve false si el nuevo
    /// contenido no entra en la página (en ese caso la página no se modifica).
    /// </summary>
    public static bool Update(Page p, int slot, ReadOnlySpan<byte> data)
    {
        if (!IsLive(p, slot))
            throw new InvalidOperationException($"El slot {slot} de la página {p.Id} está vacío");

        var (offset, length) = GetSlot(p, slot);
        if (data.Length <= length)
        {
            data.CopyTo(p.Data.AsSpan(offset));
            SetSlot(p, slot, offset, data.Length);
            return true;
        }

        if (TotalFree(p) + length < data.Length) return false;
        SetSlot(p, slot, 0, 0);
        if (ContiguousFree(p) < data.Length) Compact(p);
        int newOffset = FreeEnd(p) - data.Length;
        data.CopyTo(p.Data.AsSpan(newOffset));
        SetFreeEnd(p, newOffset);
        SetSlot(p, slot, newOffset, data.Length);
        return true;
    }

    /// <summary>Devuelve una copia de todos los registros vivos de la página.</summary>
    public static List<(int Slot, byte[] Data)> Records(Page p)
    {
        var result = new List<(int, byte[])>();
        int count = SlotCount(p);
        for (int i = 0; i < count; i++)
        {
            var (offset, length) = GetSlot(p, i);
            if (offset != 0) result.Add((i, p.Data.AsSpan(offset, length).ToArray()));
        }
        return result;
    }

    /// <summary>Reacomoda los registros vivos al final de la página para eliminar los huecos.</summary>
    public static void Compact(Page p)
    {
        var live = Records(p);
        int end = Page.Size;
        foreach (var (slot, data) in live)
        {
            end -= data.Length;
            data.CopyTo(p.Data.AsSpan(end));
            SetSlot(p, slot, end, data.Length);
        }
        SetFreeEnd(p, end);
    }
}
