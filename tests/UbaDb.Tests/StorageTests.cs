using UbaDb.Buffer;
using UbaDb.Common;
using UbaDb.Index;
using UbaDb.Storage;

namespace UbaDb.Tests;

public class SlottedPageTests
{
    private static byte[] Bytes(int length, byte value) => Enumerable.Repeat(value, length).ToArray();

    [Fact]
    public void Una_pagina_en_blanco_es_una_pagina_vacia_valida()
    {
        var page = new Page(new PageId(1, 0));
        Assert.Equal(0, SlottedPage.SlotCount(page));
        Assert.Equal(Page.Size - SlottedPage.HeaderSize, SlottedPage.TotalFree(page));
    }

    [Fact]
    public void Insertar_leer_y_borrar()
    {
        var page = new Page(new PageId(1, 0));
        int a = SlottedPage.Insert(page, Bytes(10, 1));
        int b = SlottedPage.Insert(page, Bytes(20, 2));

        Assert.Equal(Bytes(10, 1), SlottedPage.Get(page, a));
        Assert.Equal(Bytes(20, 2), SlottedPage.Get(page, b));

        Assert.True(SlottedPage.Delete(page, a));
        Assert.Null(SlottedPage.Get(page, a));
        Assert.Equal(a, SlottedPage.Insert(page, Bytes(5, 3))); // el slot borrado se reutiliza
    }

    [Fact]
    public void Cuando_no_entra_devuelve_menos_uno()
    {
        var page = new Page(new PageId(1, 0));
        Assert.True(SlottedPage.Insert(page, Bytes(SlottedPage.MaxRecordSize, 7)) >= 0);
        Assert.Equal(-1, SlottedPage.Insert(page, Bytes(1, 7)));
    }

    [Fact]
    public void Compacta_para_reutilizar_el_espacio_de_registros_borrados()
    {
        var page = new Page(new PageId(1, 0));
        var slots = new List<int>();
        while (true)
        {
            int slot = SlottedPage.Insert(page, Bytes(100, (byte)slots.Count));
            if (slot < 0) break;
            slots.Add(slot);
        }

        // Se borran registros salteados: queda espacio libre pero fragmentado.
        SlottedPage.Delete(page, slots[0]);
        SlottedPage.Delete(page, slots[2]);
        SlottedPage.Delete(page, slots[4]);

        int big = SlottedPage.Insert(page, Bytes(250, 99));
        Assert.True(big >= 0);
        Assert.Equal(Bytes(250, 99), SlottedPage.Get(page, big));
        Assert.Equal(Bytes(100, 1), SlottedPage.Get(page, slots[1])); // los demás siguen intactos
        Assert.Equal(Bytes(100, 3), SlottedPage.Get(page, slots[3]));
    }

    [Fact]
    public void Update_conserva_el_slot_al_achicar_y_al_agrandar()
    {
        var page = new Page(new PageId(1, 0));
        int slot = SlottedPage.Insert(page, Bytes(50, 1));
        SlottedPage.Insert(page, Bytes(50, 2));

        Assert.True(SlottedPage.Update(page, slot, Bytes(10, 3)));
        Assert.Equal(Bytes(10, 3), SlottedPage.Get(page, slot));
        Assert.True(SlottedPage.Update(page, slot, Bytes(500, 4)));
        Assert.Equal(Bytes(500, 4), SlottedPage.Get(page, slot));
        Assert.False(SlottedPage.Update(page, slot, Bytes(Page.Size, 5))); // no entra: no cambia nada
        Assert.Equal(Bytes(500, 4), SlottedPage.Get(page, slot));
    }
}

public class BufferPoolTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ubadb_buf_" + Guid.NewGuid().ToString("N"));
    private readonly DiskManager _disk;

    public BufferPoolTests()
    {
        _disk = new DiskManager(_dir);
        _disk.CreateFile(1);
        for (int i = 0; i < 10; i++) _disk.AllocatePage(1);
    }

    public void Dispose()
    {
        _disk.Dispose();
        Directory.Delete(_dir, recursive: true);
    }

    private void Touch(BufferPool pool, int pageNo) =>
        pool.UnpinPage(pool.FetchPage(new PageId(1, pageNo)), dirty: false);

    private List<int> PagesInMemory(BufferPool pool) =>
        pool.Snapshot().Select(f => f.Id.PageNo).OrderBy(p => p).ToList();

    [Fact]
    public void Lru_desaloja_la_pagina_usada_hace_mas_tiempo()
    {
        var pool = new BufferPool(_disk, 3, new LruStrategy());
        Touch(pool, 0); Touch(pool, 1); Touch(pool, 2);
        Touch(pool, 0);          // la 0 pasa a ser la más reciente
        Touch(pool, 3);          // hay que desalojar: le toca a la 1
        Assert.Equal(new[] { 0, 2, 3 }, PagesInMemory(pool));
        Assert.Equal(1, pool.Stats.Hits);
        Assert.Equal(4, pool.Stats.Misses);
    }

    [Fact]
    public void Fifo_desaloja_la_pagina_mas_antigua_aunque_se_haya_usado()
    {
        var pool = new BufferPool(_disk, 3, new FifoStrategy());
        Touch(pool, 0); Touch(pool, 1); Touch(pool, 2);
        Touch(pool, 0);
        Touch(pool, 3);          // FIFO ignora el uso reciente: se va la 0
        Assert.Equal(new[] { 1, 2, 3 }, PagesInMemory(pool));
    }

    [Fact]
    public void Clock_da_una_segunda_oportunidad()
    {
        var pool = new BufferPool(_disk, 3, new ClockStrategy());
        Touch(pool, 0); Touch(pool, 1); Touch(pool, 2);
        Touch(pool, 3);          // primera vuelta apaga todos los bits; se va la 0
        Touch(pool, 1);          // la 1 recupera su bit de referencia
        Touch(pool, 4);          // la aguja saltea la 1 y desaloja la 2
        Assert.Equal(new[] { 1, 3, 4 }, PagesInMemory(pool));
    }

    [Fact]
    public void Las_paginas_pinneadas_no_se_desalojan()
    {
        var pool = new BufferPool(_disk, 2, new LruStrategy());
        var p0 = pool.FetchPage(new PageId(1, 0));
        var p1 = pool.FetchPage(new PageId(1, 1));
        Assert.Throws<DbException>(() => pool.FetchPage(new PageId(1, 2)));

        pool.UnpinPage(p1, dirty: false);
        Touch(pool, 2);
        Assert.Equal(new[] { 0, 2 }, PagesInMemory(pool));
        pool.UnpinPage(p0, dirty: false);
    }

    [Fact]
    public void Las_paginas_sucias_se_escriben_al_ser_desalojadas()
    {
        var pool = new BufferPool(_disk, 1, new LruStrategy());
        var page = pool.FetchPage(new PageId(1, 0));
        SlottedPage.Insert(page, new byte[] { 1, 2, 3 });
        pool.UnpinPage(page, dirty: true);

        Touch(pool, 1); // desaloja la página 0, que debe bajar a disco

        var again = pool.FetchPage(new PageId(1, 0));
        Assert.Equal(new byte[] { 1, 2, 3 }, SlottedPage.Get(again, 0));
        pool.UnpinPage(again, dirty: false);
    }
}

public class BPlusTreeTests
{
    private static RecordId Rid(int n) => new(new PageId(1, n / 100), n % 100);

    [Fact]
    public void Inserta_y_encuentra_muchas_claves_en_orden_aleatorio()
    {
        var tree = new BPlusTree(order: 4);
        var keys = Enumerable.Range(0, 2000).OrderBy(_ => Guid.NewGuid()).ToList();
        foreach (int k in keys) tree.Insert((long)k, Rid(k));

        Assert.True(tree.Height > 3);
        Assert.Equal(2000, tree.EntryCount);
        foreach (int k in keys) Assert.Equal(Rid(k), Assert.Single(tree.Find((long)k)));
        Assert.Empty(tree.Find(5000L));
    }

    [Fact]
    public void El_recorrido_por_rango_devuelve_las_claves_ordenadas()
    {
        var tree = new BPlusTree(order: 4);
        foreach (int k in Enumerable.Range(0, 500).Reverse()) tree.Insert((long)k, Rid(k));

        Assert.Equal(Enumerable.Range(0, 500).Select(k => (object)(long)k),
            tree.Range(null, false, null, false).Select(e => e.Key));
        Assert.Equal(new object[] { 10L, 11L, 12L },
            tree.Range(10L, true, 13L, false).Select(e => e.Key));
        Assert.Equal(new object[] { 11L, 12L, 13L },
            tree.Range(10L, false, 13L, true).Select(e => e.Key));
    }

    [Fact]
    public void Admite_claves_duplicadas_y_borrado()
    {
        var tree = new BPlusTree(order: 4);
        for (int i = 0; i < 100; i++) tree.Insert("clave" + (i % 10), Rid(i));

        Assert.Equal(10, tree.Find("clave3").Count);
        Assert.True(tree.Remove("clave3", Rid(3)));
        Assert.False(tree.Remove("clave3", Rid(3)));
        Assert.Equal(9, tree.Find("clave3").Count);

        for (int i = 0; i < 100; i++) tree.Remove("clave" + (i % 10), Rid(i));
        Assert.Equal(0, tree.EntryCount);
        Assert.Empty(tree.Range(null, false, null, false));
    }
}
