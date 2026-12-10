# SharpCoreDB.AotProbe

A small console program that proves the persisted contract survives a **native-AOT** deployment — the shape the embedded
engine and the gRPC server ship as. It is not a unit test: it creates a database, writes to it, closes it, reopens it
through a second handle and asserts everything came back. The project sets
`JsonSerializerIsReflectionEnabledByDefault=false`, so a plain `dotnet run` **also** refuses the reflection JSON resolver —
the same constraint a publish applies.

What it checks, on **both** storage layouts:

| Check | Why it is here |
|---|---|
| two `CHECK` constraints after a reopen | the table directory has no slot for a table-level CHECK; it travels in the catalog |
| the view after a reopen | views lived in a process-wide registry once and were lost on the next handle |
| `create_table_script` round-trips the checks | the metadata contract a studio reads |
| a violating insert is rejected | enforcement, not just storage |
| a declared index is reported | the definition persists in the catalog |
| a column-`UNIQUE` constraint rejects a duplicate after a reopen | the constraint list persists in the catalog |
| a declared `UNIQUE` index rejects a duplicate after a reopen | single-file storage has no index objects; it enforces the column list |
| `Login` works after a reopen | the user store (`users.json` / the `sys:users` block) reads back |
| the query plan serializes | `QueryPlan.ToJson` goes through the source-generated metadata |

## Running it

From the repository root:

```powershell
# JIT, but with the reflection resolver disabled — the same code path a publish uses
dotnet run --project tests/SharpCoreDB.AotProbe -c Release

# A real native-AOT publish (needs the C++ build tools of the platform)
dotnet publish tests/SharpCoreDB.AotProbe -c Release -r win-x64 -p:PublishAot=true -p:StripSymbols=true
.\tests\SharpCoreDB.AotProbe\bin\Release\net11.0\win-x64\publish\SharpCoreDB.AotProbe.exe
```

Both print one `ok`/`FAIL` line per check and end with
`PASS: catalog, user store and query plan survive native AOT`; the exit code is `0` on success.

## Why it is not in `SharpCoreDB.CI.slnf`

The publish needs the platform's native toolchain (ILCompiler plus the C++ build tools), which the CI agents do not carry.
The project is therefore a manual gate, run before a release and after any change to persistence, the catalog or the JSON
contexts. `dotnet publish` with `PublishAot=true` is also where **IL2026/IL3050** appear, so it is the only place the
"no reflection" claim is actually measured — it is how the two `QueryPlan.ToJson` warnings were found and fixed.
