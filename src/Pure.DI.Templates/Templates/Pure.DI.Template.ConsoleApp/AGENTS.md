<!-- Pure.DI agent instructions: begin -->
## Pure.DI in this project

This project uses the Pure.DI compile-time dependency injection generator. When changing a composition, binding, root, lifetime, tag, or factory, use the `pure-di` skill and follow the Pure.DI version referenced by the project.

Prefer explicit bindings for abstractions in application code. Add a named `Root<T>` for each intended entry point; do not replace the composition with a runtime service locator. After changing the graph, run `dotnet build` and fix the first Pure.DI diagnostic before continuing.

When the project also uses AI.Assist, `Hint.AiAssist, "On"` writes the compositions of the project to `di.ndjson` in the work directory of its code map, so a tool reads the graph instead of the generated code. It is off by default and never changes the generated composition; read the file rather than editing it, because the next build replaces it whole.

Project-specific instructions in this repository still apply.
<!-- Pure.DI agent instructions: end -->
