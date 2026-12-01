-- Base de datos de ejemplo. Desde la consola:  .read ejemplos/universidad.sql

CREATE TABLE IF NOT EXISTS carreras (
    id      INT PRIMARY KEY,
    nombre  VARCHAR(60) NOT NULL
);

CREATE TABLE IF NOT EXISTS alumnos (
    padron      INT PRIMARY KEY,
    nombre      VARCHAR(60) NOT NULL,
    carrera_id  INT,
    promedio    DOUBLE,
    activo      BOOL
);

CREATE TABLE IF NOT EXISTS materias (
    codigo   INT PRIMARY KEY,
    nombre   VARCHAR(60) NOT NULL,
    creditos INT
);

CREATE TABLE IF NOT EXISTS notas (
    padron  INT NOT NULL,
    codigo  INT NOT NULL,
    nota    INT
);

INSERT INTO carreras VALUES
    (1, 'Ciencias de la Computación'),
    (2, 'Ingeniería en Informática'),
    (3, 'Ciencias de Datos');

INSERT INTO alumnos VALUES
    (100, 'Ana Torres',     1, 8.5, TRUE),
    (101, 'Bruno Díaz',     1, 6.2, TRUE),
    (102, 'Carla Méndez',   2, 9.1, TRUE),
    (103, 'Diego Ruiz',     2, 7.0, FALSE),
    (104, 'Elena Suárez',   3, 8.8, TRUE),
    (105, 'Federico López', NULL, NULL, TRUE);

INSERT INTO materias VALUES
    (7515, 'Bases de Datos', 6),
    (7541, 'Algoritmos y Estructuras de Datos', 8),
    (7508, 'Sistemas Operativos', 6);

INSERT INTO notas VALUES
    (100, 7515, 9), (100, 7541, 8),
    (101, 7515, 6), (101, 7508, 4),
    (102, 7515, 10), (102, 7541, 9), (102, 7508, 8),
    (103, 7541, 7),
    (104, 7515, 8);

CREATE INDEX idx_notas_padron ON notas (padron);

-- Algunas consultas para probar:
--   SELECT a.nombre, c.nombre AS carrera FROM alumnos a JOIN carreras c ON a.carrera_id = c.id;
--   SELECT m.nombre, COUNT(*) AS inscriptos, AVG(n.nota) AS promedio
--     FROM notas n JOIN materias m ON n.codigo = m.codigo GROUP BY m.nombre ORDER BY promedio DESC;
--   EXPLAIN SELECT a.nombre, n.nota FROM alumnos a, notas n WHERE a.padron = n.padron AND a.padron = 102;
