# blood-dotnet

Compile Blood to managed .NET assemblies using Blood's own frontend and BIR. The backend emits CIL directly with Mono.Cecil; it does not translate Blood to C# or call a C ABI.

This is an experimental compiler backend. The checked path covers a growing subset of Blood and is not yet a drop-in replacement for the native LLVM toolchain.

## Architecture

```text
Blood source
  -> Blood native frontend (parse, resolve, type check, ownership, derives)
  -> Blood linker (verified BIR)
  -> blood.dotnet.1 exchange file
  -> blood-dotnet CIL emitter
  -> managed .NET DLL
```

The frontend extension lives in `compiler/drive/dotnet.blood`. It links the selected entry with the native linker and serializes the verified BIR module. The C# emitter reads that wire format and writes a .NET assembly directly. The generated assembly contains ordinary CLR methods and value types, plus a reference to the managed `Blood.Runtime.dll` support library.

The checked build has no fallback parser. If Blood's native checker or derive engine rejects a program, compilation stops.

## Build

Prerequisites:

- .NET 10 SDK
- A Blood compiler built from the same checkout as the frontend extension

From the repository root:

```sh
dotnet build tools/blood-dotnet/Blood.Dotnet.csproj -c Release
blood load --stage-only .
blood build --dev blood.drive.dotnet_main -o .tools/blood-frontend.exe
```

On Linux and macOS, omit `.exe`.

Build a program and run the emitted DLL:

```sh
blood-dotnet build tools/blood-dotnet/tests/integration/hello.blood \
  --blood .tools/blood-frontend.exe \
  -o out/hello.dll
dotnet out/hello.dll
```

`build` writes the generated DLL, a `*.runtimeconfig.json`, `Blood.Runtime.dll`, and any `--reference` assemblies beside the output.

## Checked self-test

```sh
blood-dotnet selftest --blood .tools/blood-frontend.exe
```

The native-frontend self-test covers:

- `@derive` expansion through Blood's derive engine
- mutable flow and enum pattern matching
- `defer` cleanup markers
- little-endian 32-bit and 64-bit reads from a byte slice and a fallible entry point
- managed delegate bindings into Blood function parameters
- loading a generated Blood library from a .NET host
- rejection of a use-after-move program by Blood's checker

## Using managed code

The current checked path binds .NET static methods to Blood function parameters:

```blood
namespace checked_interop

pub fn execute(absolute: i32 -> i32, print_number: i32 -> ()) -> u8 {
    let total = absolute(-20) + 22
    print_number(total)
    if total == 42 { 0 } else { 1 }
}
```

```sh
blood-dotnet run tools/blood-dotnet/tests/checked/interop.blood \
  --blood .tools/blood-frontend.exe \
  --entry checked_interop.execute \
  --bind absolute=System.Math.Abs \
  --bind print_number=System.Console.WriteLine
```

Use `--reference path/to/Library.dll` for a method in another managed assembly. Bind only trusted code. Blood checks the callback signature; it cannot inspect the bound implementation.

The commands above show `blood-dotnet` as a shorthand. From an unpacked source checkout, invoke `tools/blood-dotnet/bin/Release/net10.0/blood-dotnet` (`.exe` on Windows) or add that directory to `PATH`.

The emitter also turns restricted generic parameters into managed delegates. Direct dotted .NET calls in Blood source were prototyped in the earlier standalone compiler, but are not wired into the native-frontend path yet.

## Library output

A non-`main` entry produces a library with no CLR entry point:

```sh
blood-dotnet build tools/blood-dotnet/tests/checked/interop.blood \
  --blood .tools/blood-frontend.exe \
  --entry checked_interop.add \
  -o out/add.dll
```

C# can reference the generated DLL and call `Blood.Generated.Program.add(22, 20)` directly.

## Current scope

The native-frontend path currently supports scalar arithmetic, control flow, loops, direct calls, closures, mutable places, structs, tuples, tagged enums, pattern matches, and selected string/buffer operations present in the checked fixtures.

The emitter rejects BIR operations or types it cannot represent safely. Remaining gaps include broad standard-library native intrinsics, direct source-level .NET calls, full codec/derive coverage, and full Blood package test execution on the managed backend. The native LLVM compiler remains the reference for complete Blood semantics and ecosystem coverage.

## Layout

- `BirModule.cs` and `BirScalars.cs` — BIR wire reader and scalar lowering
- `BirCompiler.cs` — type/function declarations and entry point
- `BirCompiler.Body.cs` — instruction and terminator lowering
- `BirDelegates.cs` — managed delegate signatures and `--bind`
- `runtime/` — `Blood.Runtime.dll` support types
- `tests/checked/` — native-frontend fixtures
- `SelfTest.cs` — checked end-to-end gate
- `ManagedCompiler*.cs`, `Lexer.cs`, `Parser.cs`, `Ast.cs`, `PackageResolver.cs` — earlier standalone prototype, excluded from the current project build
