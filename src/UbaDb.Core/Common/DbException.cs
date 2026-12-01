namespace UbaDb.Common;

/// <summary>Error genérico del motor. Todos los errores "esperables" derivan de esta clase.</summary>
public class DbException : Exception
{
    public DbException(string message) : base(message) { }
}

/// <summary>Error de sintaxis al analizar una sentencia SQL.</summary>
public sealed class SqlSyntaxException : DbException
{
    public SqlSyntaxException(string message) : base(message) { }
}

/// <summary>Violación de una restricción de integridad (NOT NULL, UNIQUE, PRIMARY KEY).</summary>
public sealed class ConstraintException : DbException
{
    public ConstraintException(string message) : base(message) { }
}

/// <summary>La transacción fue elegida como víctima para romper un deadlock.</summary>
public sealed class DeadlockException : DbException
{
    public DeadlockException(string message) : base(message) { }
}

/// <summary>Se agotó el tiempo de espera para obtener un lock.</summary>
public sealed class LockTimeoutException : DbException
{
    public LockTimeoutException(string message) : base(message) { }
}
