# Order Management - Functional Facade Demo

This runnable example shows the `SharpCoreDB.Functional` facade over a normal embedded SharpCoreDB
database:

- `InsertAsync` / `UpdateAsync` / `DeleteAsync` returning `Fin<Unit>`
- `GetByIdAsync` returning `Option<T>` (present `Some` / missing `None`)
- `QueryAsync` returning an immutable `Seq<T>` with `Filter`
- `CountAsync` with a parameterised predicate
- Functional SQL keywords: `OPTIONALLY FROM`, `IS SOME`, `IS NONE` and `UNWRAP ... DEFAULT`

## Run

```bash
cd Examples/Functional/OrderManagement.FunctionalDemo
dotnet run
```

The demo creates a temporary database under the system temp folder, prints each step, then disposes the
database and removes the temporary files. It needs no server or external service.

## Expected output

The run prints the inserted orders, the optional lookup for order 1 and missing order 999, the confirmed
order, the filtered `Seq<T>` result, the `IS SOME` / `IS NONE` Functional SQL queries, the count, the
delete result and the final remaining order count.

## Related documentation

- [SharpCoreDB.Functional practical guide](../../../docs/functional/FUNCTIONAL_GUIDE.md)
- [SharpCoreDB.Functional README](../../../src/SharpCoreDB.Functional/README.md)
- [Functional null safety](../../../docs/FUNCTIONAL_NULL_SAFETY.md)
