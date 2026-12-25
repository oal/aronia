---
status: amended by ADR-0036 (SQLite as a second storage provider)
---
# Npgsql with explicit SQL, no ORM in the core

The core uses Npgsql with hand-written SQL and source-generated row mappers. The storage design depends on
Postgres-specific features: JSONB, ltree, keyset pagination, `SKIP LOCKED`, `LISTEN/NOTIFY`, expression indexes,
template databases. The hot read path must be one or two predictable queries. An ORM would hide exactly the
things we tune. A query generator like sqlc shows the opposite failure (no recursive CTEs, stubbed functions, CASE-ladder sorting),
so the SQL lives in C# where it can be composed when needed.

## Consequences

- SQL is covered by integration tests against real Postgres, not by compile-time checks.
- Host apps can still use EF Core for their own tables, beside Aronia's schema. Since 2026-12-08
  `Aronia.EntityFrameworkCore` lets such a DbContext read published documents in the same statements, read-only, through
  the read model's field expressions (`DocumentSql`), which makes those expressions and the columns it reads a contract
  between the two packages (released together; [10](../spec/10-platform.md#ef-core-beside-aronia)). The core still has no ORM.

## Amendment (ADR 0036)

There are two storage providers: `Aronia.Postgres` as above, and `Aronia.Sqlite` with SQL of its own. Each is explicit SQL written for
its database. Nothing is generated, and nothing is shared that would hold either back.

## Since 2026-12-25

The bridge is three packages, one for what both storages share and one for each, and it reads a SQLite site too, through
the expressions of `Aronia.Sqlite`'s `DocumentSql`, which are a contract between those packages as Postgres's are
([10](../spec/10-platform.md#on-sqlite-storage)). The core still has no ORM.
