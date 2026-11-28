namespace ChaseDB.Playground;

public static class Links
{
    public const string Repo = "https://github.com/Chase-Mulder/chasedb";
    public const string Home = "https://chase-mulder.github.io/";

    /// <summary>Paste the YouTube link here once the video is up. The button stays hidden while this is empty.</summary>
    public const string Video = "";
}

public sealed record TourStep(string Title, string Sql, string Explanation, string[] Setup);

public static class Tour
{
    public static readonly TourStep[] Steps =
    [
        new("Meet the store",
            "SELECT * FROM orders LIMIT 10;",
            "This is a made-up online store with customers, products, orders and order_items, about 150,000 rows in all. " +
            "Everything is held by ChaseDB in your browser's memory.",
            []),

        new("Find one customer's orders",
            "SELECT * FROM orders WHERE customer_id = 4217;",
            "There's no index on customer_id yet, so the planner has only one option: a Seq Scan. " +
            "It reads all 50,000 orders to find a handful. Look at \"rows examined\".",
            ["DROP INDEX idx_orders_customer"]),

        new("Build an index",
            "CREATE INDEX idx_orders_customer ON orders(customer_id);",
            "This builds a B+ tree: a short, wide tree whose leaves hold every customer_id in sorted order, " +
            "with signposts above them that point the way. It's the same structure SQL Server and PostgreSQL use.",
            ["DROP INDEX idx_orders_customer"]),

        new("Run it again",
            "SELECT * FROM orders WHERE customer_id = 4217;",
            "Same query, new plan. The planner sees the index and switches to an Index Seek. It walks from the root to one leaf, " +
            "then reads only the matching rows. The tree on the right shows the exact path it took.",
            ["CREATE INDEX idx_orders_customer ON orders(customer_id)"]),

        new("Join and aggregate",
            """
            SELECT c.name, c.city, COUNT(*) AS orders, SUM(o.total) AS spent
            FROM orders o
            JOIN customers c ON c.id = o.customer_id
            WHERE o.status = 'delivered'
            GROUP BY c.name, c.city
            ORDER BY spent DESC
            LIMIT 10;
            """,
            "Who are the best customers? For each order, the join looks up its customer through the primary key index " +
            "(an Index Nested Loop Join). Then the rows are grouped, summed, sorted and cut to the top 10.",
            []),

        new("Revenue by category",
            """
            SELECT p.category,
                   SUM(i.quantity) AS units,
                   ROUND(SUM(i.quantity * i.unit_price), 2) AS revenue
            FROM order_items i
            JOIN products p ON p.id = i.product_id
            GROUP BY p.category
            ORDER BY revenue DESC;
            """,
            "Nearly 100,000 order lines, joined to products and rolled up by category. " +
            "Open the plan to see each stage and how many rows flowed through it.",
            []),

        new("Range scan",
            """
            CREATE INDEX idx_products_price ON products(price);
            SELECT name, category, price
            FROM products
            WHERE price BETWEEN 20 AND 30
            ORDER BY price;
            """,
            "B+ tree leaves are linked left to right. For a range, the engine seeks to the first price at or above 20, " +
            "then walks along the leaves until prices pass 30, never touching the rest of the table.",
            ["DROP INDEX idx_products_price"]),

        new("Your turn",
            """
            -- Write any query you like. Some ideas:
            SELECT state, COUNT(*) AS customers
            FROM customers
            GROUP BY state
            ORDER BY customers DESC;
            """,
            "Try your own SQL. EXPLAIN SELECT … shows the plan without the results. " +
            "If you break something, \"Reset the database\" in the sidebar puts everything back.",
            [])
    ];
}
