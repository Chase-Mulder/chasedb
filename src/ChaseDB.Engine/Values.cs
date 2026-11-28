using System.Globalization;

namespace ChaseDB.Engine;

/// <summary>The three column types ChaseDB understands.</summary>
public enum ColumnType { Int, Decimal, Text }

/// <summary>
/// Values are stored as plain .NET objects: long (INT), double (DECIMAL), string (TEXT) or null.
/// This class holds the rules for comparing, converting and doing math on them.
/// </summary>
public static class Values
{
    /// <summary>Total ordering used by ORDER BY and the B-tree. NULL sorts first.</summary>
    public static int Compare(object? a, object? b)
    {
        if (a is null) return b is null ? 0 : -1;
        if (b is null) return 1;
        if (a is long la && b is long lb) return la.CompareTo(lb);
        if (IsNumber(a) && IsNumber(b)) return ToDouble(a).CompareTo(ToDouble(b));
        if (a is string sa && b is string sb) return string.CompareOrdinal(sa, sb);
        // Mixed types: numbers sort before text.
        return IsNumber(a) ? -1 : 1;
    }

    /// <summary>SQL equality: anything compared with NULL is not equal.</summary>
    public static bool SqlEquals(object? a, object? b) => a is not null && b is not null && Compare(a, b) == 0;

    public static bool IsNumber(object? v) => v is long or double;

    public static double ToDouble(object? v) => v switch
    {
        long l => l,
        double d => d,
        string s when double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) => d,
        _ => throw new SqlException($"Expected a number but got {Display(v)}")
    };

    public static bool IsTrue(object? v) => v switch
    {
        null => false,
        bool b => b,
        long l => l != 0,
        double d => d != 0,
        string s => s.Length > 0,
        _ => false
    };

    /// <summary>Converts an inserted value to the column's declared type.</summary>
    public static object? Coerce(object? v, ColumnType type, string column)
    {
        if (v is null) return null;
        try
        {
            return type switch
            {
                ColumnType.Int => v switch
                {
                    long l => l,
                    double d => (long)d,
                    string s => long.Parse(s, CultureInfo.InvariantCulture),
                    bool b => b ? 1L : 0L,
                    _ => throw new FormatException()
                },
                ColumnType.Decimal => ToDouble(v is bool bb ? (bb ? 1L : 0L) : v),
                _ => v is double dd ? dd.ToString(CultureInfo.InvariantCulture) : v.ToString()
            };
        }
        catch (Exception ex) when (ex is FormatException or OverflowException or SqlException)
        {
            throw new SqlException($"Column '{column}' is {type.ToString().ToUpperInvariant()}, but got {Display(v)}");
        }
    }

    public static object? Arithmetic(string op, object? a, object? b)
    {
        if (a is null || b is null) return null;
        if (op == "+" && (a is string || b is string)) return Text(a) + Text(b);
        if (a is long la && b is long lb)
        {
            return op switch
            {
                "+" => la + lb,
                "-" => la - lb,
                "*" => la * lb,
                "/" => lb == 0 ? throw new SqlException("Division by zero") : la / lb,
                "%" => lb == 0 ? throw new SqlException("Division by zero") : la % lb,
                _ => throw new SqlException($"Unknown operator {op}")
            };
        }
        double x = ToDouble(a), y = ToDouble(b);
        return op switch
        {
            "+" => x + y,
            "-" => x - y,
            "*" => x * y,
            "/" => y == 0 ? throw new SqlException("Division by zero") : x / y,
            "%" => x % y,
            _ => throw new SqlException($"Unknown operator {op}")
        };
    }

    public static string Text(object? v) => v switch
    {
        null => "",
        double d => d.ToString("0.##", CultureInfo.InvariantCulture),
        bool b => b ? "true" : "false",
        _ => Convert.ToString(v, CultureInfo.InvariantCulture) ?? ""
    };

    /// <summary>How a value is shown in results and error messages.</summary>
    public static string Display(object? v) => v switch
    {
        null => "NULL",
        string s => s,
        double d => d.ToString("0.00##", CultureInfo.InvariantCulture),
        _ => Text(v)
    };

    /// <summary>Simple LIKE matcher supporting % and _ (case-insensitive).</summary>
    public static bool Like(string text, string pattern)
    {
        int t = 0, p = 0, starP = -1, starT = 0;
        while (t < text.Length)
        {
            if (p < pattern.Length && (pattern[p] == '_' || char.ToLowerInvariant(pattern[p]) == char.ToLowerInvariant(text[t])))
            {
                t++; p++;
            }
            else if (p < pattern.Length && pattern[p] == '%')
            {
                starP = p++; starT = t;
            }
            else if (starP >= 0)
            {
                p = starP + 1; t = ++starT;
            }
            else return false;
        }
        while (p < pattern.Length && pattern[p] == '%') p++;
        return p == pattern.Length;
    }
}

/// <summary>An error caused by the SQL the user wrote (shown to them, not a crash).</summary>
public class SqlException(string message) : Exception(message);
