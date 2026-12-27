# Typed reads in process

- Typed reads in process (M19-A, `src/Aronia.Core/Reading`, [07](../../../docs/spec/07-frontend.md#reading)): `SiteReaders` →
  `SiteReader`/`SiteQuery` call `QueryEngine` and nothing else; `ReadModel` turns includes into the engine's `Selection` and
  its answers into model instances. `ReadScopes` is the one place that says what a token or a visitor's groups read; the
  Query API's endpoints use it too. The generated readers learn what a read included from an ambient `ReadLevel`
  (`FieldJson.Read`, thread-static, synchronous reads only): a new field kind that resolves something needs its case in
  `FieldJson`, in `ReadModel.Follow` and in `ResolvedValueTests`. What a read fills in stays out of equality and of what
  `ToFields` writes. While a schema plan is pending keys are translated both ways (`ReadModel.ReadKey`, `Upgrade`).
  `TypedReadTests` compares with REST for the same selection: extend it with any new read.
