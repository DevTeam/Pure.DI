---
name: pure-di
description: Implement or fix dependency injection with Pure.DI in a .NET project, including bindings, roots, lifetimes, tags, factories, scopes, and Pure.DI generator diagnostics. Use when the project references Pure.DI or the user asks to add it.
---

# Work with Pure.DI

Inspect the project's `PackageReference` and existing `DI.Setup` before changing its composition. Preserve the project's Pure.DI version and established composition style. Pure.DI generates object creation code at compile time; generated members may not exist in source files before a build.

For ordinary bindings and roots, read [bindings and roots](references/bindings.md). Read [lifetimes](references/lifetimes.md) when changing sharing, scopes, factories, or disposal. Read [diagnostics](references/diagnostics.md) when compilation reports a Pure.DI diagnostic.

Implement the smallest graph change that satisfies the request. Run `dotnet build` for the affected project. If it fails, address the first relevant C# or Pure.DI diagnostic and rebuild. Do not suppress diagnostics to make a broken graph compile.

## Facts for an assistant

When the project also uses AI.Assist, `Hint.AiAssist` (`On`, off by default) makes the generator write the compositions of the project to `di.ndjson` in the work directory of the map, so a tool reads the graph instead of the generated code. Turn it on only when the facts are wanted: the composition code itself does not change, and the file is a report of the last build. A reader in AI.Assist accepts the file only when its `meta` line names the assembly of the project and schema `1`; a refusal is reported as a diagnostic of the map and never breaks the build. Do not edit `di.ndjson` — it is overwritten whole by the next build.
