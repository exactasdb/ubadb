# UBADB

Motor de gestión de bases de datos relacionales **educativo**, escrito en C#, pensado para que
estudiantes de un curso de Bases de Datos puedan leer cómo funciona cada módulo de un DBMS,
experimentar con él y programarle mejoras.

No busca competir con un motor real: busca que cada idea de la teoría (páginas, buffer manager,
WAL, ARIES, 2PL, árboles B+, álgebra relacional, optimización) tenga un archivo corto y legible
donde se la pueda ver funcionando.

## Requisitos y uso

Hace falta el SDK de .NET 8 o superior.

```bash
dotnet build
```

```bash
dotnet test
```

```bash
dotnet run --project src/UbaDb.Cli -- datos
```

El argumento es el directorio de la base de datos (se crea si no existe). Opciones:
`--buffer N` (frames del buffer pool), `--policy lru|fifo|clock` (política de reemplazo) y
`--order N` (claves por nodo de los árboles B+; con valores chicos se ven mejor las divisiones).

Dentro de la consola:

```
ubadb> .read ejemplos/universidad.sql
ubadb> SELECT a.nombre, c.nombre AS carrera
   ...> FROM alumnos a JOIN carreras c ON a.carrera_id = c.id;
ubadb> EXPLAIN SELECT * FROM alumnos WHERE padron = 102;
ubadb> .help
```

### Comandos para mirar el motor por dentro

| Comando | Qué muestra |
|---|---|
| `EXPLAIN SELECT ...` | Plan lógico, plan optimizado y plan físico de una consulta |
| `.buffer` | Frames del buffer pool, pins, páginas sucias, hits/misses y desalojos |
| `.pages <tabla>` | Registros, espacio libre y pageLSN de cada página |
| `.btree <índice>` | El árbol B+ nivel por nivel |
| `.log` | Los registros del WAL con sus LSN y encadenamientos |
| `.locks` | Los locks otorgados en este momento |
| `.crash` | Simula una caída: sale **sin** escribir las páginas sucias |
| `.schema`, `.tables` | Catálogo |

Una demostración típica de recuperación: abrir una transacción con `BEGIN`, modificar datos,
mirar `.log`, ejecutar `.crash` y volver a abrir la base. Al arrancar se informa qué
transacciones se rehicieron y cuáles se deshicieron.

## SQL soportado

- **DDL**: `CREATE TABLE` (tipos `INT`, `DOUBLE`, `TEXT`/`VARCHAR`, `BOOL`; `PRIMARY KEY`, `NOT NULL`),
  `DROP TABLE`, `CREATE [UNIQUE] INDEX`, `DROP INDEX`.
- **DML**: `INSERT ... VALUES` (varias filas), `UPDATE ... SET ... WHERE`, `DELETE ... WHERE`.
- **Consultas**: `SELECT [DISTINCT]`, `JOIN ... ON` y producto cartesiano, `WHERE`, `GROUP BY`,
  `HAVING`, `ORDER BY`, `LIMIT/OFFSET`; `COUNT`, `SUM`, `AVG`, `MIN`, `MAX` (con `DISTINCT`);
  `AND/OR/NOT`, `IS NULL`, `IN`, `BETWEEN`, `LIKE`, aritmética; `UPPER`, `LOWER`, `LENGTH`, `ABS`, `COALESCE`.
- **Transacciones**: `BEGIN`, `COMMIT`, `ROLLBACK`, `CHECKPOINT`. Fuera de un `BEGIN` cada sentencia es su propia transacción.

## Arquitectura

```
                    texto SQL
                        |
        Sql/        Lexer -> Parser -> AST
                        |
        Planning/   Planner -> plan lógico -> Optimizer (reglas) -> PhysicalPlanner
                        |
        Execution/  árbol de operadores (modelo de iteradores: Open / Next / Close)
                        |
        Catalog/    Table = heap file + índices + restricciones
                    /               \
        Index/  BPlusTree        Storage/  HeapFile -> SlottedPage
                                              |
        Transactions/  LockManager         Buffer/  BufferPool + política de reemplazo
                       TransactionManager     |              |
        Recovery/      RecoveryManager <--  Wal/ LogManager  Storage/ DiskManager
```

Todo el motor está en `src/UbaDb.Core`, una carpeta por módulo:

| Carpeta | Contenido | Tema de la materia |
|---|---|---|
| `Storage/` | `DiskManager`, `Page`, `SlottedPage`, `HeapFile` | Almacenamiento físico, registros de longitud variable |
| `Buffer/` | `BufferPool`, `IReplacementStrategy` (FIFO, LRU, Clock) | Buffer management |
| `Wal/` | `LogRecord`, `LogManager` | Write-Ahead Logging |
| `Recovery/` | `RecoveryManager` (análisis, redo, undo, CLRs) | Recuperación ante fallas (ARIES simplificado) |
| `Transactions/` | `LockManager`, `TransactionManager`, `Transaction` | Control de concurrencia (2PL estricto, deadlocks) |
| `Index/` | `BPlusTree` | Índices |
| `Catalog/` | `CatalogData`, `Table` | Diccionario de datos, restricciones de integridad |
| `Sql/` | `Lexer`, `Parser`, `Ast` | Análisis del lenguaje |
| `Planning/` | `Planner`, `Optimizer`, `PhysicalPlanner` | Álgebra relacional y optimización de consultas |
| `Execution/` | Operadores (`SeqScan`, `IndexScan`, `Filter`, `HashJoin`, ...) y `ExprCompiler` | Procesamiento de consultas |
| `Engine/` | `Database`, `Session` | Une todos los módulos |

Un buen orden de lectura es de abajo hacia arriba: `Storage` → `Buffer` → `Wal` → `Recovery` →
`Transactions` → `Index` → `Catalog`, y después `Sql` → `Planning` → `Execution` → `Engine`.

El diseño de cada módulo, con diagramas de la arquitectura, del camino de una consulta, del
formato de página y de la recuperación, está en [docs/DISENO.md](docs/DISENO.md).

### Archivos de una base de datos

- `catalog.json`: el catálogo, en JSON para poder leerlo a mano.
- `table_N.dat`: el heap file de cada tabla (páginas de 4096 bytes).
- `wal.log`: el log.

## Decisiones de diseño y limitaciones

Estas simplificaciones son deliberadas: mantienen cada módulo corto y fácil de leer.

- **Locks a nivel tabla.** El `LockManager` es genérico, pero el motor sólo pide locks por tabla.
- **Índices en memoria.** Los árboles B+ se reconstruyen al abrir la base; no se guardan en páginas ni se registran en el log.
- **Borrado perezoso en el B+.** No hay fusión ni redistribución de nodos.
- **Optimizador heurístico.** Baja selecciones, elige índices y hash join por reglas; no hay estadísticas ni costos, y los joins se ejecutan en el orden en que se escribieron.
- **Operadores en memoria.** `Sort`, `HashJoin` y `HashAggregate` no vuelcan a disco.
- **DDL no transaccional.** `CREATE`/`DROP` no se pueden usar dentro de un `BEGIN`.
- **Sin savepoints.** Un error dentro de una transacción explícita la aborta completa.
- **Checkpoint simple.** Sólo trunca el log cuando no hay transacciones activas.
- **Sin** subconsultas, outer joins, vistas, claves foráneas ni claves compuestas.

## Licencia

MIT. Ver [LICENSE](LICENSE).
