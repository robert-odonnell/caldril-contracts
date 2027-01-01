# caldril-contracts

The declared contracts between Caldril's compilers, its VM and its hosts. Each file here is the one
source its copies are generated from, so the compilers and the VM cannot disagree about an
intrinsic or a service. The meaning of each contract is specified in caldril-system, chapter 60 of the
specification (`04-intrinsic-contract.html`, `05-world-service-protocols.html`). caldril-system mounts this
repository at `components/caldril-contracts`.

| Path | What it is |
|---|---|
| `intrinsics.json` | The intrinsic table: each intrinsic's id, name, lifecycle and surface, machine arity, signature, required grant, cost and handler. Hand-edited. |
| `IntrinsicLifecycle.json` | The lifecycle ledger the compiler tests read, generated from the table. |
| `services/*.json` | The world-service contracts (console, fs, clock, args): kind, version, error codes and each operation's number, rights and fields, and whether it waits. |
| `services/service-contract.schema.json` | The published schema for a service contract, for editors and third-party tooling. |
| `tools/Caldril.ServiceGen` | `caldril-servicegen`: validates service contracts and generates bindings from them. |

## The intrinsic table

`intrinsics.json` is edited by hand; nothing here reads it. caldril-system's `rl run intrinsics.generate`
writes its copies: the VM's catalogue and dispatch, the assembler's catalogue, the ledger above
and the TypeScript profile's String members.
`rl run intrinsics.check` fails when a copy differs from the table.

## Service contracts and caldril-servicegen

The generator is a tool rather than a test, so a host in another runtime can validate and generate
from contracts of its own:

```sh
# Validate every contract in a directory.
dotnet run --project tools/Caldril.ServiceGen -- --contracts services

# Generate the C++ constants and the .NET bindings; --check reports stale files instead.
dotnet run --project tools/Caldril.ServiceGen -- --contracts services \
  --header services.h --csharp Services [--check]
```

For a host-defined service, add `--embedding <directory>` to generate a TypeScript client
and a C header. For example, a service named `catalog` generates `catalog.ts` and `catalog.h`.
Include the header with the Caldril embedding SDK. Use `caldril_bind_catalog` with a C
callback table or a C++17 object for scalar fields. In either language,
`caldril_service_catalog` takes a raw dispatcher that can also handle records. Lists are
unsupported in this mode. Use `--check` to verify that checked-in clients still match.

Kinds 1 through 15 belong to Caldril's own contracts; 16 upward belong to whichever host defines
them. A field's type is a scalar (`i32`, `i64`, `f32`, `f64`, `string`, `bytes`), a record the
contract declares, or a list of either.

caldril-system's compiler tests hold the bindings it checks in (`include/caldril/services.h` and
`hosting/dotnet/Caldril.Hosting/Services` in caldril-vm) to these contracts.
