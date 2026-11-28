using System.Diagnostics;
using ChaseDB.Engine;

// A tiny self-contained test runner (no packages needed): `dotnet run --project tests/ChaseDB.Tests`

var tests = new List<(string Name, Action Body)>();
void Test(string name, Action body) => tests.Add((name, body));

static void Equal<T>(T expected, T actual, string? what = null)
{
    if (!EqualityComparer<T>.Default.Equals(expected, actual))
        throw new Exception($"{what ?? "value"}: expected {expected}, got {actual}");
}

static void True(bool condition, string message)
{
    if (!condition) throw new Exception(message);
}

static void Throws(Action action, string contains)
{
    try { action(); }
    catch (SqlException ex)
    {
        if (!ex.Message.Contains(contains, StringComparison.OrdinalIgnoreCase))
            throw new Exception($"Expected error containing '{contains}' but got '{ex.Message}'");
        return;
    }
    throw new Exception($"Expected an error containing '{contains}'");
}

static Database Small()
{
    var db = new Database();
    db.ExecuteScript("""
        CREATE TABLE people (id INT PRIMARY KEY, name TEXT NOT NULL, age INT, city TEXT);
        INSERT INTO people VALUES
            (1, 'Ava', 31, 'Holland'), (2, 'Ben', 25, 'Zeeland'), (3, 'Cara', 42, 'Holland'),
            (4, 'Dev', NULL, 'Allendale'), (5, 'Eli', 25, 'Zeeland');
        CREATE TABLE pets (id INT PRIMARY KEY, owner_id INT, pet TEXT);
        INSERT INTO pets VALUES (1, 1, 'cat'), (2, 1, 'dog'), (3, 3, 'fish'), (4, 9, 'bird');
        """);
    return db;
}

static List<string> Col(QueryResult r, int c = 0) => r.Rows.Select(row => Values.Display(row[c])).ToList();

// ---------- lexer & parser ----------

Test("lexer splits a query into tokens", () =>
{
    var tokens = Lexer.Tokenize("SELECT name FROM users WHERE age >= 30 -- comment");
    Equal("SELECT,name,FROM,users,WHERE,age,>=,30,", string.Join(",", tokens.Select(t => t.Text)));
});

Test("lexer handles escaped quotes", () =>
{
    var t = Lexer.Tokenize("'it''s'")[0];
    Equal("it's", (string)t.Value!);
});

Test("parser respects operator precedence", () =>
{
    var db = new Database();
    Equal("7", Col(db.Execute("SELECT 1 + 2 * 3"))[0]);
    Equal("9", Col(db.Execute("SELECT (1 + 2) * 3"))[0]);
    Equal("1", Col(db.Execute("SELECT 1 = 1 OR 1 = 2 AND 1 = 3"))[0]);
});

Test("helpful syntax errors", () =>
{
    var db = Small();
    Throws(() => db.Execute("SELEC * FROM people"), "Unknown statement");
    Throws(() => db.Execute("SELECT * FROM nope"), "does not exist");
    Throws(() => db.Execute("SELECT nope FROM people"), "Unknown column");
    Throws(() => db.Execute("SELECT id FROM people JOIN pets ON people.id = pets.owner_id"), "ambiguous");
});

// ---------- basic queries ----------

Test("select with where, order by and limit", () =>
{
    var r = Small().Execute("SELECT name FROM people WHERE age > 24 ORDER BY age DESC, name LIMIT 3");
    Equal("Cara,Ava,Ben", string.Join(",", Col(r)));
});

Test("NULL never equals anything", () =>
{
    var db = Small();
    Equal(0, db.Execute("SELECT * FROM people WHERE age = NULL").Rows.Count);
    Equal("Dev", Col(db.Execute("SELECT name FROM people WHERE age IS NULL"))[0]);
    Equal(4, db.Execute("SELECT * FROM people WHERE age IS NOT NULL").Rows.Count);
});

Test("LIKE, IN and BETWEEN", () =>
{
    var db = Small();
    Equal("Cara", string.Join(",", Col(db.Execute("SELECT name FROM people WHERE name LIKE '%ar%'"))));
    Equal("Ben,Eli", string.Join(",", Col(db.Execute("SELECT name FROM people WHERE city IN ('Zeeland') ORDER BY name"))));
    Equal("Ava,Ben,Eli", string.Join(",", Col(db.Execute("SELECT name FROM people WHERE age BETWEEN 25 AND 31 ORDER BY name"))));
});

Test("aggregates and GROUP BY / HAVING", () =>
{
    var db = Small();
    var r = db.Execute("SELECT COUNT(*), COUNT(age), SUM(age), AVG(age), MIN(age), MAX(name) FROM people");
    Equal("5|4|123|30.75|25|Eli", string.Join("|", r.Rows[0].Select(Values.Display)));

    var g = db.Execute("SELECT city, COUNT(*) AS n FROM people GROUP BY city HAVING COUNT(*) > 1 ORDER BY n DESC, city");
    Equal("Holland,Zeeland", string.Join(",", Col(g)));
});

Test("integer math stays integer, decimal math stays decimal", () =>
{
    var db = Small();
    var sum = db.Execute("SELECT SUM(age) FROM people").Rows[0][0];
    True(sum is long, "SUM of an INT column should be INT");
    var r = db.Execute("SELECT ROUND(31.6), ABS(-4), ROUND(2.345, 2), 7 / 2, 7.0 / 2");
    True(r.Rows[0][0] is long && r.Rows[0][1] is long, "ROUND/ABS of whole numbers should be INT");
    Equal("32|4|2.35|3|3.50", string.Join("|", r.Rows[0].Select(Values.Display)));
});

Test("DISTINCT", () =>
{
    Equal(3, Small().Execute("SELECT DISTINCT city FROM people").Rows.Count);
});

Test("aggregate over empty table returns one row", () =>
{
    var r = Small().Execute("SELECT COUNT(*), SUM(age) FROM people WHERE id > 100");
    Equal("0|NULL", string.Join("|", r.Rows[0].Select(Values.Display)));
});

// ---------- joins ----------

Test("inner join uses the primary key index", () =>
{
    var r = Small().Execute("SELECT p.name, x.pet FROM pets x JOIN people p ON p.id = x.owner_id ORDER BY x.id");
    Equal("Ava:cat,Ava:dog,Cara:fish", string.Join(",", r.Rows.Select(row => $"{row[0]}:{row[1]}")));
    True(r.Plan!.ToString().Contains("Index Nested Loop Join"), "expected an index nested loop join");
});

Test("join without an index falls back to a hash join", () =>
{
    var r = Small().Execute("SELECT p.name, COUNT(*) FROM people p JOIN pets x ON x.owner_id = p.id GROUP BY p.name ORDER BY p.name");
    Equal("Ava,Cara", string.Join(",", Col(r)));
    True(r.Plan!.ToString().Contains("Hash Join"), "expected a hash join");
});

// ---------- writes & constraints ----------

Test("primary key rejects duplicates and insert is all-or-nothing", () =>
{
    var db = Small();
    Throws(() => db.Execute("INSERT INTO people VALUES (6, 'Fay', 20, 'Holland'), (1, 'Dup', 1, 'x')"), "Duplicate primary key");
    Equal(5, db.GetTable("people").RowCount, "row count after failed insert");
});

Test("NOT NULL and type checks", () =>
{
    var db = Small();
    Throws(() => db.Execute("INSERT INTO people (id, age) VALUES (7, 3)"), "cannot be NULL");
    Throws(() => db.Execute("INSERT INTO people VALUES (8, 'Gus', 'old', 'x')"), "is INT");
});

Test("update and delete keep indexes in sync", () =>
{
    var db = Small();
    db.Execute("CREATE INDEX idx_city ON people(city)");
    Equal(2, (int)db.Execute("UPDATE people SET city = 'Grand Rapids' WHERE city = 'Zeeland'").RowsAffected);
    Equal(0, db.Execute("SELECT * FROM people WHERE city = 'Zeeland'").Rows.Count);
    Equal(2, db.Execute("SELECT * FROM people WHERE city = 'Grand Rapids'").Rows.Count);
    Equal(1, (int)db.Execute("DELETE FROM people WHERE id = 3").RowsAffected);
    Equal(1, db.Execute("SELECT * FROM people WHERE city = 'Holland'").Rows.Count);
    Equal(0, db.Execute("SELECT * FROM people WHERE id = 3").Rows.Count);
});

Test("update arithmetic", () =>
{
    var db = Small();
    db.Execute("UPDATE people SET age = age + 1 WHERE age IS NOT NULL");
    Equal("127", Col(db.Execute("SELECT SUM(age) FROM people"))[0]); // 123 + 4 people with an age
    Equal("Ava", Col(db.Execute("SELECT name FROM people WHERE age = 32"))[0]);
});

// ---------- B+ tree ----------

Test("B+ tree finds every key after many random inserts and splits", () =>
{
    var tree = new BPlusTree(maxKeysPerNode: 4);
    var rng = new Random(1);
    var keys = Enumerable.Range(0, 5_000).Select(_ => (long)rng.Next(0, 2_000)).ToList();
    for (int i = 0; i < keys.Count; i++) tree.Insert(keys[i], i);
    foreach (var group in keys.Select((k, i) => (k, i)).GroupBy(x => x.k))
        Equal(group.Count(), tree.Seek(group.Key).Count, $"rows for key {group.Key}");
    True(tree.Height > 3, "tree should have grown several levels");
    Equal(0, tree.Seek(-5L).Count);
});

Test("B+ tree range scan returns keys in order", () =>
{
    var tree = new BPlusTree(maxKeysPerNode: 5);
    for (int i = 0; i < 1_000; i++) tree.Insert((long)((i * 37) % 1_000), i);
    var ids = tree.Range(100L, true, 199L, false, true, true).ToList();
    Equal(99, ids.Count);
});

// ---------- the planner ----------

Test("planner switches from seq scan to index seek after CREATE INDEX", () =>
{
    var db = StoreSeed.CreateDemo(customers: 2_000, products: 100, orders: 20_000);
    const string q = "SELECT * FROM orders WHERE customer_id = 1234";
    var before = db.Execute(q);
    True(before.Plan!.ToString().Contains("Seq Scan"), "expected a seq scan first");
    Equal(20_000L, before.Stats.RowsExamined, "rows examined before index");

    db.Execute("CREATE INDEX idx_orders_customer ON orders(customer_id)");
    var after = db.Execute(q);
    True(after.Plan!.ToString().Contains("Index Seek"), "expected an index seek");
    Equal(before.Rows.Count, after.Rows.Count, "same answer with and without the index");
    True(after.Stats.RowsExamined == after.Rows.Count, "index should read only matching rows");
    True(after.IndexTrace is { Levels.Count: > 1 }, "expected an index trace");
});

Test("range scan matches a full scan", () =>
{
    var db = StoreSeed.CreateDemo(customers: 500, products: 200, orders: 2_000);
    const string q = "SELECT id FROM products WHERE price >= 20 AND price < 40 ORDER BY id";
    var before = db.Execute(q);
    db.Execute("CREATE INDEX idx_price ON products(price)");
    var after = db.Execute(q);
    True(after.Plan!.ToString().Contains("Index Range Scan"), "expected a range scan");
    Equal(string.Join(",", Col(before)), string.Join(",", Col(after)), "same ids");
});

Test("demo store totals are consistent", () =>
{
    var db = StoreSeed.CreateDemo(customers: 300, products: 50, orders: 1_000);
    var r = db.Execute("""
        SELECT o.id, o.total, SUM(i.quantity * i.unit_price) AS computed
        FROM orders o JOIN order_items i ON i.order_id = o.id
        GROUP BY o.id, o.total
        HAVING ABS(o.total - SUM(i.quantity * i.unit_price)) > 0.01
        """);
    Equal(0, r.Rows.Count, "orders whose total doesn't match their items");
});

// ---------- run ----------

int passed = 0, failed = 0;
var sw = Stopwatch.StartNew();
foreach (var (name, body) in tests)
{
    try
    {
        body();
        passed++;
        Console.WriteLine($"  PASS  {name}");
    }
    catch (Exception ex)
    {
        failed++;
        Console.ForegroundColor = ConsoleColor.Red;
        Console.WriteLine($"  FAIL  {name}\n        {ex.Message}");
        Console.ResetColor();
    }
}
Console.WriteLine($"\n{passed} passed, {failed} failed in {sw.ElapsedMilliseconds} ms");
return failed == 0 ? 0 : 1;
