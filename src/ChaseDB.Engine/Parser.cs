namespace ChaseDB.Engine;

/// <summary>
/// Step 2: a hand-written recursive-descent parser. It walks the token list and
/// builds a syntax tree (see Ast.cs) that the executor can run.
/// </summary>
public sealed class Parser
{
    private readonly List<Token> _tokens;
    private int _pos;

    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
    {
        "SELECT", "FROM", "WHERE", "GROUP", "BY", "HAVING", "ORDER", "LIMIT", "JOIN", "INNER", "ON",
        "AND", "OR", "NOT", "AS", "ASC", "DESC", "INSERT", "INTO", "VALUES", "UPDATE", "SET", "DELETE",
        "CREATE", "TABLE", "INDEX", "DROP", "IS", "NULL", "IN", "LIKE", "BETWEEN", "DISTINCT", "EXPLAIN"
    };

    private Parser(List<Token> tokens) => _tokens = tokens;

    /// <summary>Parses one or more statements separated by semicolons.</summary>
    public static List<Statement> ParseScript(string sql)
    {
        var parser = new Parser(Lexer.Tokenize(sql));
        var statements = new List<Statement>();
        while (true)
        {
            while (parser.Peek.IsSymbol(";")) parser._pos++;
            if (parser.Peek.Kind == TokenKind.End) break;
            statements.Add(parser.ParseStatement());
            if (!parser.Peek.IsSymbol(";") && parser.Peek.Kind != TokenKind.End)
                throw new SqlException($"Expected ';' or end of input but found {parser.Peek}");
        }
        return statements;
    }

    public static Statement Parse(string sql)
    {
        var statements = ParseScript(sql);
        if (statements.Count != 1) throw new SqlException("Expected exactly one statement");
        return statements[0];
    }

    // ---------- helpers ----------

    private Token Peek => _tokens[_pos];
    private Token PeekAt(int offset) => _tokens[Math.Min(_pos + offset, _tokens.Count - 1)];
    private Token Next() => _tokens[_pos++];

    private bool Accept(string keyword)
    {
        if (!Peek.Is(keyword)) return false;
        _pos++;
        return true;
    }

    private bool AcceptSymbol(string symbol)
    {
        if (!Peek.IsSymbol(symbol)) return false;
        _pos++;
        return true;
    }

    private void Expect(string keyword)
    {
        if (!Accept(keyword)) throw new SqlException($"Expected {keyword} but found {Peek}");
    }

    private void ExpectSymbol(string symbol)
    {
        if (!AcceptSymbol(symbol)) throw new SqlException($"Expected '{symbol}' but found {Peek}");
    }

    private string ExpectName(string what)
    {
        var t = Peek;
        if (t.Kind != TokenKind.Identifier || Reserved.Contains(t.Text))
            throw new SqlException($"Expected {what} but found {t}");
        _pos++;
        return t.Text;
    }

    // ---------- statements ----------

    private Statement ParseStatement()
    {
        var t = Peek;
        if (t.Is("SELECT")) return ParseSelect();
        if (t.Is("INSERT")) return ParseInsert();
        if (t.Is("UPDATE")) return ParseUpdate();
        if (t.Is("DELETE")) return ParseDelete();
        if (t.Is("CREATE")) return ParseCreate();
        if (t.Is("DROP")) return ParseDrop();
        if (t.Is("EXPLAIN"))
        {
            _pos++;
            if (!Peek.Is("SELECT")) throw new SqlException("EXPLAIN only works with SELECT");
            return new Explain(ParseSelect());
        }
        if (t.Is("SHOW")) { _pos++; Expect("TABLES"); return new ShowTables(); }
        throw new SqlException($"Unknown statement starting with {t}");
    }

    private Statement ParseCreate()
    {
        Expect("CREATE");
        bool unique = Accept("UNIQUE");
        if (Accept("INDEX"))
        {
            string name = ExpectName("index name");
            Expect("ON");
            string table = ExpectName("table name");
            ExpectSymbol("(");
            string column = ExpectName("column name");
            ExpectSymbol(")");
            return new CreateIndex(name, table, column, unique);
        }
        if (unique) throw new SqlException("Expected INDEX after UNIQUE");
        Expect("TABLE");
        string tableName = ExpectName("table name");
        ExpectSymbol("(");
        var columns = new List<ColumnDef>();
        string? tablePk = null;
        do
        {
            if (Accept("PRIMARY"))
            {
                Expect("KEY");
                ExpectSymbol("(");
                tablePk = ExpectName("column name");
                ExpectSymbol(")");
                continue;
            }
            string colName = ExpectName("column name");
            var type = ParseType();
            bool pk = false, notNull = false;
            while (true)
            {
                if (Accept("PRIMARY")) { Expect("KEY"); pk = true; }
                else if (Accept("NOT")) { Expect("NULL"); notNull = true; }
                else break;
            }
            columns.Add(new ColumnDef(colName, type, pk, notNull || pk));
        } while (AcceptSymbol(","));
        ExpectSymbol(")");

        if (tablePk is not null)
        {
            int idx = columns.FindIndex(c => c.Name.Equals(tablePk, StringComparison.OrdinalIgnoreCase));
            if (idx < 0) throw new SqlException($"PRIMARY KEY column '{tablePk}' is not defined");
            columns[idx] = columns[idx] with { PrimaryKey = true, NotNull = true };
        }
        return new CreateTable(tableName, columns);
    }

    private ColumnType ParseType()
    {
        var t = Next();
        if (t.Kind != TokenKind.Identifier) throw new SqlException($"Expected a column type but found {t}");
        var type = t.Text.ToUpperInvariant() switch
        {
            "INT" or "INTEGER" or "BIGINT" => ColumnType.Int,
            "DECIMAL" or "NUMERIC" or "REAL" or "FLOAT" or "DOUBLE" or "MONEY" => ColumnType.Decimal,
            "TEXT" or "VARCHAR" or "CHAR" or "NVARCHAR" or "STRING" or "DATE" => ColumnType.Text,
            _ => throw new SqlException($"Unknown column type '{t.Text}'. Try INT, DECIMAL or TEXT")
        };
        // Accept and ignore sizes like VARCHAR(100) or DECIMAL(10, 2).
        if (AcceptSymbol("("))
        {
            while (!AcceptSymbol(")"))
            {
                if (Peek.Kind == TokenKind.End) throw new SqlException("Unclosed '(' in column type");
                _pos++;
            }
        }
        return type;
    }

    private Statement ParseDrop()
    {
        Expect("DROP");
        if (Accept("INDEX")) return new DropIndex(ExpectName("index name"));
        Expect("TABLE");
        return new DropTable(ExpectName("table name"));
    }

    private Statement ParseInsert()
    {
        Expect("INSERT");
        Expect("INTO");
        string table = ExpectName("table name");
        List<string>? columns = null;
        if (AcceptSymbol("("))
        {
            columns = [];
            do columns.Add(ExpectName("column name")); while (AcceptSymbol(","));
            ExpectSymbol(")");
        }
        Expect("VALUES");
        var rows = new List<List<Expr>>();
        do
        {
            ExpectSymbol("(");
            var row = new List<Expr>();
            do row.Add(ParseExpr()); while (AcceptSymbol(","));
            ExpectSymbol(")");
            rows.Add(row);
        } while (AcceptSymbol(","));
        return new Insert(table, columns, rows);
    }

    private Statement ParseUpdate()
    {
        Expect("UPDATE");
        string table = ExpectName("table name");
        Expect("SET");
        var sets = new List<(string, Expr)>();
        do
        {
            string col = ExpectName("column name");
            ExpectSymbol("=");
            sets.Add((col, ParseExpr()));
        } while (AcceptSymbol(","));
        Expr? where = Accept("WHERE") ? ParseExpr() : null;
        return new Update(table, sets, where);
    }

    private Statement ParseDelete()
    {
        Expect("DELETE");
        Expect("FROM");
        string table = ExpectName("table name");
        Expr? where = Accept("WHERE") ? ParseExpr() : null;
        return new Delete(table, where);
    }

    private Select ParseSelect()
    {
        Expect("SELECT");
        var select = new Select { Distinct = Accept("DISTINCT") };

        do select.Items.Add(ParseSelectItem()); while (AcceptSymbol(","));

        if (Accept("FROM"))
        {
            select.From = ParseTableSource();
            while (Peek.Is("JOIN") || Peek.Is("INNER"))
            {
                Accept("INNER");
                Expect("JOIN");
                var source = ParseTableSource();
                Expect("ON");
                select.Joins.Add(new JoinClause(source, ParseExpr()));
            }
        }

        if (Accept("WHERE")) select.Where = ParseExpr();

        if (Accept("GROUP"))
        {
            Expect("BY");
            do select.GroupBy.Add(ParseExpr()); while (AcceptSymbol(","));
        }

        if (Accept("HAVING")) select.Having = ParseExpr();

        if (Accept("ORDER"))
        {
            Expect("BY");
            do
            {
                var e = ParseExpr();
                bool desc = Accept("DESC");
                if (!desc) Accept("ASC");
                select.OrderBy.Add(new OrderItem(e, desc));
            } while (AcceptSymbol(","));
        }

        if (Accept("LIMIT"))
        {
            var t = Next();
            if (t.Value is not long n || n < 0) throw new SqlException($"LIMIT needs a whole number but found {t}");
            select.Limit = n;
        }
        return select;
    }

    private SelectItem ParseSelectItem()
    {
        if (AcceptSymbol("*")) return new SelectItem(null, null);
        // table.*
        if (Peek.Kind == TokenKind.Identifier && PeekAt(1).IsSymbol(".") && PeekAt(2).IsSymbol("*"))
        {
            string table = Next().Text;
            _pos += 2;
            return new SelectItem(null, null, table);
        }
        var expr = ParseExpr();
        string? alias = null;
        if (Accept("AS")) alias = ExpectName("alias");
        else if (Peek.Kind == TokenKind.Identifier && !Reserved.Contains(Peek.Text)) alias = Next().Text;
        return new SelectItem(expr, alias);
    }

    private TableSource ParseTableSource()
    {
        string table = ExpectName("table name");
        string alias = table;
        if (Accept("AS")) alias = ExpectName("alias");
        else if (Peek.Kind == TokenKind.Identifier && !Reserved.Contains(Peek.Text)) alias = Next().Text;
        return new TableSource(table, alias);
    }

    // ---------- expressions (lowest to highest precedence) ----------

    public Expr ParseExpr() => ParseOr();

    private Expr ParseOr()
    {
        var left = ParseAnd();
        while (Accept("OR")) left = new Binary("OR", left, ParseAnd());
        return left;
    }

    private Expr ParseAnd()
    {
        var left = ParseNot();
        while (Accept("AND")) left = new Binary("AND", left, ParseNot());
        return left;
    }

    private Expr ParseNot() => Accept("NOT") ? new Unary("NOT", ParseNot()) : ParseComparison();

    private Expr ParseComparison()
    {
        var left = ParseAdditive();
        while (true)
        {
            var t = Peek;
            if (t.Kind == TokenKind.Symbol && t.Text is "=" or "<>" or "!=" or "<" or "<=" or ">" or ">=")
            {
                _pos++;
                string op = t.Text == "!=" ? "<>" : t.Text;
                left = new Binary(op, left, ParseAdditive());
                continue;
            }
            if (t.Is("IS"))
            {
                _pos++;
                bool neg = Accept("NOT");
                Expect("NULL");
                left = new IsNull(left, neg);
                continue;
            }

            bool negated = false;
            if (t.Is("NOT") && (PeekAt(1).Is("LIKE") || PeekAt(1).Is("IN") || PeekAt(1).Is("BETWEEN")))
            {
                _pos++;
                negated = true;
            }
            if (Accept("LIKE")) { left = new Like(left, ParseAdditive(), negated); continue; }
            if (Accept("BETWEEN"))
            {
                var low = ParseAdditive();
                Expect("AND");
                left = new Between(left, low, ParseAdditive(), negated);
                continue;
            }
            if (Accept("IN"))
            {
                ExpectSymbol("(");
                var items = new List<Expr>();
                do items.Add(ParseExpr()); while (AcceptSymbol(","));
                ExpectSymbol(")");
                left = new InList(left, items, negated);
                continue;
            }
            return left;
        }
    }

    private Expr ParseAdditive()
    {
        var left = ParseMultiplicative();
        while (Peek.IsSymbol("+") || Peek.IsSymbol("-") || Peek.IsSymbol("||"))
        {
            string op = Next().Text;
            left = new Binary(op == "||" ? "+" : op, left, ParseMultiplicative());
        }
        return left;
    }

    private Expr ParseMultiplicative()
    {
        var left = ParseUnary();
        while (Peek.IsSymbol("*") || Peek.IsSymbol("/") || Peek.IsSymbol("%"))
        {
            string op = Next().Text;
            left = new Binary(op, left, ParseUnary());
        }
        return left;
    }

    private Expr ParseUnary()
    {
        if (AcceptSymbol("-"))
        {
            var operand = ParseUnary();
            // Fold "-5" into a literal so the planner can still use an index on it.
            return operand is Literal { Value: long l } ? new Literal(-l)
                 : operand is Literal { Value: double d } ? new Literal(-d)
                 : new Unary("-", operand);
        }
        return ParsePrimary();
    }

    private Expr ParsePrimary()
    {
        var t = Next();
        switch (t.Kind)
        {
            case TokenKind.Number:
            case TokenKind.String:
                return new Literal(t.Value);
            case TokenKind.Symbol when t.Text == "(":
                var inner = ParseExpr();
                ExpectSymbol(")");
                return inner;
            case TokenKind.Identifier:
                if (t.Is("NULL")) return new Literal(null);
                if (t.Is("TRUE")) return new Literal(1L);
                if (t.Is("FALSE")) return new Literal(0L);
                if (Peek.IsSymbol("("))
                {
                    _pos++;
                    if (AcceptSymbol("*"))
                    {
                        ExpectSymbol(")");
                        return new FuncCall(t.Text, [], star: true);
                    }
                    var args = new List<Expr>();
                    if (!Peek.IsSymbol(")"))
                        do args.Add(ParseExpr()); while (AcceptSymbol(","));
                    ExpectSymbol(")");
                    return new FuncCall(t.Text, args, star: false);
                }
                if (Reserved.Contains(t.Text)) throw new SqlException($"Unexpected keyword {t.Text.ToUpperInvariant()}");
                if (AcceptSymbol("."))
                {
                    string col = ExpectName("column name");
                    return new ColumnRef(t.Text, col);
                }
                return new ColumnRef(null, t.Text);
            default:
                throw new SqlException($"Unexpected {t}");
        }
    }
}
