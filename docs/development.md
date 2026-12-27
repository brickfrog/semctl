# Development

```sh
dotnet build
dotnet test                                         # Expecto + FsCheck
dotnet run --project tests/Semctl.Tests -- --summary   # same tests, Expecto's own runner
dotnet run --project src/Semctl.Cli -- info <path>
dotnet tool restore && dotnet fantomas src tests    # format
dotnet pack src/Semctl.Cli -c Release -o artifacts && dotnet tool install -g semctl --add-source ./artifacts
```

CI (`.github/workflows/ci.yml`) checks formatting, then builds and tests on Linux, Windows and macOS. A further job
runs the suite against a pinned clone of the sample model below.
Set `SEMCTL_BPA_RULES=<file>[:<file>...]` to run BPA rule files (e.g. from TabularEditor/BestPracticeRules)
in a test that reports how many rules are supported. (This is a test setting; `sm bpa` itself reads
`SM_BPA_RULES`, which the CLI tests hide, along with `HOME`, `XDG_CONFIG_HOME` and `APPDATA`.) It runs against `SEMCTL_SAMPLE_MODEL` if that is set,
otherwise against a fixture.

Set `SEMCTL_XMLA_SERVER` and `SEMCTL_XMLA_DATABASE` (with credentials in the `SM_XMLA_*` variables) to also run
read-only tests against a real server; see `docs/xmla-manual-test.md`. The CLI tests never see real credentials,
and fail if a command that should be offline asks for a connection.

Set `SEMCTL_SAMPLE_MODEL=<path>` to also run a round-trip test against a real model, such as a clone of
[TabularEditor/spaceparts-analytics](https://github.com/TabularEditor/spaceparts-analytics).

Releases: push a tag such as `v0.2.0`. `.github/workflows/release.yml` then:
- runs the tests
- builds the self-contained single-file binaries and the tool package, stamped with the tag's version
  (`-p:Version=0.2.0`; `Directory.Build.props` holds the default for local builds)
- attaches them all to a GitHub release

`sm --version` prints that version. The `+<commit>` suffix .NET adds to the informational version is left out.
To build a binary locally:

```sh
dotnet publish src/Semctl.Cli -c Release -r linux-x64 --self-contained -p:PublishSingleFile=true -o publish
```

Single-file binaries are compressed and not trimmed, because TOM relies on reflection. They leave out MSAL's native
sign-in broker, which sm never uses (it signs in with a token, a service principal or a device code, all in
managed code), and the optional `msasxpress.dll` transport compression on Windows.

## Project layout

- `src/Semctl.Core` holds the model logic and never prints anything. Commands return typed results and
  `SemctlError` values. `SaveGate.fs` checks edits for new errors. `ModelIO.fs` uses `SaveJournal.fs` to
  undo file changes when an in-place save or export fails.
- `src/Semctl.Xmla` handles live connections. XMLA calls go through `IXmlaConnector` / `IXmlaSession`
  (`Session.fs`), implemented by `Live.fs` and replaced with fakes in tests. `Remote.fs` uses these interfaces
  and `Credentials.fs` reads the `SM_XMLA_*` variables. `SchemaCheckLiveSql.fs` connects
  to SQL Server for schema checks. `Failures.fs` scrubs secrets from client-library errors.
- `src/Semctl.Scripting` compiles C# scripts against the model in memory using Roslyn.
- `src/Semctl.Cli` references all three projects and handles argument parsing (Argu) and text/JSON rendering.
  - `Output.fs` holds the JSON helpers.
  - `Common.fs` holds exit codes, `Outcome`, `Ctx` and argument helpers.
  - `Staging.fs` tracks unsaved model and report edits for `sm interactive` and `sm mcp`.
  - `CommandInputs.fs` records local inputs for a single run. Watchable commands pass their model and all
    destinations to `Watch.command`. Use `inputs.Resolve` when loading the model and register files and
    directories as the loaders encounter them, before reading them. This lets a watch recover from missing
    inputs and follow new references on the next run.
  - `ReportOutput.fs` checks destinations for reports, text exports and session logs. Call
    `ReportOutput.checkInputs` before the first write. Commands with only explicit inputs can use
    `ReportOutput.check`. Watch mode uses the same directory rules and excludes the declared destinations.
  - `Commands/<Name>Command.fs` holds one command each: its `summary`, `Args`, renderers and `run`.

To add a command:
1. Write the logic in Core, with tests.
2. Add `src/Semctl.Cli/Commands/<Name>Command.fs`, following an existing command.
3. Add it to `Semctl.Cli.fsproj`, before `Args.fs`.
4. Add a case to `CliArgs` in `Args.fs`, plus its usage line (`<Name>Command.summary`).
5. Add a dispatch line in `App.fs`.
6. Put its CLI tests in `tests/Semctl.Tests/<Name>CommandTests.fs`, using `CliHarness` (`semctl`, `json`,
   `project`).

## The DAX parser (`Semctl.Core`)

The local DAX engine uses three parser modules that work independently of a model.

- `DaxAst` is the tree. Every node carries the span (offset and length) of its source text. Names are unresolved,
  exactly as written: `Sales` (a table, a variable or a parameter), `'Sales'`, `Sales[Amount]` (a column or a
  measure), `[Amount]`. Parentheses the source had are kept as nodes, so a tree's shape is the source's grouping.
- `DaxParser` reads text into it and never throws:

  ```fsharp
  DaxParser.parseExpression "CALCULATE ( [Total], 'Date'[Year] = 2024 )"   // Result<Expr, ParseError list>
  DaxParser.parseFunction   "(amount: NUMERIC, rate = 0.1) => amount * rate" // Result<FunctionDef, ...>
  DaxParser.parseQuery      "DEFINE MEASURE Sales[X] = 1 EVALUATE Sales ORDER BY [X] DESC"
  DaxParser.parse           text    // whichever of the three the text is
  ```

  Each has a `...With { Semicolons = true }` form for DAX that separates arguments with `;` and writes decimals
  with `,`. An error has its offset, length, line, column and a message that says what to fix:
  `1:18: expected ')' to close the '(' at 1:4, found the end of the text`.
- `DaxPrinter` writes a tree back as minimal one-line DAX (`Format` remains the formatter). Parsing what it prints
  gives the same tree.

Operator precedence, loosest first: `||`; `&&`; `NOT`; `=` `==` `<>` `<` `<=` `>` `>=` `IN`; `&`; `+` `-`; `*` `/`;
the sign; `^`. Operators of one level group left to right. This is Microsoft's
[operator precedence table](https://learn.microsoft.com/en-us/dax/dax-operator-reference), with `&&` and `||`
placed as the [DAX Guide](https://dax.guide/operators/) places them. `NOT` is always a prefix operator, never a
function: `NOT (a) = b` is `NOT ((a) = b)`. The two sources disagree about `IN` (Microsoft lists it with the
comparisons, the DAX Guide above `^`); the parser follows Microsoft.

Expressions may nest 256 levels deep, including the innermost expression. A literal in 255 pairs of
parentheses fits. A thread with little stack space can hit the stack guard earlier. A tree is at most
`DaxParser.maxDepth` (500) levels deep, which also caps an unparenthesised chain of one operator at 499 operators.
Anything deeper is an error, not a tree.

Things worth knowing when using the tree:

- A keyword argument (`DESC`, `MONTH`, `BOTH`, `INTEGER`) is an ordinary `Identifier`: without the function's
  signature it cannot be told from a table or variable of that name. The `Keyword` pattern reads one in upper case.
  Several keywords side by side (`ASC BLANKS LAST`) are one `Words` node.
- An argument left out (`RANKX ( T, [m], , DESC )`) is an `Omitted` node. `F()` has no arguments.
- A bare `TRUE` is a literal, `TRUE()` a call.
- `DaxAst.references` lists the names an expression refers to, leaving out the VARs in scope. A test checks it
  against `Deps` for every expression, and names every reason the two may differ.

## The DAX conformance corpus

`tests/conformance` is a corpus of small DAX queries with the results a real engine gives, each taken from a
published source (the DAX reference, DAX Guide, SQLBI) and saying which: its format and rules are in
[`tests/conformance/README.md`](../tests/conformance/README.md). It is the independent check on the local DAX
engine: no expected value came from running or reading an engine. **It has not been confirmed against a server
yet**; many cases are worked out by hand from documented rules, and some are marked uncertain.

- `tests/Semctl.Tests/Conformance.fs` reads and checks the corpus, and runs any engine against a case:

  ```fsharp
  Conformance.run : (Database -> DataStore -> string -> Result<QueryResult list, SemctlError>) -> Case -> Outcome
  // Outcome: Pass | Fail of Mismatch (a value-level diff) | NotSupported of reason | Error of message
  ```

- `dotnet test` checks every case file (the model builds, the rows are a valid fixture, the query parses, the
  expectation is well-formed) and that every model embeds its rows exactly. The `conformance (engine)` tests
  run the queries locally. `tests/conformance/engine-baseline.tsv` records known outcomes by case and kind.
  A change of kind fails the test, including an unexpected pass. Remove a baseline entry once the case passes.
  Set `SEMCTL_CONFORMANCE_REPORT` to a fresh file path to append the actual outcomes and reasons as TSV.
- To check incremental filtering and grouped aggregation against full recomputation, use the Expecto runner.
  It prints the comparison counts and fails on any mismatch.

  ```sh
  SEMCTL_CHECK_INCREMENTAL=1 dotnet run --project tests/Semctl.Tests -c Release -- --no-spinner
  ```
- `QueryResult.compare` (`Semctl.Core`) is the comparison: columns by name, rows as a multiset unless ordered,
  doubles within a tolerance, int64 and decimal exactly, and differences of type (`1` against `1.0`, a column
  declared `double` instead of `decimal`) reported apart from differences of value. `QueryResult.ofJson` reads
  the `sm query --json` shape back.
- To run the corpus against a real server (it deploys scratch databases named `semctl-conformance-*`):

  ```sh
  SEMCTL_XMLA_SERVER='powerbi://api.powerbi.com/v1.0/myorg/<workspace>' \
    dotnet run --project tests/Semctl.Tests -c Release -- conformance-server --out ./conformance-report
  ```

  See `docs/xmla-manual-test.md`, section G. `python3 tests/conformance/check-quotes.py` checks every quoted
  source line against its page (the only part that uses the network, and only when you run it).

## Prior art

- [Tabular Editor 2](https://github.com/TabularEditor/TabularEditor) (MIT) is the inspiration and the reference
  for TOM behaviour; for example, the Power BI compatibility-mode heuristic follows its
  `PowerBiCompatibilityModeHelper`. `bpa` follows its Best Practice Analyzer: the rule format, scopes, ignore
  annotations and the TOMWrapper names that rules use. Its DAX token codes are ported from TE2's lexer.
- semctl is independent of Tabular Editor ApS and its commercial Tabular Editor 3 and `te` CLI.
