# _PureDIProjectName_

A class library that provides its dependencies through a [Pure.DI](https://github.com/DevTeam/Pure.DI) composition.

## Using the library

The composition is packed into the package as a source file, so it is compiled in the consuming project. Pure.DI is
a compile-time generator and is not a dependency of this package, so the consumer refers to Pure.DI itself:

```shell
dotnet add package Pure.DI
```

The composition is declared with `CompositionKind.Global`, so its bindings are shared with every other composition in
the consuming project and can be extended there:

```c#
DI.Setup("AppComposition")
    .Root<App>("Root");
```

## Changing the composition

The bindings are declared in `$(CompositionName).cs`. Add a `Bind()` call there for each abstraction the library
exposes, then run `dotnet build` and fix the first Pure.DI diagnostic before continuing.
