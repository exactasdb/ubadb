using System.Text;

namespace UbaDb.Common;

/// <summary>
/// Convierte filas a bytes y viceversa.
///
/// Formato de un registro:
///   [bitmap de nulos: ceil(n/8) bytes] [valor 0] [valor 1] ...
/// Los valores NULL no ocupan espacio. INT y DOUBLE ocupan 8 bytes, BOOL 1 byte y
/// TEXT se guarda como [longitud: 4 bytes][bytes UTF-8].
/// </summary>
public static class RowSerializer
{
    public static byte[] Serialize(object?[] row, IReadOnlyList<DbType> types)
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms, Encoding.UTF8);

        var bitmap = new byte[(types.Count + 7) / 8];
        for (int i = 0; i < types.Count; i++)
            if (row[i] is null) bitmap[i / 8] |= (byte)(1 << (i % 8));
        w.Write(bitmap);

        for (int i = 0; i < types.Count; i++)
        {
            var v = row[i];
            if (v is null) continue;
            switch (types[i])
            {
                case DbType.Int: w.Write((long)v); break;
                case DbType.Double: w.Write((double)v); break;
                case DbType.Bool: w.Write((bool)v); break;
                case DbType.Text:
                    var bytes = Encoding.UTF8.GetBytes((string)v);
                    w.Write(bytes.Length);
                    w.Write(bytes);
                    break;
            }
        }
        w.Flush();
        return ms.ToArray();
    }

    public static object?[] Deserialize(byte[] data, IReadOnlyList<DbType> types)
    {
        using var ms = new MemoryStream(data);
        using var r = new BinaryReader(ms, Encoding.UTF8);

        var bitmap = r.ReadBytes((types.Count + 7) / 8);
        var row = new object?[types.Count];
        for (int i = 0; i < types.Count; i++)
        {
            if ((bitmap[i / 8] & (1 << (i % 8))) != 0) continue; // NULL
            row[i] = types[i] switch
            {
                DbType.Int => r.ReadInt64(),
                DbType.Double => r.ReadDouble(),
                DbType.Bool => r.ReadBoolean(),
                DbType.Text => Encoding.UTF8.GetString(r.ReadBytes(r.ReadInt32())),
                _ => throw new DbException("Tipo desconocido")
            };
        }
        return row;
    }
}
