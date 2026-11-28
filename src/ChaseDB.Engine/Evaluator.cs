namespace ChaseDB.Engine;

/// <summary>
/// Evaluates an expression against one row (or a group of rows, for aggregates
/// like SUM). Booleans are represented SQL-style as 1, 0, or NULL ("unknown").
/// </summary>
public static class Evaluator
{
    private static readonly object True = 1L;
    private static readonly object False = 0L;

    private static object Bool(bool b) => b ? True : False;

    public static object? Eval(Expr expr, object?[]? row, List<object?[]>? group)
    {
        switch (expr)
        {
            case Literal l:
                return l.Value;

            case ColumnRef c:
                if (c.Index < 0) throw new SqlException($"Column '{c}' was not resolved");
                return row is null ? null : row[c.Index];

            case Binary b:
                return EvalBinary(b, row, group);

            case Unary u:
            {
                var v = Eval(u.Operand, row, group);
                if (u.Op == "NOT") return v is null ? null : Bool(!Values.IsTrue(v));
                return Values.Arithmetic("-", 0L, v);
            }

            case IsNull n:
            {
                bool isNull = Eval(n.Operand, row, group) is null;
                return Bool(n.Negated ? !isNull : isNull);
            }

            case Between bt:
            {
                var v = Eval(bt.Operand, row, group);
                var lo = Eval(bt.Low, row, group);
                var hi = Eval(bt.High, row, group);
                if (v is null || lo is null || hi is null) return null;
                bool inside = Values.Compare(v, lo) >= 0 && Values.Compare(v, hi) <= 0;
                return Bool(bt.Negated ? !inside : inside);
            }

            case InList inList:
            {
                var v = Eval(inList.Operand, row, group);
                if (v is null) return null;
                bool any = inList.Items.Any(item => Values.SqlEquals(v, Eval(item, row, group)));
                return Bool(inList.Negated ? !any : any);
            }

            case Like like:
            {
                var v = Eval(like.Operand, row, group);
                var p = Eval(like.Pattern, row, group);
                if (v is null || p is null) return null;
                bool match = Values.Like(Values.Text(v), Values.Text(p));
                return Bool(like.Negated ? !match : match);
            }

            case FuncCall f:
                return f.IsAggregate ? EvalAggregate(f, group) : EvalScalar(f, row, group);

            default:
                throw new SqlException($"Can't evaluate {expr}");
        }
    }

    private static object? EvalBinary(Binary b, object?[]? row, List<object?[]>? group)
    {
        switch (b.Op)
        {
            case "AND":
            {
                var l = Eval(b.Left, row, group);
                if (l is not null && !Values.IsTrue(l)) return False; // short-circuit
                var r = Eval(b.Right, row, group);
                if (r is not null && !Values.IsTrue(r)) return False;
                return l is null || r is null ? null : True;
            }
            case "OR":
            {
                var l = Eval(b.Left, row, group);
                if (Values.IsTrue(l)) return True;
                var r = Eval(b.Right, row, group);
                if (Values.IsTrue(r)) return True;
                return l is null || r is null ? null : False;
            }
        }

        var left = Eval(b.Left, row, group);
        var right = Eval(b.Right, row, group);
        switch (b.Op)
        {
            case "=": case "<>": case "<": case "<=": case ">": case ">=":
                if (left is null || right is null) return null;
                int c = Values.Compare(left, right);
                return Bool(b.Op switch
                {
                    "=" => c == 0,
                    "<>" => c != 0,
                    "<" => c < 0,
                    "<=" => c <= 0,
                    ">" => c > 0,
                    _ => c >= 0
                });
            default:
                return Values.Arithmetic(b.Op, left, right);
        }
    }

    private static object? EvalAggregate(FuncCall f, List<object?[]>? group)
    {
        if (group is null) throw new SqlException($"{f.Name}() can only be used in SELECT, HAVING or ORDER BY");
        if (f.Star)
        {
            if (f.Name != "COUNT") throw new SqlException($"{f.Name}(*) is not valid. Did you mean COUNT(*)?");
            return (long)group.Count;
        }
        if (f.Args.Count != 1) throw new SqlException($"{f.Name}() takes exactly one argument");

        var arg = f.Args[0];
        if (f.Name == "COUNT")
        {
            long n = 0;
            foreach (var r in group) if (Eval(arg, r, null) is not null) n++;
            return n;
        }

        object? best = null;
        long longSum = 0;
        double doubleSum = 0;
        bool anyDouble = false;
        long count = 0;
        foreach (var r in group)
        {
            var v = Eval(arg, r, null);
            if (v is null) continue;
            count++;
            switch (f.Name)
            {
                case "SUM":
                case "AVG":
                    if (v is long l) { longSum += l; doubleSum += l; }
                    else { anyDouble = true; doubleSum += Values.ToDouble(v); }
                    break;
                case "MIN":
                    if (best is null || Values.Compare(v, best) < 0) best = v;
                    break;
                case "MAX":
                    if (best is null || Values.Compare(v, best) > 0) best = v;
                    break;
            }
        }
        if (count == 0) return null;
        return f.Name switch
        {
            "SUM" => anyDouble ? (object)Math.Round(doubleSum, 2) : (object)longSum,
            "AVG" => Math.Round(doubleSum / count, 2),
            _ => best
        };
    }

    private static object? EvalScalar(FuncCall f, object?[]? row, List<object?[]>? group)
    {
        var args = f.Args.Select(a => Eval(a, row, group)).ToList();
        void Need(int n)
        {
            if (args.Count != n) throw new SqlException($"{f.Name}() takes {n} argument{(n == 1 ? "" : "s")}");
        }

        switch (f.Name)
        {
            case "UPPER": Need(1); return args[0] is null ? null : Values.Text(args[0]).ToUpperInvariant();
            case "LOWER": Need(1); return args[0] is null ? null : Values.Text(args[0]).ToLowerInvariant();
            case "LENGTH": Need(1); return args[0] is null ? null : (long)Values.Text(args[0]).Length;
            case "ABS": Need(1); return args[0] switch { null => null, long l => (object)Math.Abs(l), var v => (object)Math.Abs(Values.ToDouble(v)) };
            case "ROUND":
                if (args.Count is < 1 or > 2) throw new SqlException("ROUND() takes 1 or 2 arguments");
                if (args[0] is null) return null;
                int digits = args.Count == 2 && args[1] is not null ? (int)Values.ToDouble(args[1]) : 0;
                double rounded = Math.Round(Values.ToDouble(args[0]), digits, MidpointRounding.AwayFromZero);
                return digits == 0 ? (object)(long)rounded : (object)rounded;
            case "COALESCE":
                return args.FirstOrDefault(a => a is not null);
            case "SUBSTR":
            case "SUBSTRING":
            {
                if (args.Count is < 2 or > 3) throw new SqlException($"{f.Name}() takes 2 or 3 arguments");
                if (args[0] is null) return null;
                string s = Values.Text(args[0]);
                int start = Math.Max(1, (int)Values.ToDouble(args[1])) - 1;
                if (start >= s.Length) return "";
                int len = args.Count == 3 ? Math.Max(0, (int)Values.ToDouble(args[2])) : s.Length - start;
                return s.Substring(start, Math.Min(len, s.Length - start));
            }
            default:
                throw new SqlException($"Unknown function {f.Name}()");
        }
    }

    public static bool ContainsAggregate(Expr? expr) =>
        expr switch
        {
            null => false,
            FuncCall { IsAggregate: true } => true,
            _ => Children(expr).Any(ContainsAggregate)
        };

    public static IEnumerable<Expr> Children(Expr expr) => expr switch
    {
        Binary b => [b.Left, b.Right],
        Unary u => [u.Operand],
        IsNull n => [n.Operand],
        Between bt => [bt.Operand, bt.Low, bt.High],
        InList i => [i.Operand, .. i.Items],
        Like l => [l.Operand, l.Pattern],
        FuncCall f => f.Args,
        _ => []
    };

    /// <summary>Splits "a AND b AND c" into [a, b, c].</summary>
    public static IEnumerable<Expr> Conjuncts(Expr? expr)
    {
        if (expr is null) yield break;
        if (expr is Binary { Op: "AND" } b)
        {
            foreach (var e in Conjuncts(b.Left)) yield return e;
            foreach (var e in Conjuncts(b.Right)) yield return e;
        }
        else yield return expr;
    }
}
