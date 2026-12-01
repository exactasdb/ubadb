using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using UbaDb.Common;
using UbaDb.Sql;

namespace UbaDb.Execution;

/// <summary>
/// "Compila" una expresión del AST a un delegado que la evalúa sobre una fila.
/// Las referencias a columnas se resuelven una sola vez (contra el esquema de entrada)
/// y no en cada fila.
///
/// Implementa la lógica de tres valores de SQL: cualquier operación con NULL da NULL,
/// salvo AND/OR, que siguen las tablas de verdad de SQL (FALSE AND NULL = FALSE, etc.).
/// </summary>
public static class ExprCompiler
{
    public static Func<object?[], object?> Compile(Expr expr, Schema schema)
    {
        switch (expr)
        {
            case Literal lit:
                return _ => lit.Value;

            case ColumnRef col:
            {
                int index = schema.Resolve(col.Table, col.Name);
                return row => row[index];
            }

            case BoundColumn bound:
                return row => row[bound.Index];

            case Unary unary:
            {
                var operand = Compile(unary.Operand, schema);
                if (unary.Op == "NOT")
                    return row => AsBool(operand(row), "NOT") is { } b ? !b : null;
                return row => operand(row) switch
                {
                    null => null,
                    long l => (object)(-l),
                    double d => (object)(-d),
                    var v => throw new DbException($"No se puede negar un valor de tipo {Values.TypeName(v)}")
                };
            }

            case Binary binary:
                return CompileBinary(binary, schema);

            case IsNull isNull:
            {
                var operand = Compile(isNull.Operand, schema);
                bool negated = isNull.Negated;
                return row => (operand(row) is null) != negated;
            }

            case InList inList:
            {
                var operand = Compile(inList.Operand, schema);
                var items = inList.Items.Select(i => Compile(i, schema)).ToArray();
                bool negated = inList.Negated;
                return row =>
                {
                    var value = operand(row);
                    if (value is null) return null;
                    bool sawNull = false;
                    foreach (var item in items)
                    {
                        var candidate = item(row);
                        if (candidate is null) sawNull = true;
                        else if (Values.AreComparable(value, candidate) && Values.Compare(value, candidate) == 0)
                            return !negated;
                    }
                    return sawNull ? null : negated;
                };
            }

            case FuncCall call:
                return CompileFunction(call, schema);

            default:
                throw new DbException($"Expresión no soportada: {expr}");
        }
    }

    /// <summary>Compila una condición: la fila pasa sólo si la expresión da TRUE (ni FALSE ni NULL).</summary>
    public static Func<object?[], bool> CompilePredicate(Expr expr, Schema schema)
    {
        var eval = Compile(expr, schema);
        return row => AsBool(eval(row), "la condición") == true;
    }

    /// <summary>Evalúa una expresión constante (sin columnas).</summary>
    public static object? EvaluateConstant(Expr expr) => Compile(expr, Schema.Empty)(Array.Empty<object?>());

    private static bool? AsBool(object? value, string context) => value switch
    {
        null => null,
        bool b => b,
        _ => throw new DbException($"Se esperaba un valor booleano en {context} y se obtuvo {Values.TypeName(value)}")
    };

    private static Func<object?[], object?> CompileBinary(Binary binary, Schema schema)
    {
        var left = Compile(binary.Left, schema);
        var right = Compile(binary.Right, schema);
        string op = binary.Op;

        switch (op)
        {
            case "AND":
                return row =>
                {
                    var l = AsBool(left(row), "AND");
                    if (l == false) return false; // cortocircuito
                    var r = AsBool(right(row), "AND");
                    if (r == false) return false;
                    return l is null || r is null ? null : true;
                };

            case "OR":
                return row =>
                {
                    var l = AsBool(left(row), "OR");
                    if (l == true) return true;
                    var r = AsBool(right(row), "OR");
                    if (r == true) return true;
                    return l is null || r is null ? null : false;
                };

            case "=" or "<>" or "<" or "<=" or ">" or ">=":
                return row =>
                {
                    object? l = left(row), r = right(row);
                    if (l is null || r is null) return null;
                    int c = Values.Compare(l, r);
                    return op switch
                    {
                        "=" => c == 0,
                        "<>" => c != 0,
                        "<" => c < 0,
                        "<=" => c <= 0,
                        ">" => c > 0,
                        _ => c >= 0
                    };
                };

            case "LIKE":
                return row =>
                {
                    object? l = left(row), r = right(row);
                    if (l is null || r is null) return null;
                    if (l is not string text || r is not string pattern)
                        throw new DbException("LIKE sólo se puede aplicar a valores de tipo TEXT");
                    return LikeRegex(pattern).IsMatch(text);
                };

            default:
                return row => Arithmetic(op, left(row), right(row));
        }
    }

    private static object? Arithmetic(string op, object? l, object? r)
    {
        if (l is null || r is null) return null;
        if (op == "+" && l is string ls && r is string rs) return ls + rs;

        if (l is long a && r is long b)
        {
            if (op is "/" or "%" && b == 0) throw new DbException("División por cero");
            return op switch
            {
                "+" => a + b,
                "-" => a - b,
                "*" => a * b,
                "/" => a / b,
                "%" => a % b,
                _ => throw new DbException($"Operador desconocido: {op}")
            };
        }

        if (!Values.IsNumeric(l) || !Values.IsNumeric(r))
            throw new DbException(
                $"El operador {op} no se puede aplicar a {Values.TypeName(l)} y {Values.TypeName(r)}");

        double x = Values.ToDouble(l), y = Values.ToDouble(r);
        if (op is "/" or "%" && y == 0) throw new DbException("División por cero");
        return op switch
        {
            "+" => x + y,
            "-" => x - y,
            "*" => x * y,
            "/" => x / y,
            "%" => x % y,
            _ => throw new DbException($"Operador desconocido: {op}")
        };
    }

    private static readonly ConcurrentDictionary<string, Regex> LikeCache = new();

    /// <summary>Traduce un patrón LIKE (% = cualquier secuencia, _ = un carácter) a una expresión regular.</summary>
    private static Regex LikeRegex(string pattern) => LikeCache.GetOrAdd(pattern, p =>
    {
        string regex = "^" + Regex.Escape(p).Replace("%", ".*").Replace("_", ".") + "$";
        return new Regex(regex, RegexOptions.Singleline | RegexOptions.IgnoreCase);
    });

    private static Func<object?[], object?> CompileFunction(FuncCall call, Schema schema)
    {
        if (call.IsAggregate)
            throw new DbException($"La función de agregación {call} no está permitida en este contexto");

        var args = call.Args.Select(a => Compile(a, schema)).ToArray();

        void Arity(int n)
        {
            if (args.Length != n) throw new DbException($"{call.Name} espera {n} argumento(s)");
        }

        switch (call.Name)
        {
            case "UPPER":
                Arity(1);
                return row => args[0](row) is { } v ? Text(v, call.Name).ToUpperInvariant() : null;
            case "LOWER":
                Arity(1);
                return row => args[0](row) is { } v ? Text(v, call.Name).ToLowerInvariant() : null;
            case "LENGTH":
                Arity(1);
                return row => args[0](row) is { } v ? (long)Text(v, call.Name).Length : null;
            case "ABS":
                Arity(1);
                return row => args[0](row) switch
                {
                    null => null,
                    long l => (object)Math.Abs(l),
                    double d => (object)Math.Abs(d),
                    var v => throw new DbException($"ABS no se puede aplicar a {Values.TypeName(v)}")
                };
            case "COALESCE":
                return row =>
                {
                    foreach (var arg in args)
                        if (arg(row) is { } v) return v;
                    return null;
                };
            default:
                throw new DbException($"Función desconocida: {call.Name}");
        }
    }

    private static string Text(object value, string function) =>
        value as string ?? throw new DbException($"{function} espera un argumento de tipo TEXT");
}
