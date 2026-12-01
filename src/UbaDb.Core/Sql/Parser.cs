using UbaDb.Common;

namespace UbaDb.Sql;

/// <summary>
/// Analizador sintáctico descendente recursivo: hay (aproximadamente) un método por cada
/// regla de la gramática. Convierte la lista de tokens en un AST.
///
/// Precedencia de operadores, de menor a mayor:
///   OR, AND, NOT, comparaciones (= &lt;&gt; &lt; IS IN LIKE BETWEEN), + -, * / %, - unario
/// </summary>
public sealed class Parser
{
    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
    {
        "SELECT", "FROM", "WHERE", "GROUP", "BY", "HAVING", "ORDER", "LIMIT", "OFFSET", "JOIN", "INNER",
        "LEFT", "RIGHT", "CROSS", "ON", "AND", "OR", "NOT", "AS", "IN", "IS", "NULL", "LIKE", "BETWEEN",
        "VALUES", "SET", "INTO", "DISTINCT", "ASC", "DESC", "TRUE", "FALSE", "INSERT", "UPDATE", "DELETE",
        "CREATE", "DROP", "TABLE", "INDEX", "UNIQUE", "PRIMARY", "KEY"
    };

    private readonly List<Token> _tokens;
    private int _pos;

    private Parser(string sql) => _tokens = new Lexer(sql).Tokenize();

    /// <summary>Analiza una o más sentencias separadas por punto y coma.</summary>
    public static List<Statement> ParseScript(string sql)
    {
        var parser = new Parser(sql);
        var statements = new List<Statement>();
        while (true)
        {
            while (parser.AcceptSymbol(";")) { }
            if (parser.Peek().Type == TokenType.End) break;
            statements.Add(parser.ParseStatement());
            if (parser.Peek().Type != TokenType.End && !parser.IsSymbol(";"))
                throw parser.Error("Se esperaba ';' o el fin de la sentencia");
        }
        return statements;
    }

    // ---------- Manejo de tokens ----------

    private Token Peek(int ahead = 0) => _tokens[Math.Min(_pos + ahead, _tokens.Count - 1)];
    private Token Next() => _tokens[Math.Min(_pos++, _tokens.Count - 1)];

    private SqlSyntaxException Error(string message)
    {
        var t = Peek();
        string found = t.Type == TokenType.End ? "el fin de la sentencia" : $"'{t.Text}'";
        return new SqlSyntaxException($"{message}, pero se encontró {found} (posición {t.Position})");
    }

    private bool IsKeyword(string keyword, int ahead = 0)
    {
        var t = Peek(ahead);
        return t.Type == TokenType.Identifier && t.Text.Equals(keyword, StringComparison.OrdinalIgnoreCase);
    }

    private bool AcceptKeyword(string keyword)
    {
        if (!IsKeyword(keyword)) return false;
        _pos++;
        return true;
    }

    private void ExpectKeyword(string keyword)
    {
        if (!AcceptKeyword(keyword)) throw Error($"Se esperaba {keyword}");
    }

    private bool IsSymbol(string symbol, int ahead = 0)
    {
        var t = Peek(ahead);
        return t.Type == TokenType.Symbol && t.Text == symbol;
    }

    private bool AcceptSymbol(string symbol)
    {
        if (!IsSymbol(symbol)) return false;
        _pos++;
        return true;
    }

    private void ExpectSymbol(string symbol)
    {
        if (!AcceptSymbol(symbol)) throw Error($"Se esperaba '{symbol}'");
    }

    private bool IsName(int ahead = 0)
    {
        var t = Peek(ahead);
        return t.Type == TokenType.QuotedIdentifier ||
               (t.Type == TokenType.Identifier && !Reserved.Contains(t.Text));
    }

    private string Name(string what)
    {
        if (!IsName()) throw Error($"Se esperaba {what}");
        return Next().Text;
    }

    // ---------- Sentencias ----------

    private Statement ParseStatement()
    {
        if (IsKeyword("SELECT")) return ParseSelect();
        if (AcceptKeyword("INSERT")) return ParseInsert();
        if (AcceptKeyword("UPDATE")) return ParseUpdate();
        if (AcceptKeyword("DELETE")) return ParseDelete();
        if (AcceptKeyword("CREATE")) return ParseCreate();
        if (AcceptKeyword("DROP")) return ParseDrop();
        if (AcceptKeyword("EXPLAIN")) return new ExplainStmt(ParseStatement());
        if (AcceptKeyword("BEGIN")) { AcceptKeyword("TRANSACTION"); return new BeginStmt(); }
        if (AcceptKeyword("START")) { ExpectKeyword("TRANSACTION"); return new BeginStmt(); }
        if (AcceptKeyword("COMMIT")) return new CommitStmt();
        if (AcceptKeyword("ROLLBACK")) return new RollbackStmt();
        if (AcceptKeyword("CHECKPOINT")) return new CheckpointStmt();
        throw Error("Se esperaba una sentencia SQL (SELECT, INSERT, UPDATE, DELETE, CREATE, DROP, BEGIN, ...)");
    }

    private Statement ParseCreate()
    {
        if (AcceptKeyword("TABLE"))
        {
            bool ifNotExists = false;
            if (AcceptKeyword("IF")) { ExpectKeyword("NOT"); ExpectKeyword("EXISTS"); ifNotExists = true; }
            string name = Name("el nombre de la tabla");
            ExpectSymbol("(");
            var columns = new List<ColumnSpec>();
            do
            {
                if (AcceptKeyword("PRIMARY"))
                {
                    // Restricción a nivel tabla: PRIMARY KEY (col)
                    ExpectKeyword("KEY");
                    ExpectSymbol("(");
                    string pk = Name("el nombre de la columna");
                    ExpectSymbol(")");
                    int i = columns.FindIndex(c => c.Name.Equals(pk, StringComparison.OrdinalIgnoreCase));
                    if (i < 0) throw new SqlSyntaxException($"PRIMARY KEY hace referencia a una columna inexistente: '{pk}'");
                    columns[i] = columns[i] with { PrimaryKey = true };
                    continue;
                }

                string colName = Name("el nombre de la columna");
                var type = ParseType();
                bool notNull = false, primaryKey = false;
                while (true)
                {
                    if (AcceptKeyword("NOT")) { ExpectKeyword("NULL"); notNull = true; }
                    else if (AcceptKeyword("NULL")) { }
                    else if (AcceptKeyword("PRIMARY")) { ExpectKeyword("KEY"); primaryKey = true; }
                    else break;
                }
                columns.Add(new ColumnSpec(colName, type, notNull, primaryKey));
            } while (AcceptSymbol(","));
            ExpectSymbol(")");
            return new CreateTableStmt(name, columns, ifNotExists);
        }

        bool unique = AcceptKeyword("UNIQUE");
        if (AcceptKeyword("INDEX"))
        {
            string name = Name("el nombre del índice");
            ExpectKeyword("ON");
            string table = Name("el nombre de la tabla");
            ExpectSymbol("(");
            string column = Name("el nombre de la columna");
            ExpectSymbol(")");
            return new CreateIndexStmt(name, table, column, unique);
        }
        throw Error("Se esperaba TABLE o INDEX");
    }

    private DbType ParseType()
    {
        if (Peek().Type != TokenType.Identifier) throw Error("Se esperaba un tipo de dato");
        string name = Next().Text.ToUpperInvariant();
        if (AcceptSymbol("(")) // se acepta y se ignora la longitud: VARCHAR(50), DECIMAL(10, 2)
        {
            while (!IsSymbol(")") && Peek().Type != TokenType.End) _pos++;
            ExpectSymbol(")");
        }
        return name switch
        {
            "INT" or "INTEGER" or "BIGINT" or "SMALLINT" => DbType.Int,
            "DOUBLE" or "FLOAT" or "REAL" or "DECIMAL" or "NUMERIC" => DbType.Double,
            "TEXT" or "VARCHAR" or "CHAR" or "STRING" => DbType.Text,
            "BOOL" or "BOOLEAN" => DbType.Bool,
            _ => throw new SqlSyntaxException($"Tipo de dato desconocido: {name}")
        };
    }

    private Statement ParseDrop()
    {
        if (AcceptKeyword("TABLE"))
        {
            bool ifExists = false;
            if (AcceptKeyword("IF")) { ExpectKeyword("EXISTS"); ifExists = true; }
            return new DropTableStmt(Name("el nombre de la tabla"), ifExists);
        }
        if (AcceptKeyword("INDEX")) return new DropIndexStmt(Name("el nombre del índice"));
        throw Error("Se esperaba TABLE o INDEX");
    }

    private Statement ParseInsert()
    {
        ExpectKeyword("INTO");
        string table = Name("el nombre de la tabla");
        List<string>? columns = null;
        if (AcceptSymbol("("))
        {
            columns = new List<string>();
            do columns.Add(Name("el nombre de la columna")); while (AcceptSymbol(","));
            ExpectSymbol(")");
        }
        ExpectKeyword("VALUES");
        var rows = new List<IReadOnlyList<Expr>>();
        do
        {
            ExpectSymbol("(");
            var row = new List<Expr>();
            do row.Add(ParseExpr()); while (AcceptSymbol(","));
            ExpectSymbol(")");
            rows.Add(row);
        } while (AcceptSymbol(","));
        return new InsertStmt(table, columns, rows);
    }

    private Statement ParseUpdate()
    {
        string table = Name("el nombre de la tabla");
        ExpectKeyword("SET");
        var sets = new List<(string, Expr)>();
        do
        {
            string column = Name("el nombre de la columna");
            ExpectSymbol("=");
            sets.Add((column, ParseExpr()));
        } while (AcceptSymbol(","));
        Expr? where = AcceptKeyword("WHERE") ? ParseExpr() : null;
        return new UpdateStmt(table, sets, where);
    }

    private Statement ParseDelete()
    {
        ExpectKeyword("FROM");
        string table = Name("el nombre de la tabla");
        Expr? where = AcceptKeyword("WHERE") ? ParseExpr() : null;
        return new DeleteStmt(table, where);
    }

    private SelectStmt ParseSelect()
    {
        ExpectKeyword("SELECT");
        bool distinct = AcceptKeyword("DISTINCT");

        var items = new List<SelectItem>();
        do
        {
            if (AcceptSymbol("*"))
            {
                items.Add(new SelectItem(null, null));
            }
            else if (IsName() && IsSymbol(".", 1) && IsSymbol("*", 2))
            {
                string table = Next().Text;
                _pos += 2;
                items.Add(new SelectItem(null, null, table));
            }
            else
            {
                var expr = ParseExpr();
                string? alias = null;
                if (AcceptKeyword("AS")) alias = Name("un alias");
                else if (IsName()) alias = Next().Text;
                items.Add(new SelectItem(expr, alias));
            }
        } while (AcceptSymbol(","));

        TableRef? from = AcceptKeyword("FROM") ? ParseTableRef() : null;
        Expr? where = AcceptKeyword("WHERE") ? ParseExpr() : null;

        var groupBy = new List<Expr>();
        if (AcceptKeyword("GROUP"))
        {
            ExpectKeyword("BY");
            do groupBy.Add(ParseExpr()); while (AcceptSymbol(","));
        }
        Expr? having = AcceptKeyword("HAVING") ? ParseExpr() : null;

        var orderBy = new List<OrderItem>();
        if (AcceptKeyword("ORDER"))
        {
            ExpectKeyword("BY");
            do
            {
                var expr = ParseExpr();
                bool desc = AcceptKeyword("DESC");
                if (!desc) AcceptKeyword("ASC");
                orderBy.Add(new OrderItem(expr, desc));
            } while (AcceptSymbol(","));
        }

        long? limit = null, offset = null;
        if (AcceptKeyword("LIMIT")) limit = ParseNonNegativeInteger();
        if (AcceptKeyword("OFFSET")) offset = ParseNonNegativeInteger();

        return new SelectStmt(distinct, items, from, where, groupBy, having, orderBy, limit, offset);
    }

    private long ParseNonNegativeInteger()
    {
        if (Peek() is { Type: TokenType.Number, Value: long value })
        {
            _pos++;
            return value;
        }
        throw Error("Se esperaba un número entero");
    }

    private TableRef ParseTableRef()
    {
        var left = ParseBaseTable();
        while (true)
        {
            if (AcceptSymbol(","))
            {
                left = new JoinRef(left, ParseBaseTable(), null);
            }
            else if (AcceptKeyword("CROSS"))
            {
                ExpectKeyword("JOIN");
                left = new JoinRef(left, ParseBaseTable(), null);
            }
            else if (IsKeyword("LEFT") || IsKeyword("RIGHT"))
            {
                throw new SqlSyntaxException(
                    "Los OUTER JOIN (LEFT/RIGHT) todavía no están implementados");
            }
            else if (IsKeyword("INNER") || IsKeyword("JOIN"))
            {
                AcceptKeyword("INNER");
                ExpectKeyword("JOIN");
                var right = ParseBaseTable();
                ExpectKeyword("ON");
                left = new JoinRef(left, right, ParseExpr());
            }
            else return left;
        }
    }

    private TableRef ParseBaseTable()
    {
        string name = Name("el nombre de una tabla");
        string alias = name;
        if (AcceptKeyword("AS")) alias = Name("un alias");
        else if (IsName()) alias = Next().Text;
        return new BaseTableRef(name, alias);
    }

    // ---------- Expresiones ----------

    private Expr ParseExpr() => ParseOr();

    private Expr ParseOr()
    {
        var left = ParseAnd();
        while (AcceptKeyword("OR")) left = new Binary("OR", left, ParseAnd());
        return left;
    }

    private Expr ParseAnd()
    {
        var left = ParseNot();
        while (AcceptKeyword("AND")) left = new Binary("AND", left, ParseNot());
        return left;
    }

    private Expr ParseNot()
    {
        if (AcceptKeyword("NOT")) return new Unary("NOT", ParseNot());
        return ParseComparison();
    }

    private Expr ParseComparison()
    {
        var left = ParseAdditive();

        foreach (var op in new[] { "=", "<>", "<=", ">=", "<", ">" })
        {
            if (AcceptSymbol(op)) return new Binary(op, left, ParseAdditive());
        }

        if (AcceptKeyword("IS"))
        {
            bool negated = AcceptKeyword("NOT");
            ExpectKeyword("NULL");
            return new IsNull(left, negated);
        }

        bool not = false;
        if (IsKeyword("NOT") && (IsKeyword("IN", 1) || IsKeyword("LIKE", 1) || IsKeyword("BETWEEN", 1)))
        {
            _pos++;
            not = true;
        }

        if (AcceptKeyword("IN"))
        {
            ExpectSymbol("(");
            var items = new List<Expr>();
            do items.Add(ParseExpr()); while (AcceptSymbol(","));
            ExpectSymbol(")");
            return new InList(left, items, not);
        }
        if (AcceptKeyword("LIKE"))
        {
            Expr like = new Binary("LIKE", left, ParseAdditive());
            return not ? new Unary("NOT", like) : like;
        }
        if (AcceptKeyword("BETWEEN"))
        {
            // a BETWEEN x AND y  se reescribe como  a >= x AND a <= y
            var low = ParseAdditive();
            ExpectKeyword("AND");
            var high = ParseAdditive();
            Expr between = new Binary("AND", new Binary(">=", left, low), new Binary("<=", left, high));
            return not ? new Unary("NOT", between) : between;
        }
        return left;
    }

    private Expr ParseAdditive()
    {
        var left = ParseMultiplicative();
        while (true)
        {
            if (AcceptSymbol("+")) left = new Binary("+", left, ParseMultiplicative());
            else if (AcceptSymbol("-")) left = new Binary("-", left, ParseMultiplicative());
            else return left;
        }
    }

    private Expr ParseMultiplicative()
    {
        var left = ParseUnary();
        while (true)
        {
            if (AcceptSymbol("*")) left = new Binary("*", left, ParseUnary());
            else if (AcceptSymbol("/")) left = new Binary("/", left, ParseUnary());
            else if (AcceptSymbol("%")) left = new Binary("%", left, ParseUnary());
            else return left;
        }
    }

    private Expr ParseUnary()
    {
        if (AcceptSymbol("-"))
        {
            var operand = ParseUnary();
            return operand switch
            {
                Literal { Value: long l } => new Literal(-l),
                Literal { Value: double d } => new Literal(-d),
                _ => new Unary("-", operand)
            };
        }
        if (AcceptSymbol("+")) return ParseUnary();
        return ParsePrimary();
    }

    private Expr ParsePrimary()
    {
        var t = Peek();
        switch (t.Type)
        {
            case TokenType.Number:
            case TokenType.String:
                _pos++;
                return new Literal(t.Type == TokenType.String ? t.Text : t.Value);

            case TokenType.Symbol when t.Text == "(":
                _pos++;
                var inner = ParseExpr();
                ExpectSymbol(")");
                return inner;

            case TokenType.Identifier:
                if (AcceptKeyword("NULL")) return new Literal(null);
                if (AcceptKeyword("TRUE")) return new Literal(true);
                if (AcceptKeyword("FALSE")) return new Literal(false);
                if (IsSymbol("(", 1)) return ParseFunctionCall();
                break;
        }

        if (IsName())
        {
            string first = Next().Text;
            if (AcceptSymbol(".")) return new ColumnRef(first, Name("el nombre de la columna"));
            return new ColumnRef(null, first);
        }
        throw Error("Se esperaba una expresión");
    }

    private Expr ParseFunctionCall()
    {
        string name = Next().Text.ToUpperInvariant();
        ExpectSymbol("(");
        if (AcceptSymbol("*"))
        {
            ExpectSymbol(")");
            if (name != "COUNT") throw new SqlSyntaxException($"{name}(*) no es válido; sólo se admite COUNT(*)");
            return new FuncCall(name, Array.Empty<Expr>(), Star: true);
        }

        bool distinct = AcceptKeyword("DISTINCT");
        var args = new List<Expr>();
        if (!IsSymbol(")"))
        {
            do args.Add(ParseExpr()); while (AcceptSymbol(","));
        }
        ExpectSymbol(")");
        return new FuncCall(name, args, Distinct: distinct);
    }
}
