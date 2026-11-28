# ChaseDB

A SQL database I'm building from scratch in C#: tokenizer, parser, query planner, B+ tree indexes and joins. No database libraries, just the engine.

**Try it live:** https://chase-mulder.github.io/chasedb/

The playground runs the real engine in your browser with Blazor WebAssembly. A guided tour runs a query against 50,000 orders, builds an index, then runs the query again. The engine goes from examining **50,000 rows to 6**, and the page shows the exact path the lookup took through the B+ tree.

## What it supports

- `CREATE TABLE` with `INT`, `DECIMAL` and `TEXT` columns, `PRIMARY KEY` and `NOT NULL`
- `INSERT`, `UPDATE` and `DELETE` (all-or-nothing, with indexes kept in sync)
- `SELECT` with `WHERE`, `INNER JOIN`, `GROUP BY`, `HAVING`, `ORDER BY`, `LIMIT` and `DISTINCT`
- Aggregates: `COUNT`, `SUM`, `AVG`, `MIN`, `MAX`
- Operators: `AND`, `OR`, `NOT`, `LIKE`, `IN`, `BETWEEN`, `IS NULL` and arithmetic
- Functions: `UPPER`, `LOWER`, `LENGTH`, `ROUND`, `ABS`, `COALESCE`, `SUBSTR`
- `CREATE [UNIQUE] INDEX` and `DROP INDEX`, backed by a B+ tree
- `EXPLAIN` to see the plan the engine chose, with actual row counts at every step

## How a query runs

```
SQL text ──► Lexer ──► Parser ──► Planner ──► Executor ──► rows
           (tokens)  (syntax tree) (access paths,  (filter, join, group,
                                    join strategy)  sort, project, limit)
```

| Stage | File | What it does |
|---|---|---|
| Lexer | `Lexer.cs` | Turns text into tokens: keywords, names, numbers, strings and symbols |
| Parser | `Parser.cs` | Hand-written recursive-descent parser that builds a syntax tree (`Ast.cs`) |
| Binder | `Scope.cs` | Resolves every column name to a fixed position in the row, once per query |
| Planner | `AccessPath.cs` | Picks a **Seq Scan**, an **Index Seek** (`col = x`) or an **Index Range Scan** (`col > x AND col <= y`) |
| Joins | `Database.Select.cs` | **Index Nested Loop** when the joined table has an index, otherwise **Hash Join**, otherwise **Nested Loop** |
| Executor | `Database.Select.cs`, `Evaluator.cs` | WHERE → GROUP BY → HAVING → ORDER BY → SELECT list → DISTINCT → LIMIT, with SQL-style NULL logic |
| Index | `BPlusTree.cs` | B+ tree with 64 keys per node and linked leaves for range scans. 50,000 rows fit in 3 levels |

## Project layout

```
src/ChaseDB.Engine/       the database engine (no dependencies)
src/ChaseDB.Playground/   Blazor WebAssembly site that runs the engine in the browser
tests/ChaseDB.Tests/      test suite (plain console runner, no packages needed)
```

## Run it locally

Requires the .NET 10 SDK.

```
dotnet run --project tests/ChaseDB.Tests        # run the tests
dotnet run --project src/ChaseDB.Playground     # run the playground locally
```

Or open `ChaseDB.slnx` in Visual Studio.

Every push to `main` runs the tests and deploys the playground to GitHub Pages.

## What's next

- Store tables in fixed-size pages on disk instead of in memory
- Transactions and crash recovery with a write-ahead log
- Stored procedures
- Concurrent writers with locking (and a deadlock demo)
- A REST API in front of the engine
- Benchmarks against SQLite

The demo store data is randomly generated, and the people in it are made up.
