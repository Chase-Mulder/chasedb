using System.Globalization;

namespace ChaseDB.Engine;

/// <summary>
/// Builds a made-up online store so there is something interesting to query.
/// The random generator uses a fixed seed, so every visitor gets the same data
/// (and the numbers in the video match the playground).
/// </summary>
public static class StoreSeed
{
    public const string Schema = """
        CREATE TABLE customers (
            id INT PRIMARY KEY,
            name TEXT NOT NULL,
            email TEXT NOT NULL,
            city TEXT,
            state TEXT,
            joined TEXT
        );
        CREATE TABLE products (
            id INT PRIMARY KEY,
            name TEXT NOT NULL,
            category TEXT NOT NULL,
            price DECIMAL(10, 2) NOT NULL
        );
        CREATE TABLE orders (
            id INT PRIMARY KEY,
            customer_id INT NOT NULL,
            order_date TEXT NOT NULL,
            status TEXT NOT NULL,
            total DECIMAL(10, 2) NOT NULL
        );
        CREATE TABLE order_items (
            id INT PRIMARY KEY,
            order_id INT NOT NULL,
            product_id INT NOT NULL,
            quantity INT NOT NULL,
            unit_price DECIMAL(10, 2) NOT NULL
        );
        """;

    private static readonly string[] FirstNames =
    [
        "Ava", "Liam", "Olivia", "Noah", "Emma", "Elijah", "Sophia", "James", "Isabella", "Lucas", "Mia", "Mason",
        "Amelia", "Ethan", "Harper", "Logan", "Evelyn", "Aiden", "Abigail", "Jackson", "Emily", "Sebastian", "Ella",
        "Mateo", "Grace", "Henry", "Chloe", "Owen", "Zoey", "Wyatt", "Nora", "Caleb", "Lily", "Isaac", "Hannah", "Levi",
        "Aria", "Julian", "Layla", "Gabriel", "Riley", "Daniel", "Stella", "Samuel", "Lucy", "Leo", "Maya", "Hudson"
    ];

    private static readonly string[] LastNames =
    [
        "Smith", "Johnson", "Williams", "Brown", "Jones", "Garcia", "Miller", "Davis", "Rodriguez", "Martinez",
        "Hernandez", "Lopez", "Gonzalez", "Wilson", "Anderson", "Thomas", "Taylor", "Moore", "Jackson", "Martin",
        "Lee", "Perez", "Thompson", "White", "Harris", "Sanchez", "Clark", "Ramirez", "Lewis", "Robinson", "Walker",
        "Young", "Allen", "King", "Wright", "Scott", "Torres", "Nguyen", "Hill", "Flores", "Green", "Adams", "Nelson",
        "Baker", "Hall", "Rivera", "Campbell", "Mitchell", "Carter", "Roberts", "VanDyke", "Bakker", "Visser"
    ];

    private static readonly (string City, string State)[] Cities =
    [
        ("Grand Rapids", "MI"), ("Detroit", "MI"), ("Ann Arbor", "MI"), ("Chicago", "IL"), ("Columbus", "OH"),
        ("Indianapolis", "IN"), ("Milwaukee", "WI"), ("Minneapolis", "MN"), ("Austin", "TX"), ("Denver", "CO"),
        ("Seattle", "WA"), ("Portland", "OR"), ("Phoenix", "AZ"), ("Atlanta", "GA"), ("Nashville", "TN"),
        ("Charlotte", "NC"), ("Boston", "MA"), ("New York", "NY"), ("Philadelphia", "PA"), ("San Diego", "CA")
    ];

    private static readonly (string Category, string[] Nouns, double MinPrice, double MaxPrice)[] Catalog =
    [
        ("Electronics", ["Wireless Earbuds", "Bluetooth Speaker", "USB-C Hub", "Mechanical Keyboard", "Webcam", "Portable Charger", "Smart Watch", "Gaming Mouse"], 15, 250),
        ("Home & Kitchen", ["Coffee Grinder", "Cast Iron Skillet", "Knife Set", "Blender", "Air Fryer", "French Press", "Cutting Board", "Toaster"], 12, 180),
        ("Books", ["Mystery Novel", "Cookbook", "Sci-Fi Paperback", "Biography", "Kids Picture Book", "Travel Guide", "Poetry Collection", "History Hardcover"], 8, 45),
        ("Outdoors", ["Hiking Backpack", "Camping Tent", "Water Bottle", "Trail Shoes", "Sleeping Bag", "Headlamp", "Folding Chair", "Rain Jacket"], 10, 300),
        ("Toys & Games", ["Board Game", "Puzzle 1000pc", "Building Blocks", "Card Game", "RC Car", "Plush Bear", "Chess Set", "Art Kit"], 7, 120),
        ("Clothing", ["Hoodie", "Flannel Shirt", "Wool Socks", "Beanie", "Denim Jacket", "Running Shorts", "Winter Gloves", "Graphic Tee"], 9, 140)
    ];

    private static readonly string[] Adjectives = ["Classic", "Pro", "Mini", "Deluxe", "Eco", "Ultra", "Everyday", "Premium"];

    public static Database CreateDemo(int customers = 5_000, int products = 400, int orders = 50_000)
    {
        var db = new Database();
        db.ExecuteScript(Schema);
        var rng = new Random(2026);

        var customerTable = db.GetTable("customers");
        for (int id = 1; id <= customers; id++)
        {
            string first = Pick(rng, FirstNames), last = Pick(rng, LastNames);
            var (city, state) = Pick(rng, Cities);
            string joined = new DateOnly(2019, 1, 1).AddDays(rng.Next(0, 6 * 365)).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            customerTable.Insert([(long)id, $"{first} {last}", $"{first.ToLowerInvariant()}.{last.ToLowerInvariant()}{id}@example.com", city, state, joined]);
        }

        var productTable = db.GetTable("products");
        var prices = new double[products + 1];
        for (int id = 1; id <= products; id++)
        {
            var (category, nouns, min, max) = Catalog[(id - 1) % Catalog.Length];
            string name = $"{Pick(rng, Adjectives)} {Pick(rng, nouns)}";
            double price = Math.Round(min + rng.NextDouble() * (max - min), 0) - 0.01;
            prices[id] = price;
            productTable.Insert([(long)id, name, category, price]);
        }

        // About a third of orders come from the first 1,000 customers (the "regulars"), like a real store.
        var orderTable = db.GetTable("orders");
        var itemTable = db.GetTable("order_items");
        string[] statuses = ["delivered", "delivered", "delivered", "delivered", "shipped", "processing", "cancelled", "returned"];
        long itemId = 1;
        var start = new DateOnly(2023, 1, 1);
        for (int id = 1; id <= orders; id++)
        {
            int regulars = Math.Max(1, customers / 5);
            int customer = rng.NextDouble() < 0.3 ? rng.Next(1, regulars + 1) : rng.Next(1, customers + 1);
            string date = start.AddDays(rng.Next(0, 3 * 365 + 330)).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

            int lines = 1 + (int)(Math.Pow(rng.NextDouble(), 2) * 4);
            double total = 0;
            for (int i = 0; i < lines; i++)
            {
                int product = rng.Next(1, products + 1);
                int qty = rng.NextDouble() < 0.8 ? 1 : rng.Next(2, 5);
                itemTable.Insert([itemId++, (long)id, (long)product, (long)qty, prices[product]]);
                total += qty * prices[product];
            }
            orderTable.Insert([(long)id, (long)customer, date, Pick(rng, statuses), Math.Round(total, 2)]);
        }
        return db;
    }

    private static T Pick<T>(Random rng, T[] items) => items[rng.Next(items.Length)];
}
