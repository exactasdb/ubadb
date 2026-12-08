# UBADB — Documento de diseño

Última actualización: 8 de diciembre de 2026.

UBADB es un motor relacional educativo en C# (.NET 8) organizado en diez módulos, uno por cada tema de un curso de Bases de Datos, más un módulo `Engine` que los conecta. Este documento describe qué hace cada módulo, cómo se conectan y qué formatos usan en disco.

## Arquitectura general

El motor está en `src/UbaDb.Core`, con una carpeta por módulo: diez módulos, uno por cada tema de la materia, más `Engine`, que los conecta, y `Common`, con tipos compartidos. Los diez módulos se agrupan en tres capas: procesamiento de consultas, datos y transacciones, y almacenamiento y log.

![Arquitectura de UBADB: qué módulo depende de cuál](img/arquitectura.svg)

En el diagrama, una flecha de A hacia B indica que A depende de B: llama a sus métodos o usa sus tipos. La columna derecha es el camino de los datos: los operadores piden filas a `Table`, que las lee del heap file, que pide las páginas al buffer pool. La columna izquierda es el control transaccional. El log queda en el centro porque lo usan los tres: el heap file registra cada cambio, las transacciones escriben su `COMMIT` y la recuperación lo lee. El diagrama muestra las dependencias principales; la tabla de más abajo las enumera todas.

### Engine: el punto de entrada

`Engine` no es una capa más del motor: es la carpeta con las dos clases que se usan desde afuera. La consola y los tests hablan con ellas y no necesitan conocer cómo se arman los demás módulos.

- **`Database`** representa una base de datos abierta. Al abrirla crea todos los módulos y los conecta entre sí; por ejemplo, le indica al buffer pool qué método llamar para forzar el log. Después ejecuta la recuperación y reconstruye los índices. También administra el catálogo (crear y borrar tablas e índices) y el checkpoint.
- **`Session`** representa una conexión. Recibe el texto SQL y lo lleva por todo el camino: llama al `Parser`, le pasa el AST al `Planner`, optimiza el plan, arma los operadores y los ejecuta. Además abre, confirma o aborta la transacción de cada sentencia y toma los locks.

Los módulos de consultas no se llaman en cadena: el `Parser` no le pasa nada al `Planner`. Es `Session` quien llama primero a uno y después al otro con el resultado.

### Dependencias entre módulos

Un módulo depende de otro cuando llama a sus métodos o usa sus tipos. Usar un tipo no implica llamar a su código: `Planning` depende de `Sql` porque recibe el árbol sintáctico (`SelectStmt` y las expresiones `Expr`), que son clases definidas en `Sql`, pero nunca llama al `Parser`.

| Módulo | Depende de | Qué usa de cada uno |
| --- | --- | --- |
| `Sql` | Ninguno | Solo tipos de `Common` |
| `Planning` | `Sql`, `Catalog`, `Execution` | `Sql`: recibe el AST y lo convierte en un plan. `Catalog`: busca las tablas y qué columnas tienen índice. `Execution`: crea los operadores del plan físico y evalúa constantes con `ExprCompiler` |
| `Execution` | `Sql`, `Catalog`, `Index`, `Storage` | `Sql`: evalúa las expresiones `Expr`. `Catalog`: lee las filas a través de `Table`. `Index`: `IndexScan` recorre el árbol B+. `Storage`: el tipo `RecordId`, para informar el RID de cada fila |
| `Catalog` | `Storage`, `Index`, `Transactions`, `Wal` | `Storage`: guarda las filas en el `HeapFile`. `Index`: mantiene los árboles B+. `Transactions`: recibe la `Transaction` en cuyo nombre modifica. `Wal`: lee el `LogRecord` deshecho para corregir los índices en un `ROLLBACK` |
| `Index` | `Storage` | Solo el tipo `RecordId` |
| `Transactions` | `Wal`, `Recovery` | `Wal`: escribe `BEGIN` y `COMMIT` y fuerza el log. `Recovery`: le pide deshacer la transacción en un `ROLLBACK` |
| `Recovery` | `Wal`, `Buffer`, `Storage` | `Wal`: lee los registros y escribe los CLR. `Buffer`: trae las páginas que rehace o deshace. `Storage`: modifica los registros con `SlottedPage` y le pregunta al `DiskManager` si el archivo existe |
| `Wal` | `Storage` | Solo los tipos `RecordId` y `PageId`, que guarda en cada registro |
| `Storage` | `Buffer`, `Wal`, `Transactions` | Solo `HeapFile` depende de otros: pide páginas al `BufferPool`, escribe cada cambio con el `LogManager` y lo registra a nombre de la `Transaction`. `DiskManager`, `Page` y `SlottedPage` no dependen de ningún módulo |
| `Buffer` | `Storage` | Lee y escribe páginas con el `DiskManager` y las guarda como `Page` |
| `Engine` | Todos menos `Index` | `Database` crea y conecta los módulos; `Session` ejecuta las sentencias. Los índices los usa a través de `Catalog` |

Por carpeta aparecen dependencias en los dos sentidos: por ejemplo, `Storage` depende de `Buffer` y `Buffer` de `Storage`. Ocurre porque la carpeta `Storage` tiene clases de dos niveles: `DiskManager`, `Page` y `SlottedPage` están debajo del buffer pool, y `HeapFile` está encima. Si se miran las clases en lugar de las carpetas, no hay ciclos entre módulos.

Todos los módulos usan `Common`, que contiene los valores, los esquemas, la serialización de filas y las excepciones; por eso no aparece en la tabla. La consola (`src/UbaDb.Cli`) y los tests (`tests/UbaDb.Tests`) dependen de `Engine` y, para inspeccionar el estado interno, de algunas clases de los demás módulos.

## Camino de una consulta

`Session.ExecuteStatement` recibe cada sentencia y la ejecuta dentro de una transacción: la explícita abierta con `BEGIN` o, si no hay, una propia que confirma al terminar. Un `SELECT` recorre cinco etapas de preparación y recién después se ejecuta: ninguna de las cinco lee datos de las tablas.

```mermaid
flowchart TB
    In(["Texto SQL"]) --> Lexer["1. Lexer<br/>Separa el texto en tokens"]
    Lexer -- tokens --> Parser["2. Parser<br/>Descendente recursivo; valida la sintaxis"]
    Parser -- AST --> Planner["3. Planner<br/>Resuelve nombres y arma el plan canónico"]
    Planner -- plan lógico --> Optimizer["4. Optimizer<br/>Aplica las reglas: baja las selecciones"]
    Optimizer -- plan lógico optimizado --> Physical["5. PhysicalPlanner<br/>Elige IndexScan, HashJoin o NestedLoopJoin"]
    Physical -- árbol de operadores --> Exec["Ejecución de los operadores<br/>Session llama a Next() hasta agotar las filas"]
    Exec --> Out(["Filas del resultado"])

    Planner --> Resolve["Session.Resolve<br/>Busca cada tabla en el catálogo y toma<br/>un lock compartido (S) sobre ella"]
    Physical --> Cat["Catalog<br/>Informa qué columnas tienen índice<br/>para elegir el método de acceso"]
    Exec --> Data["Table, HeapFile y BufferPool<br/>Los scans piden filas a Table, que lee<br/>las páginas a través del buffer pool"]

    style Exec stroke-width:3px
```

*Un `SELECT` atraviesa cinco etapas antes de leer la primera página.*

Los locks se toman durante la planificación, no durante la ejecución: cuando los operadores empiezan a leer, la transacción ya tiene todas las tablas bloqueadas. El resultado se materializa completo en un `QueryResult` antes de devolverlo.

Las demás sentencias usan partes del mismo camino:

| Sentencia | Recorrido |
| --- | --- |
| `INSERT` | Toma un lock X sobre la tabla; los valores del AST se evalúan como expresiones constantes y se pasan a `Table.Insert` |
| `UPDATE`, `DELETE` | Toman un lock X y planifican un scan con filtro, con optimizador y plan físico, para obtener las filas y sus RID; después llaman a `Table.Update` o `Table.Delete` |
| `EXPLAIN SELECT` | Recorre las cinco etapas y devuelve los tres planes como texto, sin ejecutar |
| `CREATE`, `DROP` | Van a `Database`, que modifica el catálogo y los archivos; `DROP` y `CREATE INDEX` toman antes un lock X sobre la tabla |
| `BEGIN`, `COMMIT`, `ROLLBACK`, `CHECKPOINT` | Van a `TransactionManager` o a `Database.Checkpoint` |

## Almacenamiento (`Storage/`)

Cada tabla es un archivo `table_N.dat` formado por páginas de 4096 bytes, y cada fila se ubica dentro de su página mediante un directorio de slots. Un registro se identifica por su RID: archivo, número de página y número de slot.

| Clase | Responsabilidad |
| --- | --- |
| `DiskManager` | Lee y escribe páginas completas. Mantiene un `FileStream` por archivo, agrega páginas al final y cuenta lecturas y escrituras. No conoce el contenido de las páginas. |
| `Page` | Página en memoria: 4096 bytes de datos más `PinCount` e `IsDirty`. Los primeros 8 bytes guardan el pageLSN. |
| `SlottedPage` | Operaciones sobre el contenido de una página: insertar, leer, borrar, modificar y compactar registros de longitud variable. |
| `HeapFile` | Archivo de registros sin orden. Accede a las páginas a través del buffer pool y registra cada cambio en el log. |
| `RowSerializer` (en `Common/`) | Convierte una fila en bytes y viceversa. |

### Formato de página

El encabezado ocupa 12 bytes: pageLSN (8), cantidad de slots (2) y `freeEnd` (2), que marca dónde empiezan los registros. Cada slot ocupa 4 bytes con el offset y la longitud del registro; un offset 0 indica slot vacío.

```
   Encabezado: 12 bytes        Directorio de slots                       Registros
 ┌─────────┬───────────┬─────────┬────────┬────────┬────────┬───────────────┬────────────┬────────────┐
 │ pageLSN │ slotCount │ freeEnd │ slot 0 │ slot 1 │ slot 2 │ espacio libre │ registro 1 │ registro 0 │
 │ 8 bytes │  2 bytes  │ 2 bytes │ 4 bytes│ 4 bytes│ vacío  │   ──►   ◄──   │ (más nuevo)│ (primero)  │
 └─────────┴───────────┴─────────┴───┬────┴───┬────┴────────┴───────────────┴─────▲──────┴─────▲──────┘
 0                              12   │        └───────────────────────────────────┘            │    4096
                                     └─────────────────────────────────────────────────────────┘
                                                                         ▲
                                                                      freeEnd
```

*El directorio de slots crece hacia la derecha y los registros hacia la izquierda; los anchos no están a escala. Cada slot guarda el offset y la longitud de su registro, y un offset 0 marca el slot como vacío.*

- **Insertar** reutiliza el primer slot vacío o agrega uno nuevo. Si no hay espacio contiguo pero sí espacio total, primero compacta la página.
- **Borrar** solo marca el slot como vacío. El espacio se recupera en la próxima compactación.
- **Modificar** escribe en el mismo lugar si el nuevo contenido es más corto. Si es más largo, reubica el registro dentro de la página conservando el slot, de modo que el RID no cambia.
- **`InsertAt`** inserta en un slot determinado. Lo usan el REDO y el UNDO, que deben reconstruir el registro en su RID original.

Un registro no puede superar los 4080 bytes (una página menos el encabezado y un slot). Una página llena de ceros es una página vacía válida, lo que simplifica la recuperación cuando el archivo es más corto que lo que indica el log.

### Formato de registro

Una fila se guarda como un bitmap de nulos (un bit por columna) seguido de los valores no nulos en orden.

| Tipo SQL | En memoria | En disco |
| --- | --- | --- |
| `INT` | `long` | 8 bytes |
| `DOUBLE` | `double` | 8 bytes |
| `BOOL` | `bool` | 1 byte |
| `TEXT` | `string` | 4 bytes de longitud + UTF-8 |
| `NULL` | `null` | Solo el bit del bitmap |

### Heap file

`HeapFile.Insert` prueba en la última página del archivo y, si el registro no entra, crea una página nueva. `Update` devuelve `false` cuando el nuevo contenido no entra en la página; en ese caso `Table` borra el registro y lo inserta en otra página, con lo que cambia su RID. `Scan` recorre el archivo página por página y copia los registros vivos antes de soltar cada página.

Cada modificación sigue el mismo orden con la página bloqueada: aplicar el cambio, escribir el registro de log y guardar su LSN como pageLSN.

## Buffer manager (`Buffer/`)

`BufferPool` mantiene en memoria una cantidad fija de páginas (64 por defecto) y delega en una política intercambiable la elección de cuál desalojar. Ninguna página se lee ni se escribe sin pasar por él; el `HeapFile` solo le pregunta directamente al `DiskManager` cuántas páginas tiene el archivo.

El protocolo de uso es pin y unpin:

1. `FetchPage(id)` devuelve la página con su `PinCount` incrementado. Si ya estaba en memoria es un hit; si no, es un miss y se lee de disco.
2. Quien la pidió lee o modifica su contenido.
3. `UnpinPage(page, dirty)` decrementa el `PinCount` y, si hubo cambios, marca la página como sucia.

Cuando no quedan frames libres, el pool le pide una víctima a la política entre las páginas con `PinCount` 0. Si la víctima está sucia, se escribe a disco antes de reemplazarla. Si todas están pinneadas, la operación falla con un error.

### Políticas de reemplazo

Una política implementa `IReplacementStrategy`: recibe los eventos `OnLoad`, `OnAccess` y `OnRemove`, y responde a `PickVictim`.

| Política | Estructura | Desaloja |
| --- | --- | --- |
| `FifoStrategy` | Cola por orden de carga | La página cargada hace más tiempo, aunque se haya usado recién |
| `LruStrategy` | Lista por orden de uso | La página que hace más tiempo no se usa |
| `ClockStrategy` | Bit de referencia por frame y una aguja circular | La primera página con el bit apagado; a las demás les apaga el bit y sigue |

### Regla WAL y política de escritura

Antes de escribir una página sucia, el pool invoca `FlushLogUpTo(pageLSN)`, que fuerza el log a disco hasta ese LSN. Así ningún cambio llega al archivo de datos antes que su registro de log.

El pool puede desalojar páginas modificadas por transacciones sin confirmar (*steal*), y el `COMMIT` no obliga a escribir las páginas de datos (*no-force*). Por eso la recuperación necesita tanto UNDO como REDO.

`BufferStats` lleva hits, misses y desalojos; el comando `.buffer` de la consola los muestra junto con el contenido de cada frame.

## Log de escritura anticipada (`Wal/`)

`LogManager` administra `wal.log`, un archivo que solo crece por el final y que registra cada modificación antes de que llegue a los archivos de datos. Con él se pueden rehacer las transacciones confirmadas y deshacer las incompletas.

### Formato del archivo

El archivo empieza con 8 bytes que guardan `baseLsn`, seguidos de los registros. Cada registro se escribe como longitud (4 bytes), cuerpo y checksum (4 bytes).

- **LSN.** El LSN de un registro es `baseLsn` más su posición en el archivo, descontado el encabezado. Crece siempre y sirve también como dirección para leer un registro en forma directa.
- **Truncado.** Al truncar el log, `baseLsn` avanza hasta el próximo LSN. Los LSN nunca se repiten, así que los pageLSN que quedaron en las páginas siguen siendo comparables con los registros nuevos.
- **Cola corrupta.** Al abrir, todo lo que esté después del último registro con checksum válido se descarta. Cubre el caso de un registro escrito a medias por una caída.

### Tipos de registro

Todos los registros llevan su LSN, el identificador de la transacción y `PrevLsn`, que apunta al registro anterior de la misma transacción. Esa cadena hacia atrás es la que recorre el UNDO.

| Tipo | Contenido | Cuándo se escribe |
| --- | --- | --- |
| `BEGIN` | Ninguno | Junto con la primera modificación; una transacción de solo lectura no deja registros |
| `INSERT` | RID e imagen posterior | Al insertar un registro |
| `DELETE` | RID e imagen anterior | Al borrar un registro |
| `UPDATE` | RID, imagen anterior e imagen posterior | Al modificar un registro sin cambiar su RID |
| `CLR` | RID, operación compensatoria y `UndoNextLsn` | Por cada operación deshecha |
| `COMMIT` | Ninguno | Al confirmar una transacción que modificó datos; se fuerza el log a disco |
| `ABORT` | Ninguno | Cuando la transacción terminó de deshacerse |

El registro es físico a nivel de registro: guarda los bytes completos de la fila antes y después del cambio, no la sentencia SQL. Los índices no se registran en el log.

### Durabilidad

`Append` agrega el registro sin forzar la escritura. `Flush` hace el `fsync` y se invoca al confirmar una transacción, antes de que el buffer pool escriba una página sucia, al terminar un rollback o una recuperación, y en cada checkpoint. Una transacción es durable desde que su `COMMIT` está en disco, aunque sus páginas de datos sigan solo en memoria.

## Recuperación (`Recovery/`)

Al abrir la base, `RecoveryManager.Recover` lee el log y deja los datos como si solo hubieran corrido las transacciones confirmadas. Sigue una versión simplificada de ARIES en tres fases.

```mermaid
flowchart LR
    subgraph Antes["Registros escritos antes de la caída"]
        direction LR
        r1["T1<br/>BEGIN"] --> r2["T1<br/>UPDATE"] --> r3["T2<br/>BEGIN"] --> r4["T2<br/>INSERT"] --> r5["T1<br/>COMMIT"] --> r6["T2<br/>DELETE"]
    end
    subgraph Despues["Escritos por la recuperación"]
        direction LR
        r7["T2<br/>CLR"] --> r8["T2<br/>CLR"] --> r9["T2<br/>ABORT"]
    end
    r6 --> X{{"caída"}} --> r7
    r7 -. compensa .-> r6
    r8 -. compensa .-> r4

    style r3 stroke-width:3px
    style r4 stroke-width:3px
    style r6 stroke-width:3px
    style r7 stroke-width:3px
    style r8 stroke-width:3px
    style r9 stroke-width:3px
```

*Ejemplo: T1 confirma y T2 (borde grueso) queda a medias cuando el sistema se cae. El análisis y el redo recorren el log hacia adelante; el undo recorre hacia atrás la cadena de T2 y escribe un CLR por cada cambio que deshace.*

### Las tres fases

1. **Análisis.** Recorre el log completo y arma la lista de transacciones que no tienen `COMMIT` ni `ABORT`: las perdedoras, con el LSN de su último registro.
2. **Redo.** Reaplica en orden todos los registros que modifican páginas, incluidos los de las perdedoras y los CLR. Un registro se aplica solo si el pageLSN de su página es menor que su LSN; si no, el cambio ya había llegado a disco y se omite.
3. **Undo.** Deshace las perdedoras de a una, empezando por la de último registro más reciente: recorre la cadena de `PrevLsn` hacia atrás y deshace cada operación. Al terminar escribe `ABORT`.

ARIES completo deshace todas las perdedoras a la vez, en orden decreciente de LSN. UBADB las procesa de a una porque es más fácil de seguir, y el resultado es el mismo: dos transacciones activas nunca modificaron la misma tabla, porque cada una tenía un lock X sobre la suya.

Al final de la recuperación el motor escribe todas las páginas a disco, trunca el log y reconstruye los índices recorriendo cada tabla.

### Operaciones compensatorias

Cada operación deshecha se registra con un CLR, que guarda la operación inversa y `UndoNextLsn`, el próximo registro que falta deshacer.

| Registro original | Operación compensatoria |
| --- | --- |
| `INSERT` | Borra el registro de su slot |
| `DELETE` | Reinserta la imagen anterior en el mismo RID, con `InsertAt` |
| `UPDATE` | Restaura la imagen anterior en el mismo RID |

Los CLR hacen que la recuperación sea idempotente. Si el sistema vuelve a caerse durante el undo, el redo siguiente reaplica los CLR ya escritos y el undo salta con `UndoNextLsn` lo que ya estaba deshecho. Un CLR nunca se deshace.

### Casos especiales

- **Tabla eliminada.** Si el archivo de un registro ya no existe, el registro se omite.
- **Archivo más corto que el log.** Una página que no llegó a escribirse se lee como ceros, que es una página vacía válida, y el redo la reconstruye.
- **Rollback en funcionamiento normal.** `ROLLBACK` usa el mismo `UndoTransaction` que la fase de undo, con un aviso adicional a `Table` para corregir los índices.

## Transacciones y concurrencia (`Transactions/`)

El aislamiento se logra con bloqueo en dos fases estricto a nivel de tabla: los locks se piden a medida que se necesitan y se liberan todos juntos al terminar la transacción. El resultado es equivalente a una ejecución serial.

### Locks

`LockManager` otorga locks compartidos (S) y exclusivos (X) sobre recursos identificados por un string. El motor usa un recurso por tabla, con la forma `tabla:nombre`.

| Sentencia | Lock sobre la tabla |
| --- | --- |
| `SELECT` | S |
| `INSERT`, `UPDATE`, `DELETE` | X |
| `DROP TABLE`, `CREATE INDEX`, `DROP INDEX` | X |

Varios lectores pueden compartir una tabla; un escritor excluye a todos los demás. Una transacción que ya tiene S puede pedir X sobre la misma tabla y espera hasta ser la única con lock.

### Deadlocks

Cada vez que una transacción debe esperar, el `LockManager` actualiza el grafo de espera con las transacciones que la bloquean y busca un ciclo que vuelva a ella. Si lo hay, la transacción que cerró el ciclo recibe una `DeadlockException` y se aborta, lo que libera sus locks y deja avanzar a las demás. Como respaldo, una espera que supera los 10 segundos termina con `LockTimeoutException`.

### Ciclo de vida de una transacción

`TransactionManager` crea las transacciones y coordina su final con el log, la recuperación y los locks.

- **Inicio.** `BEGIN` abre una transacción explícita. Fuera de ella, cada sentencia corre en su propia transacción y se confirma sola.
- **Commit.** Si la transacción modificó datos, escribe `COMMIT` y fuerza el log a disco. Después libera los locks.
- **Rollback.** Pide a `RecoveryManager` que deshaga la cadena de log de la transacción. Por cada operación deshecha se corrigen también los índices de la tabla. Después libera los locks.
- **Error.** Cualquier error al ejecutar una sentencia aborta la transacción completa; no hay savepoints. Los errores de sintaxis son la excepción: el texto se analiza completo antes de ejecutar la primera sentencia, así que un error de sintaxis no ejecuta nada y no aborta la transacción en curso.

Las sentencias DDL no son transaccionales: se rechazan dentro de un `BEGIN` y sus cambios al catálogo se guardan de inmediato.

### Checkpoint

`Database.Checkpoint` escribe a disco todas las páginas sucias. Si además no hay transacciones activas, el log ya no hace falta y se trunca. Se ejecuta con la sentencia `CHECKPOINT` y al cerrar la base. Al abrirla, después de la recuperación, el motor hace lo mismo: escribe las páginas y trunca el log.

## Índices (`Index/`)

Cada índice es un árbol B+ sobre una sola columna que asocia cada clave con los RID de las filas que la contienen. Vive en memoria y se reconstruye recorriendo la tabla cada vez que se abre la base.

### Estructura

- **Nodos internos.** Solo guían la búsqueda: el hijo `i` contiene las claves menores que `Keys[i]`, y el hijo `i+1` las mayores o iguales.
- **Hojas.** Guardan cada clave con la lista de sus RID. Están enlazadas entre sí de izquierda a derecha, lo que permite recorrer un rango sin volver a subir por el árbol.
- **Orden.** Es la cantidad máxima de claves por nodo: 64 por defecto, configurable con `--order`.

### Operaciones

| Operación | Comportamiento |
| --- | --- |
| `Find` | Baja desde la raíz con búsqueda binaria en cada nodo y devuelve los RID de la clave |
| `Range` | Ubica la hoja del extremo inferior y avanza por las hojas enlazadas hasta superar el extremo superior |
| `Insert` | Inserta en la hoja; si la clave ya existe, agrega el RID a su lista, salvo que ya esté |
| `Remove` | Quita el RID de la hoja y elimina la clave si su lista queda vacía; no fusiona ni redistribuye nodos |

Cuando un nodo supera el orden, se divide en dos mitades. Al dividir una hoja, la primera clave de la mitad derecha se copia al padre. Al dividir un nodo interno, la clave del medio sube al padre y no queda en ninguna de las dos mitades. Si se divide la raíz, se crea una raíz nueva y el árbol gana un nivel.

### Uso desde el motor

- La clave primaria de una tabla se implementa con un índice único llamado `pk_tabla`.
- Los valores `NULL` no se indexan, por lo que un índice único admite varias filas con `NULL`.
- Las claves se comparan con `Values.Compare`, que trata `INT` y `DOUBLE` como un mismo dominio numérico.
- El acceso concurrente no necesita latches propios: lo protegen los locks de tabla.

El comando `.btree` dibuja el árbol nivel por nivel; con un orden bajo, como 4, se ven las divisiones después de pocas inserciones.

## Catálogo y tablas (`Catalog/`)

El catálogo describe las tablas, columnas e índices y se guarda en `catalog.json`, un archivo de texto que se puede leer a mano. La clase `Table` une esa definición con el heap file y los índices, y es el único punto por el que se modifican datos.

### `catalog.json`

| Elemento | Campos |
| --- | --- |
| Raíz | `NextTableId`, `Tables` |
| Tabla | `Id`, `Name`, `Columns`, `Indexes` |
| Columna | `Name`, `Type`, `NotNull`, `PrimaryKey` |
| Índice | `Name`, `Column`, `Unique` |

El `Id` de la tabla es también el número de su archivo de datos y nunca se reutiliza, de modo que un registro de log viejo no puede aplicarse a una tabla creada después. Al abrir la base, `NextTableId` se lleva como mínimo al mayor `table_N.dat` presente más uno, por si el catálogo quedó atrás de los archivos; y `DiskManager.CreateFile` falla si el archivo ya existe en lugar de vaciarlo.

El archivo se reemplaza en forma atómica: se escribe una copia temporal, se fuerza a disco con `fsync` y recién entonces se renombra. Sin ese `fsync`, una caída del sistema operativo podría dejar el renombre hecho y el contenido sin escribir.

Las sentencias DDL comprueban los nombres (de tabla y de índice) dentro del lock del catálogo de `Database`, en el mismo paso en que lo modifican. Así dos sesiones no pueden crear a la vez dos tablas o dos índices con el mismo nombre.

### Modificación de datos

`INSERT` y `UPDATE` siguen en `Table` los mismos pasos, en este orden; un `DELETE` solo hace los dos últimos:

1. **Validar la fila.** Convierte cada valor al tipo de su columna, rechaza un `NULL` en una columna `NOT NULL` o de clave primaria y rechaza una fila que serializada no entra en una página.
2. **Verificar unicidad.** Consulta cada índice único antes de tocar el heap file. En un `UPDATE` la verificación se hace una sola vez, sobre el estado final de toda la sentencia, como pide SQL: `UPDATE t SET id = id + 1` es válido aunque en un estado intermedio dos filas tengan la misma clave.
3. **Modificar el heap file.** La operación queda registrada en el log.
4. **Actualizar los índices.** Agrega o quita la entrada de la fila en cada árbol B+.

Un `UPDATE` intenta modificar la fila en su lugar. Si no entra en su página, la borra y la inserta en otra, y los índices pasan a apuntar al RID nuevo.

Como los índices no están en el log, `Table.UndoIndexChanges` los corrige durante un `ROLLBACK`: recibe el registro original que se acaba de deshacer y aplica el cambio inverso sobre cada índice. Para que eso sea correcto se mantiene una invariante: cada operación sobre el heap file va seguida de inmediato por su cambio en los índices, también en los dos pasos del `UPDATE` que mueve la fila. Por eso todas las validaciones ocurren antes de tocar el heap: si una sentencia falla, los índices tienen exactamente los cambios que el `ROLLBACK` va a deshacer. Como defensa adicional, `BPlusTree.Insert` no agrega un RID que ya está en la lista de su clave.

## Análisis de SQL (`Sql/`)

El texto SQL se convierte en un árbol de sintaxis abstracta (AST) en dos pasos: el `Lexer` lo separa en tokens y el `Parser` los organiza según la gramática.

- **Lexer.** Produce identificadores, identificadores entre comillas, números, strings y símbolos, y descarta espacios y comentarios `--`. No distingue palabras clave: salen como identificadores y el parser decide.
- **Parser.** Es descendente recursivo, con un método por regla de la gramática. Los mensajes de error indican qué se esperaba, qué se encontró y en qué posición.
- **AST.** Son records inmutables: una jerarquía `Statement` para las sentencias y otra `Expr` para las expresiones.

La precedencia de operadores, de menor a mayor, es: `OR`, `AND`, `NOT`, comparaciones (`=`, `<>`, `<`, `IS`, `IN`, `LIKE`, `BETWEEN`), suma y resta, multiplicación y división, y menos unario.

| Nodo de expresión | Representa |
| --- | --- |
| `Literal` | Una constante, incluido `NULL` |
| `ColumnRef` | Una columna, con o sin tabla |
| `BoundColumn` | La columna N de la entrada; la genera el planificador, no el parser |
| `Unary`, `Binary` | Operadores aritméticos, lógicos y de comparación |
| `IsNull`, `InList` | `IS [NOT] NULL` e `[NOT] IN (...)` |
| `FuncCall` | Funciones escalares y de agregación |

`BETWEEN` no tiene nodo propio: el parser lo reescribe como dos comparaciones unidas con `AND`. `ToString()` de cada expresión devuelve su forma canónica en texto, que se usa para mostrar planes, nombrar columnas y decidir si dos expresiones son la misma.

## Planificación y optimización (`Planning/`)

Un `SELECT` pasa por tres etapas antes de ejecutarse: el `Planner` arma un plan lógico canónico, el `Optimizer` lo transforma con reglas y el `PhysicalPlanner` elige el algoritmo de cada operador. La sentencia `EXPLAIN` muestra el resultado de las tres.

### Plan lógico

El `Planner` hace el análisis semántico: verifica que existan tablas y columnas, expande los `*`, califica cada columna con su tabla y resuelve los alias y posiciones del `ORDER BY`. El plan que produce tiene siempre la misma forma, de abajo hacia arriba:

1. `Scan` y `Join` de las tablas del `FROM`.
2. `Filter` con la condición del `WHERE`.
3. `Aggregate` con el `GROUP BY` y las funciones de agregación.
4. `Filter` con la condición del `HAVING`.
5. `Sort` con el `ORDER BY`.
6. `Project` con la lista del `SELECT`.
7. `Distinct` y `Limit`.

Por encima de un `Aggregate` solo existen las columnas de agrupamiento y los agregados. El planificador reescribe las expresiones superiores como `BoundColumn` y rechaza cualquier columna que no esté en el `GROUP BY` ni dentro de un agregado.

### Optimización

El `Optimizer` aplica en orden una lista de reglas que implementan `IOptimizerRule`. Hoy hay una sola, `PredicatePushdownRule`, que separa las condiciones unidas con `AND` y baja cada una lo más cerca posible de las hojas:

- Una condición que usa columnas de una sola tabla baja hasta quedar sobre el `Scan` de esa tabla.
- Una condición que relaciona las dos ramas de un `Join` pasa a ser la condición del join. Así un producto cartesiano con `WHERE` se convierte en un join.
- Las condiciones no atraviesan `Aggregate`, `Sort` ni `Project`.

### Plan físico

| Plan lógico | Operador elegido | Criterio |
| --- | --- | --- |
| `Filter` sobre `Scan` | `IndexScan` más un `Filter` residual | Hay una condición "columna operador constante" sobre una columna indexada; se prefiere una igualdad y, si no hay, un rango |
| `Filter` sobre `Scan` | `Filter` sobre `SeqScan` | Ninguna condición puede usar un índice |
| `Join` | `HashJoin` | La condición tiene al menos una igualdad entre ambos lados; el resto queda como condición residual |
| `Join` | `NestedLoopJoin` | No hay igualdades, o es un producto cartesiano |

Las decisiones son heurísticas: no hay estadísticas ni estimación de costos, y los joins se ejecutan en el orden en que se escribieron.

### Ejemplo

Para la consulta `SELECT a.nombre, n.nota FROM alumnos a, notas n WHERE a.padron = n.padron AND a.padron = 102`, `EXPLAIN` muestra cómo el producto cartesiano se convierte en un hash join y el filtro sobre `padron` en una búsqueda por índice:

```
== Plan lógico (sin optimizar) ==
Project (a.nombre, n.nota)
  -> Filter ((a.padron = n.padron AND a.padron = 102))
    -> Join (producto cartesiano)
      -> Scan alumnos AS a
      -> Scan notas AS n

== Plan lógico optimizado ==
Project (a.nombre, n.nota)
  -> Join (a.padron = n.padron)
    -> Filter (a.padron = 102)
      -> Scan alumnos AS a
    -> Scan notas AS n

== Plan físico ==
Project (a.nombre, n.nota)
  -> HashJoin (a.padron = n.padron)
    -> IndexScan alumnos usando pk_alumnos (padron = 102)
    -> SeqScan notas AS n
```

## Ejecución (`Execution/`)

Un plan físico es un árbol de operadores que siguen el modelo de iteradores: cada uno produce filas de a una y se las pide a sus hijos de la misma forma. Ejecutar la consulta es llamar a `Next()` sobre la raíz hasta que devuelva `null`.

Todo operador hereda de `Operator` e implementa `Open()`, `Next()` y `Close()`, además de exponer el esquema de las filas que produce.

| Operador | Algoritmo | Usa memoria para |
| --- | --- | --- |
| `SeqScan` | Recorre el heap file página por página | Una página de registros |
| `IndexScan` | Recorre un rango del árbol B+ y trae cada fila por su RID | Nada |
| `Filter` | Deja pasar las filas cuya condición da `TRUE` | Nada |
| `Project` | Evalúa las expresiones de la lista del `SELECT` | Nada |
| `NestedLoopJoin` | Por cada fila izquierda recorre todas las derechas | Toda la entrada derecha |
| `HashJoin` | Arma una tabla de hash con la entrada derecha y la consulta con cada fila izquierda | Toda la entrada derecha |
| `HashAggregate` | Mantiene un acumulador por grupo en una tabla de hash | Un estado por grupo |
| `Sort` | Ordena en memoria y en forma estable; `NULL` cuenta como el menor valor | Toda la entrada |
| `Distinct` | Descarta las filas ya vistas con un conjunto de hash | Las filas distintas |
| `Limit` | Saltea `OFFSET` filas y corta al llegar a `LIMIT` | Nada |
| `SingleRow` | Produce una fila sin columnas, para un `SELECT` sin `FROM` | Nada |

### Expresiones

`ExprCompiler` convierte cada expresión del AST en un delegado que la evalúa sobre una fila. Las columnas se resuelven una sola vez contra el esquema de entrada, no en cada fila.

La evaluación sigue la lógica de tres valores de SQL: una operación con `NULL` da `NULL`, salvo `AND` y `OR`, que siguen sus tablas de verdad. Un `Filter` solo deja pasar las filas cuya condición da `TRUE`, y en un `HashJoin` una clave `NULL` no une con nada.

### Sentencias que modifican datos

`UPDATE` y `DELETE` planifican un scan con filtro sobre la tabla, igual que un `SELECT`, y leen el RID de cada fila con `CurrentRid`. Primero reúnen todas las filas afectadas y recién después las modifican. Si lo hicieran al mismo tiempo, el scan podría volver a encontrar una fila que él mismo acaba de mover, lo que se conoce como el problema de Halloween.

## Limitaciones y puntos de extensión

Las simplificaciones del diseño son deliberadas: mantienen cada módulo corto y dejan espacio para que los estudiantes programen la versión completa.
| Área | Simplificación actual | Dónde se extiende |
| --- | --- | --- |
| Buffer | Tres políticas de reemplazo | Una clase nueva que implemente `IReplacementStrategy`, registrada en `ReplacementStrategies.Create` |
| Almacenamiento | La inserción solo prueba en la última página; una fila no puede superar una página | `HeapFile.Insert` y `SlottedPage` |
| Índices | En memoria, de una columna, sin fusión de nodos al borrar | `BPlusTree` y `Table.BuildIndex` |
| Concurrencia | Locks por tabla; se aborta a quien cierra el ciclo | `Session.Resolve` para la granularidad y `LockManager` para la elección de víctima |
| Recuperación | El log solo se trunca sin transacciones activas; el análisis lee el log completo | `Database.Checkpoint` y `RecoveryManager.Recover` |
| Transacciones | Sin savepoints; DDL fuera de transacción | `TransactionManager` y `RecoveryManager.UndoTransaction` |
| Optimización | Una regla; sin estadísticas, costos ni reordenamiento de joins | Una clase nueva que implemente `IOptimizerRule`, agregada a `Optimizer.Rules` |
| Plan físico | Hash join o nested loop, elegidos por forma de la condición | `PhysicalPlanner.BuildJoin` y `BuildFilter` |
| Ejecución | `Sort`, `HashJoin` y `HashAggregate` trabajan en memoria | Un operador nuevo que herede de `Operator` |
| SQL | Sin subconsultas, outer joins, claves foráneas ni claves compuestas | `Parser`, `Ast` y `Planner` |


