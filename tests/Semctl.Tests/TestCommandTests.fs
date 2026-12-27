/// `sm test`, through the real CLI entry point: suites run offline over fixture data (the
/// harness fails a test if the command asks for a connection), and on a fake server.
module Semctl.Tests.TestCommandTests

open System
open System.IO
open System.Text.Json
open System.Xml.Linq
open Expecto
open Microsoft.AnalysisServices.Tabular
open Semctl
open Semctl.Xmla
open Semctl.Tests.Fixtures
open Semctl.Tests.CliHarness
open Semctl.Tests.EngineHelpers
open Semctl.Tests.XmlaFakes
open Semctl.Cli.Common

/// The star model with a measure the local engine refuses.
let private model = {
    star with
        Measures = star.Measures @ [ "Sales", "Label", "PATHITEM ( \"a|b\", 1 )" ]
}

/// A test model as model.bim in a temp folder, with its data as a fixture directory `data`.
let private setupWith (m: TestModel) =
    let t = new TempDir()
    let db, store = build m
    let path = t.Combine "model.bim"
    File.WriteAllText(path, JsonSerializer.SerializeDatabase db)
    let dir = t.Combine "data"
    Directory.CreateDirectory dir |> ignore

    for table in store.Tables do
        use writer =
            new StreamWriter(Path.Combine(dir, FixtureName.encode table.Name + ".csv"))

        Fixture.writeCsv writer table

    t, path

let private setup () = setupWith model

/// Write a suite to the model's `.sm-tests`.
let private suite (t: TempDir) (name: string) (yaml: string) =
    let path = t.Combine(".sm-tests", name)
    write path yaml
    path

/// A suite over the fixture next to the model, with these tests.
let private tests (t: TempDir) (yaml: string) =
    suite t "s.test.yaml" ("suite: S\ndata: ../data\ntests:\n" + yaml)

/// (name, outcome) of every test in a JSON report.
let private outcomes (r: Run) =
    let doc = json r

    [
        for s in doc.GetProperty("suites").EnumerateArray() do
            for t in s.GetProperty("tests").EnumerateArray() ->
                t.GetProperty("name").GetString(), t.GetProperty("outcome").GetString()
    ]

/// The JSON of one test in a report.
let private testJson (r: Run) (name: string) (f: JsonElement -> 'T) : 'T =
    let doc = json r

    let found =
        doc.GetProperty("suites").EnumerateArray()
        |> Seq.collect (fun s -> s.GetProperty("tests").EnumerateArray())
        |> Seq.tryFind (fun t -> t.GetProperty("name").GetString() = name)

    match found with
    | Some t -> f t
    | None -> failtestf "no test '%s' in:\n%s" name r.Out

let private message (r: Run) (name: string) =
    testJson r name (fun t -> t.GetProperty("message").GetString())

let private differences (r: Run) (name: string) =
    testJson r name (fun t -> [ for d in t.GetProperty("differences").EnumerateArray() -> d.GetString() ])

let private summary (r: Run) =
    let doc = json r
    let s = doc.GetProperty "testSummary"

    [ "passed"; "failed"; "errored"; "unsupported"; "skipped"; "total" ]
    |> List.map (fun k -> s.GetProperty(k).GetInt32())

let private codes (r: Run) =
    let doc = json r

    [
        for f in doc.GetProperty("findings").EnumerateArray() -> f.GetProperty("code").GetString()
    ]

let private lines (s: string) =
    s.Split('\n') |> Array.filter ((<>) "") |> List.ofArray

/// A fake server holding the star model, answering queries with the local engine over its data.
let private engineServer () =
    let db, store = build star

    let prepared =
        match Engine.prepare db store with
        | Ok p -> p
        | Error e -> failtestf "%s" (SemctlError.message e)

    let server = FakeServer()
    server.Add db

    server.OnQuery <-
        fun dax ->
            match Engine.evaluateQuery prepared dax with
            | Ok results -> results
            | Error e -> raise (XmlaQueryError(SemctlError.message e))

    server

let private remote = $"xmla:{workspace};Test"

[<Tests>]
let tests' =
    testList "CLI test" [
        testCase "an expected not-supported error must also match its message" (fun () ->
            let t, path = setup ()
            use _ = t

            tests
                t
                """  - name: right refusal
    measure: Label
    expect: { error: { code: not-supported, message: pathitem } }
  - name: wrong refusal
    measure: Label
    expect: { error: { code: not-supported, message: ABSENT_FUNCTION } }
"""
            |> ignore

            let r = semctl [ "test"; "run"; path; "--json" ]
            Expect.equal r.Code ExitCode.findings r.Out
            Expect.equal (outcomes r) [ "right refusal", "passed"; "wrong refusal", "failed" ] "both fields checked"
            Expect.stringContains (message r "wrong refusal") "ABSENT_FUNCTION" "expected message"
            Expect.stringContains (message r "wrong refusal") "PATHITEM" "actual message")

        testCase "zero tolerance distinguishes adjacent large integers" (fun () ->
            let t, path = setup ()
            use _ = t

            tests
                t
                """  - name: large integer
    query: EVALUATE ROW ( "Value", 9007199254740992 )
    expect: { Value: { value: 9007199254740993, tolerance_abs: 0 } }
  - name: equal integer
    query: EVALUATE ROW ( "Value", 9007199254740992 )
    expect: { Value: { value: 9007199254740992, tolerance_abs: 0 } }
"""
            |> ignore

            let r = semctl [ "test"; "run"; path; "--json" ]
            Expect.equal (outcomes r) [ "large integer", "failed"; "equal integer", "passed" ] r.Out

            Expect.stringContains
                (message r "large integer")
                "9007199254740992, expected 9007199254740993"
                "the actual mismatch")

        testCase "bounds keep adjacent integers distinct above 2^53" (fun () ->
            let t, path = setup ()
            use _ = t

            tests
                t
                """  - name: too high
    expression: 9007199254740993
    expect: { lte: 9007199254740992 }
  - name: too low
    expression: 9007199254740992
    expect: { gte: 9007199254740993 }
  - name: higher
    expression: 9007199254740993
    expect: { gt: 9007199254740992.0, lte: 9007199254740993 }
  - name: lower
    expression: 9007199254740992
    expect: { lt: 9007199254740993, gte: 9007199254740992 }
"""
            |> ignore

            let r = semctl [ "test"; "run"; path; "--json" ]

            Expect.equal
                (outcomes r)
                [
                    "too high", "failed"
                    "too low", "failed"
                    "higher", "passed"
                    "lower", "passed"
                ]
                r.Out

            Expect.stringContains
                (message r "too high")
                "9007199254740993, expected 9007199254740992 or less"
                "unrounded")

        testCase "a matching snapshot still checks rows, columns and values" (fun () ->
            let t, path = setup ()
            use _ = t

            tests
                t
                """  - name: impossible
    query: EVALUATE ROW("x",1)
    expect: { snapshot: true, rows: 999, columns: [Missing], x: 42 }
"""
            |> ignore

            let snap = semctl [ "test"; "snapshot"; path; "--save" ]
            Expect.equal snap.Code ExitCode.ok snap.Err
            let r = semctl [ "test"; "run"; path; "--json" ]
            Expect.equal (outcomes r) [ "impossible", "failed" ] r.Out
            let detail = differences r "impossible" |> String.concat " "

            for expected in [ "expected 999"; "no column Missing"; "expected 42" ] do
                Expect.stringContains detail expected r.Out)

        testCase "rename changes the saved reference and preserves its matching string literal" (fun () ->
            let t, path =
                setupWith {
                    star with
                        Measures = star.Measures @ [ "Sales", "Label", """IF([Amount] > 0, "Amount", "Other")""" ]
                }

            use _ = t
            let renamed = semctl [ "rename"; path; "[Amount]"; "Revenue"; "--save" ]
            Expect.equal renamed.Code ExitCode.ok renamed.Err

            tests
                t
                """  - name: renamed label
    measure: Label
    expect: Amount
"""
            |> ignore

            Expect.equal (outcomes (semctl [ "test"; "run"; path; "--json" ])) [ "renamed label", "passed" ] "")

        testCase "an end-to-end example: every kind of test on a fixture model" (fun () ->
            let t, path = setup ()
            use _ = t
            write (t.Combine(".sm-tests", "by-country.csv")) "Customer[Country],Amount\nUK,140\nUS,485\n"

            write
                (t.Combine(".sm-tests", "by-color.json"))
                """[ { "Color": "Red", "Units": 12 }, { "Color": "Black", "Units": 1 }, { "Color": null, "Units": 4 }, { "Color": "Blue", "Units": null } ]"""

            tests
                t
                """  - name: total amount
    measure: Amount
    expect: 625
  - name: amount in 2024
    measure: Amount
    filters:
      Date[Year]: 2024
    expect: { value: 525, tolerance: 0.001 }
  - name: orders by year
    matrix:
      - { year: 2023, orders: 1 }
      - { year: 2024, orders: 6 }
    measure: Orders
    filters:
      Date[Year]: "{year}"
    expect: "{orders}"
  - name: average price is sane
    expression: DIVIDE ( [Amount], [Units] )
    expect: { gt: 30, lte: 40 }
  - name: units never exceed amount
    assert: "[Units] <= [Amount]"
  - name: no sales without a customer
    query: EVALUATE FILTER ( Sales, ISBLANK ( RELATED ( Customer[Name] ) ) )
    expect: { empty: true }
  - name: amount by country
    query: |
      EVALUATE SUMMARIZECOLUMNS ( Customer[Country], "Amount", [Amount] )
    expect:
      rows: 2
      columns: [Country, Amount]
      table:
        - { Country: US, Amount: 485 }
        - { Country: UK, Amount: 140 }
  - name: amount by country, from a file
    query: |
      EVALUATE SUMMARIZECOLUMNS ( Customer[Country], "Amount", [Amount] ) ORDER BY Customer[Country]
    expect: { file: by-country.csv }
  - name: units by color, from a JSON file
    query: |
      EVALUATE ADDCOLUMNS ( VALUES ( Product[Color] ), "Units", [Units] )
    expect: { file: by-color.json }
  - name: a one-row query
    query: EVALUATE ROW ( "Units", [Units], "Orders", [Orders], "First", MIN ( 'Date'[Date] ), "Name", "x" )
    expect:
      Units: 17
      Orders: { gte: 1 }
      First: 2023-12-31
      Name: x
  - name: a missing measure is an error
    measure: Nope
    expect: { error: dax-invalid }
  - name: an error raised by the measure
    expression: ERROR ( "too many" )
    expect: { error: { code: dax-error, message: too many } }
"""
            |> ignore

            let r = semctl [ "test"; "run"; path; "--json" ]
            Expect.equal r.Code ExitCode.ok r.Out
            Expect.isTrue (outcomes r |> List.forall (fun (_, o) -> o = "passed")) r.Out
            Expect.equal (summary r) [ 13; 0; 0; 0; 0; 13 ] "summary"
            Expect.equal (codes r) [] "no findings"

            let text = semctl [ "test"; "run"; path ]
            Expect.equal text.Code ExitCode.ok text.Err
            let out = lines text.Out
            Expect.equal out.[1] "  pass         total amount" "a line per test"
            Expect.equal out.[3] "  pass         orders by year [year=2023, orders=1]" "matrix names"
            Expect.stringStarts (List.last out) "13 tests: 13 passed (" "summary")

        testCase "failures say what differs, value by value" (fun () ->
            let t, path = setup ()
            use _ = t

            tests
                t
                """  - name: wrong total
    measure: Amount
    expect: 600
  - name: outside the tolerance
    measure: Amount
    expect: { value: 600, tolerance: 0.01, tolerance_abs: 5 }
  - name: inside the tolerance
    measure: Amount
    expect: { value: 620, tolerance: 0.01 }
  - name: inside the absolute tolerance
    measure: Amount
    tolerance_abs: 5
    expect: 620
  - name: blank is not zero
    expression: BLANK ()
    expect: 0
  - name: bounds
    measure: Units
    expect: { gt: 17, lt: 10 }
  - name: a false assertion
    assert: "[Units] > [Amount]"
  - name: a blank assertion
    assert: BLANK ()
  - name: wrong table
    query: EVALUATE SUMMARIZECOLUMNS ( Customer[Country], "Amount", [Amount] )
    expect:
      table:
        - { Country: US, Amount: 485 }
        - { Country: UK, Amount: 141 }
        - { Country: FR, Amount: 1 }
  - name: wrong order
    query: EVALUATE SUMMARIZECOLUMNS ( Customer[Country], "Amount", [Amount] ) ORDER BY [Amount]
    expect:
      table:
        - { Country: US, Amount: 485 }
        - { Country: UK, Amount: 140 }
  - name: order ignored when asked
    query: EVALUATE SUMMARIZECOLUMNS ( Customer[Country], "Amount", [Amount] ) ORDER BY [Amount]
    expect:
      ordered: false
      table:
        - { Country: US, Amount: 485 }
        - { Country: UK, Amount: 140 }
  - name: shape
    query: EVALUATE VALUES ( Customer[Country] )
    expect: { rows: { gte: 3 }, empty: true, columns: [Country, Amount] }
  - name: several rows
    query: EVALUATE VALUES ( Customer[Country] )
    expect: { Country: US }
  - name: missing column
    query: EVALUATE ROW ( "a", 1 )
    expect: { b: 1 }
  - name: no error
    measure: Amount
    expect: { error: true }
  - name: another error
    measure: Nope
    expect: { error: dax-error }
  - name: a text is not a number
    expression: '"625"'
    expect: 625
"""
            |> ignore

            let r = semctl [ "test"; "run"; path; "--json" ]
            Expect.equal r.Code ExitCode.findings r.Out

            Expect.equal
                (outcomes r |> List.filter (fun (_, o) -> o <> "failed") |> List.map fst)
                [
                    "inside the tolerance"
                    "inside the absolute tolerance"
                    "order ignored when asked"
                ]
                "everything else fails"

            Expect.equal (message r "wrong total") "[Value] is 625, expected 600" "value"

            Expect.equal
                (message r "outside the tolerance")
                "[Value] is 625, expected 600 (tolerance 0.01 or tolerance_abs 5)"
                "tolerance"

            Expect.equal (message r "blank is not zero") "[Value] is BLANK, expected 0" "blank"

            Expect.equal
                (differences r "bounds")
                [
                    "[Value] is 17, expected more than 17"
                    "[Value] is 17, expected less than 10"
                ]
                "bounds"

            Expect.equal (message r "a false assertion") "the assertion is FALSE, not TRUE" "assert"
            Expect.equal (message r "a blank assertion") "the assertion is BLANK, not TRUE" "assert blank"
            let table = differences r "wrong table"
            Expect.contains table "2 rows, expected 3" "row count"

            Expect.isTrue
                (table
                 |> List.exists (fun d -> d.Contains "[Amount]: 140 (int64), expected 141 (int64)"))
                (string table)

            Expect.isTrue (table |> List.exists (fun d -> d.Contains "is missing: [\"FR\", 1]")) (string table)
            Expect.isNonEmpty (differences r "wrong order") "ORDER BY makes the order count"

            Expect.equal
                (differences r "shape")
                [
                    "there is no column Amount (the result has Customer[Country])"
                    "the row count is 2, expected 3 or more"
                    "2 rows, expected none"
                ]
                "shape"

            Expect.stringContains
                (message r "several rows")
                "the result has 2 rows; a column expectation needs exactly one"
                "rows"

            Expect.equal (message r "missing column") "there is no column b (the result has [a])" "column"
            Expect.equal (message r "no error") "expected an error, but the query returned 1 row(s)" "no error"
            Expect.stringStarts (message r "another error") "expected the error 'dax-error', got 'dax-invalid'" "code"
            Expect.equal (message r "a text is not a number") "[Value] is \"625\", expected 625" "text"

            // Each failure is a finding; the text output shows the differences under the test.
            Expect.isTrue (codes r |> List.forall ((=) "TEST_FAIL")) "codes"
            let text = semctl [ "test"; "run"; path; "--filter"; "wrong total" ]
            Expect.equal text.Code ExitCode.findings text.Out

            Expect.equal
                (lines text.Out |> List.skip 1 |> List.take 2)
                [ "  FAIL         wrong total"; "               [Value] is 625, expected 600" ]
                "text")

        testCase "errors, unsupported, pending: each its own outcome" (fun () ->
            let t, path = setup ()
            use _ = t

            tests
                t
                """  - name: passes
    measure: Amount
    expect: 625
  - name: errors
    measure: Nope
    expect: 1
  - name: syntax
    query: EVALUATE (
    expect: { rows: 1 }
  - name: two results
    query: EVALUATE Sales EVALUATE Sales
    expect: { rows: 7 }
  - name: unsupported
    measure: Label
    expect: "625"
  - name: unsupported even when an error is expected
    measure: Label
    expect: { error: true }
  - name: a refusal can be expected by its code
    measure: Label
    expect: { error: not-supported }
  - name: pending
    measure: Amount
    pending: true
  - name: skipped
    measure: Amount
    skip: not yet
    expect: 1
"""
            |> ignore

            let r = semctl [ "test"; "run"; path; "--json" ]
            Expect.equal r.Code ExitCode.findings r.Out

            Expect.equal
                (outcomes r |> List.map snd)
                [
                    "passed"
                    "error"
                    "error"
                    "error"
                    "unsupported"
                    "unsupported"
                    "passed"
                    "skipped"
                    "skipped"
                ]
                "outcomes"

            Expect.equal (summary r) [ 2; 0; 3; 2; 2; 9 ] "summary"
            Expect.equal (testJson r "errors" (fun t -> t.GetProperty("code").GetString())) "dax-invalid" "error code"
            Expect.equal (testJson r "syntax" (fun t -> t.GetProperty("code").GetString())) "dax-syntax" "syntax"
            Expect.stringContains (message r "two results") "2 EVALUATE statements" "one EVALUATE"
            Expect.stringContains (message r "unsupported") "PATHITEM" "the function is named"
            Expect.equal (message r "pending") "pending" "pending"
            Expect.equal (message r "skipped") "not yet" "skip reason"

            let doc = json r
            let root = doc
            Expect.equal (root.GetProperty("command").GetString()) "test run" "command"
            Expect.equal (root.GetProperty("source").GetString()) path "source"
            Expect.equal (root.GetProperty("summary").GetProperty("errors").GetInt32()) 3 "error findings"
            Expect.equal (root.GetProperty("summary").GetProperty("warnings").GetInt32()) 2 "warning findings"

            let finding =
                root.GetProperty("findings").EnumerateArray()
                |> Seq.find (fun f -> f.GetProperty("code").GetString() = "TEST_UNSUPPORTED")

            Expect.equal (finding.GetProperty("severity").GetString()) "warning" "unsupported is a warning"
            Expect.equal (finding.GetProperty("objectType").GetString()) "Test" "objectType"
            Expect.equal (finding.GetProperty("object").GetString()) "unsupported" "object"
            Expect.equal (finding.GetProperty("source").GetString()) "test" "source")

        testCase "unsupported tests don't fail a run by default, do with --strict, and never count as tested" (fun () ->
            let t, path = setup ()
            use _ = t

            tests
                t
                """  - name: passes
    measure: Amount
    tags: [core]
    expect: 625
  - name: unsupported
    measure: Label
    tags: [labels]
    expect: "625"
  - name: pending
    measure: Units
    tags: [labels]
    pending: true
"""
            |> ignore

            let r = semctl [ "test"; "run"; path ]
            Expect.equal r.Code ExitCode.ok r.Out
            Expect.stringContains r.Out "  unsupported  unsupported" "shown"
            Expect.stringContains r.Out "3 tests: 1 passed, 1 unsupported, 1 skipped (" "counted"

            Expect.equal (semctl [ "test"; "run"; path; "--strict" ]).Code ExitCode.findings "--strict"

            Expect.equal
                (semctl [ "test"; "run"; path; "--fail-on"; "warning" ]).Code
                ExitCode.findings
                "--fail-on warning"

            Expect.equal
                (semctl [ "test"; "run"; path; "--fail-on"; "info" ]).Code
                ExitCode.usage
                "--fail-on takes two levels"

            // Nothing passed and nothing failed: the run tested nothing, which is not a pass.
            let none = semctl [ "test"; "run"; path; "--tag"; "labels" ]
            Expect.equal none.Code ExitCode.findings none.Out
            Expect.stringContains none.Err "no test was run to a verdict" "says so"
            let noneJson = semctl [ "test"; "run"; path; "--tag"; "labels"; "--json" ]
            Expect.equal (codes noneJson) [ "TEST_UNSUPPORTED"; "TEST_NONE_RAN" ] "as a finding"

            let nothing = semctl [ "test"; "run"; path; "--filter"; "no such test" ]
            Expect.equal nothing.Code ExitCode.findings "a filter that matches nothing")

        testCase "--filter, --tag and --fail-fast" (fun () ->
            let t, path = setup ()
            use _ = t

            tests
                t
                """  - name: amount
    measure: Amount
    tags: [money]
    expect: 625
  - name: wrong units
    measure: Units
    tags: [counts]
    expect: 1
  - name: orders
    measure: Orders
    tags: [counts, Money]
    expect: 7
"""
            |> ignore

            let names (args: string list) =
                outcomes (semctl ([ "test"; "run"; path; "--json" ] @ args))

            Expect.equal (names [ "--filter"; "AMOUNT" ] |> List.map fst) [ "amount" ] "by name, ignoring case"

            Expect.equal
                (names [ "--filter"; "money" ] |> List.map fst)
                [ "amount"; "orders" ]
                "--filter also matches tags"

            Expect.equal (names [ "--tag"; "counts" ] |> List.map fst) [ "wrong units"; "orders" ] "--tag"

            Expect.equal
                (names [ "--tag"; "counts"; "--filter"; "o,x" ] |> List.map fst)
                [ "wrong units"; "orders" ]
                "both; lists"

            Expect.equal
                (names [ "--fail-fast" ])
                [ "amount", "passed"; "wrong units", "failed"; "orders", "skipped" ]
                "--fail-fast skips what follows")

        testCase "inline tables stand in for fixture files" (fun () ->
            let t, path = setup ()
            use _ = t

            suite
                t
                "inline.test.yaml"
                """tables:
  Sales:
    - { Id: 1, ProductKey: 1, CustomerKey: 1, OrderDate: 2024-01-01, ShipDate: 2024-01-01, Qty: 2, Price: 10 }
    - { Id: 2, ProductKey: 2, CustomerKey: 1, OrderDate: 2024-01-01, ShipDate: 2024-01-01, Qty: 1, Price: 5 }
  Product:
    - { ProductKey: 1, Name: Bike, Color: Red }
    - { ProductKey: 2, Name: Lock, Color: Black }
tests:
  - name: only the inline rows
    measure: Amount
    expect: 25
  - name: by color
    query: EVALUATE SUMMARIZECOLUMNS ( Product[Color], "Amount", [Amount] )
    expect:
      table:
        - { Color: Red, Amount: 20 }
        - { Color: Black, Amount: 5 }
  - name: a table of the test's own
    measure: Amount
    tables:
      Sales:
        - { Id: 1, ProductKey: 1, Qty: 3, Price: 7 }
    expect: 21
  - name: over the fixture directory
    data: ../data
    tables:
      Sales:
        - { Id: 1, ProductKey: 1, CustomerKey: 2, Qty: 1, Price: 1 }
    query: EVALUATE SUMMARIZECOLUMNS ( Customer[Country], "Amount", [Amount] )
    expect:
      table:
        - { Country: UK, Amount: 1 }
"""
            |> ignore

            let r = semctl [ "test"; "run"; path; "--json" ]
            Expect.equal r.Code ExitCode.ok r.Out
            Expect.equal (summary r) [ 4; 0; 0; 0; 0; 4 ] r.Out)

        testCase "fixture problems stop the run, naming the suite's line for inline rows" (fun () ->
            let t, path = setup ()
            use _ = t

            let file =
                suite
                    t
                    "bad.test.yaml"
                    """tables:
  Product:
    - { ProductKey: 1, Name: Bike }
    - { ProductKey: one, Name: Lock }
tests:
  - name: t
    measure: Amount
    expect: 1
"""

            let r = semctl [ "test"; "run"; path; file; "--json" ]
            Expect.equal r.Code ExitCode.input r.Out
            let doc = json r
            let error = doc.GetProperty "error"
            Expect.equal (error.GetProperty("code").GetString()) "invalid-fixture" "code"

            Expect.stringContains
                (error.GetProperty("message").GetString())
                $"{file}:2 (table 'Product', row 2)"
                "where"

            let unknown =
                suite
                    t
                    "unknown.test.yaml"
                    "tables:\n  Nope:\n    - { a: 1 }\ntests:\n  - name: t\n    measure: Amount\n    expect: 1\n"

            let r = semctl [ "test"; "run"; path; unknown ]
            Expect.equal r.Code ExitCode.input r.Err
            Expect.stringContains r.Err $"{unknown}:2 (table 'Nope')" "an unknown table"

            // A fixture directory with errors, or that isn't there.
            write (t.Combine("broken", "Product.csv")) "ProductKey,Name\nx,Bike\n"
            let broken = tests t "  - name: t\n    measure: Amount\n    expect: 1\n"

            let r =
                semctl [ "test"; "run"; path; broken; "--data"; t.Combine "broken"; "--json" ]

            Expect.equal r.Code ExitCode.input r.Out
            Expect.stringContains r.Out "fixture-has-errors" "fixture errors"
            let r = semctl [ "test"; "run"; path; broken; "--data"; t.Combine "nowhere" ]
            Expect.equal r.Code ExitCode.input r.Err)

        testCase "--data replaces the suites' data; a suite with no data at all is an error per test" (fun () ->
            let t, path = setup ()
            use _ = t

            let file =
                suite t "nodata.test.yaml" "tests:\n  - name: t\n    measure: Amount\n    expect: 625\n"

            let r = semctl [ "test"; "run"; path; file; "--json" ]
            Expect.equal r.Code ExitCode.findings r.Out
            Expect.equal (outcomes r) [ "t", "error" ] "no data"
            Expect.stringContains (message r "t") "no fixture data" "says what to do"

            let r = semctl [ "test"; "run"; path; file; "--data"; t.Combine "data"; "--json" ]
            Expect.equal r.Code ExitCode.ok r.Out

            // Another fixture: the same suite, other numbers.
            write (t.Combine("other", "Sales.csv")) "Id,Qty,Price\n1,2,3\n"
            let other = tests t "  - name: t\n    measure: Amount\n    expect: 6\n"

            Expect.equal
                (semctl [ "test"; "run"; path; other; "--data"; t.Combine "other" ]).Code
                ExitCode.ok
                "--data wins over the suite's")

        testCase "report overwrite checks the XML root and protects inputs even with force" (fun () ->
            let t, path = setup ()
            use _ = t
            let db = loadModel path
            db.Model.Description <- "See <TestRun> and <testsuites>."
            write path (JsonSerializer.SerializeDatabase db)
            let suite = tests t "  - name: t\n    measure: Amount\n    expect: 625\n"
            let notes = t.Combine "notes.xml"
            write notes "<notes><TestRun/></notes>"
            let original = File.ReadAllBytes path
            let first = t.Combine "first.trx"

            for dest, extra in
                [
                    path, []
                    path, [ "--force" ]
                    suite, [ "--force" ]
                    notes, []
                    first, []
                    t.Combine("data", "Sales.csv"), [ "--force" ]
                ] do
                let r = semctl ([ "test"; "run"; path; "--trx"; first; "--junit"; dest ] @ extra)
                Expect.equal r.Code ExitCode.output (dest + r.Err)
                Expect.isFalse (File.Exists first) "neither report written"
                Expect.equal (File.ReadAllBytes path) original "BIM intact"
                Expect.equal (File.ReadAllText notes) "<notes><TestRun/></notes>" "nested TestRun is not the root"

            for args in
                [
                    [ "validate"; path; "--sarif"; path ]
                    [ "bpa"; path; "--trx"; path ]
                    [ "test"; "run"; path; "--trx"; path ]
                ] do
                let r = semctl args
                Expect.equal r.Code ExitCode.output r.Err
                Expect.equal (File.ReadAllBytes path) original "model preserved")

        testCase
            "invalid suites still protect their external inputs and missing references from forced reports"
            (fun () ->
                let t, model = setup ()
                use _ = t
                let query, expected = t.Combine "query.dax", t.Combine "missing.csv"
                let dax = "EVALUATE ROW (\"K\", 1)"
                write query dax

                let suite =
                    tests t "  - name: example\n    query_file: ../query.dax\n    expect: { file: ../missing.csv }\n"

                let first = t.Combine "results.trx"

                for path in
                    [
                        query
                        expected
                        t.Combine("data", "Future.json")
                        t.Combine(".sm-tests", "future.test.yml")
                    ] do
                    let r = semctl [ "test"; "run"; model; "--trx"; first; "--junit"; path; "--force" ]
                    Expect.equal r.Code ExitCode.output (path + r.Err)
                    Expect.isFalse (File.Exists first) "preflight runs before the first write"
                    Expect.equal (File.ReadAllText query) dax "external DAX left intact"
                    Expect.isFalse (File.Exists expected) "missing expectation not created as a report"
                    Expect.isTrue (File.Exists suite) "suite left intact"

                // The parser will fail on the first read. It must have recorded the remaining paths by then.
                write
                    suite
                    """tests:
  - name: broken
    query_file: ../absent.dax
    data: ../local
    expect: { file: ../expected.csv }
"""

                for path in
                    [
                        t.Combine "expected.csv"
                        t.Combine("local", "Sales.csv")
                        t.Combine(".sm-tests", "s.snapshot.json")
                    ] do
                    write path "keep me"
                    let r = semctl [ "test"; "run"; model; "--trx"; path; "--force" ]
                    Expect.equal r.Code ExitCode.output (path + r.Err)
                    Expect.equal (File.ReadAllText path) "keep me" path)

        testCase "snapshot recording protects an expected file shared with another suite" (fun () ->
            let t, model = setup ()
            use _ = t

            tests t "  - name: record\n    measure: Amount\n    expect: { snapshot: true }\n"
            |> ignore

            let expected = t.Combine(".sm-tests", "s.snapshot.json")
            let original = """{"snapshots":{}}"""
            write expected original

            let reader =
                "tests:\n  - name: reader\n    query: EVALUATE ROW (\"K\", 1)\n    expect: { file: s.snapshot.json }\n"

            suite t "another.test.yml" reader |> ignore

            let r = semctl [ "test"; "snapshot"; model; "--save" ]
            Expect.equal r.Code ExitCode.output r.Err
            Expect.equal (File.ReadAllText expected) original "the expected file is still intact")

        testCase "a run without a verdict fails in TRX and JUnit even with zero selected tests" (fun () ->
            let t, path = setup ()
            use _ = t
            tests t "  - name: pending\n    measure: Amount\n    pending: true\n" |> ignore
            let trx, junit = t.Combine "run.trx", t.Combine "run.xml"

            for filter, count in [ "nomatch", 1; "pending", 2 ] do
                let r =
                    semctl [ "test"; "run"; path; "--filter"; filter; "--trx"; trx; "--junit"; junit ]

                Expect.equal r.Code ExitCode.findings r.Err
                let doc = XDocument.Load trx

                let result =
                    doc.Descendants(doc.Root.Name.Namespace + "ResultSummary") |> Seq.exactlyOne

                Expect.equal (result.Attribute(XName.Get "outcome").Value) "Failed" "TRX"
                Expect.stringContains result.Value "TEST_NONE_RAN" "run info"
                let j = XDocument.Load junit
                Expect.equal (j.Root.Attribute(XName.Get "tests").Value) (string count) "total includes the run error"
                Expect.equal (j.Root.Attribute(XName.Get "errors").Value) "1" "JUnit"
                let error = j.Descendants(XName.Get "error") |> Seq.exactlyOne
                Expect.equal (error.Attribute(XName.Get "type").Value) "TEST_NONE_RAN" "reason")

        testCase "an invalid suite stops everything, with file and line" (fun () ->
            let t, path = setup ()
            use _ = t
            tests t "  - name: fine\n    measure: Amount\n    expect: 625\n" |> ignore

            let broken =
                suite t "broken.test.yaml" "tests:\n  - name: t\n    measure: Amount\n    expcet: 625\n"

            let r = semctl [ "test"; "run"; path ]
            Expect.equal r.Code ExitCode.findings r.Out

            Expect.stringContains
                r.Out
                $"{broken}:4:5: unknown key 'expcet' in a test (did you mean 'expect'?)"
                "where"

            Expect.stringContains r.Out "1 suite is not valid: nothing was run." "nothing ran"
            Expect.isFalse (r.Out.Contains "pass ") "the valid suite isn't run either"

            let j = semctl [ "test"; "run"; path; "--json"; "--ci"; "github" ]
            Expect.equal j.Code ExitCode.findings j.Out
            Expect.equal (codes j) [ "TEST_SUITE_INVALID" ] "finding"
            let doc = json j
            let invalid = doc.GetProperty("invalidSuites").[0]
            Expect.equal (invalid.GetProperty("file").GetString()) broken "file"
            Expect.stringContains (invalid.GetProperty("validationErrors").[0].GetString()) ":4:5: unknown key" "error"
            Expect.equal (doc.GetProperty("testSummary").GetProperty("invalidSuites").GetInt32()) 1 "count"
            Expect.stringStarts j.Err "::error title=TEST_SUITE_INVALID::" "annotation"
            let junit = t.Combine "bad.xml"
            let r = semctl [ "test"; "run"; path; "--junit"; junit ]
            Expect.equal r.Code ExitCode.findings r.Err
            let xml = XDocument.Load junit
            let cases = xml.Descendants(XName.Get "testcase") |> Seq.length
            Expect.equal cases 1 "one invalid suite"
            Expect.equal (xml.Root.Attribute(XName.Get "tests").Value) (string cases) "root includes the invalid suite")

        testCase "where suites are looked for; none is an error" (fun () ->
            let t, path = setup ()
            use _ = t
            let none = semctl [ "test"; "run"; path; "--json" ]
            Expect.equal none.Code ExitCode.input none.Out
            Expect.stringContains none.Out "no-test-suites" "no suites"
            let noneDoc = json none

            Expect.stringContains
                (noneDoc.GetProperty("error").GetProperty("message").GetString())
                (t.Combine ".sm-tests")
                "says where it looked"

            let missing = semctl [ "test"; "run"; path; t.Combine "nope.test.yaml" ]
            Expect.equal missing.Code ExitCode.input missing.Err

            Directory.CreateDirectory(t.Combine "empty") |> ignore

            Expect.equal
                (semctl [ "test"; "run"; path; t.Combine "empty" ]).Code
                ExitCode.input
                "a directory with no suites"

            // Suites elsewhere: a directory (searched recursively) and a file, relative data included.
            write
                (t.Combine("suites", "deep", "a.test.yaml"))
                "data: ../../data\ntests:\n  - name: a\n    measure: Amount\n    expect: 625\n"

            write
                (t.Combine("suites", "b.test.json"))
                """{ "data": "../data", "tests": [ { "name": "b", "measure": "Units", "expect": 17 } ] }"""

            let r = semctl [ "test"; "run"; path; t.Combine "suites"; "--json" ]
            Expect.equal r.Code ExitCode.ok r.Out
            Expect.equal (outcomes r) [ "b", "passed"; "a", "passed" ] "both ran"
            Expect.equal (semctl [ "test"; "run" ]).Code ExitCode.usage "no model")

        testCase "--ci, --trx and --junit" (fun () ->
            let t, path = setup ()
            use _ = t

            tests
                t
                """  - name: passes
    measure: Amount
    expect: 625
  - name: fails
    measure: Units
    expect: 1
  - name: errors
    measure: Nope
    expect: 1
  - name: unsupported
    measure: Label
    expect: "1"
  - name: pending
    measure: Units
    pending: true
"""
            |> ignore

            let trx = t.Combine("out", "results.trx")
            let junit = t.Combine "results.xml"

            let r =
                semctl [ "test"; "run"; path; "--ci"; "github"; "--trx"; trx; "--junit"; junit ]

            Expect.equal r.Code ExitCode.findings r.Out

            Expect.equal
                (lines r.Err |> List.map (fun l -> l.Substring(0, l.IndexOf("::", 2))))
                [
                    "::error title=TEST_FAIL"
                    "::error title=TEST_ERROR"
                    "::warning title=TEST_UNSUPPORTED"
                ]
                "annotations"

            let azdo = semctl [ "test"; "run"; path; "--ci"; "azdo" ]

            Expect.stringContains
                azdo.Err
                "##vso[task.logissue type=error;code=TEST_FAIL][Value] is 17, expected 1"
                "azdo"

            Expect.equal (semctl [ "test"; "run"; path; "--ci"; "jenkins" ]).Code ExitCode.usage "unknown --ci"

            let doc = XDocument.Load trx
            let ns = XNamespace.Get "http://microsoft.com/schemas/VisualStudio/TeamTest/2010"

            Expect.equal
                [
                    for e in doc.Descendants(ns + "UnitTestResult") ->
                        e.Attribute(XName.Get "testName").Value, e.Attribute(XName.Get "outcome").Value
                ]
                [
                    "passes", "Passed"
                    "fails", "Failed"
                    "errors", "Error"
                    "unsupported", "NotExecuted"
                    "pending", "NotExecuted"
                ]
                "TRX results"

            let counters = doc.Descendants(ns + "Counters") |> Seq.head
            Expect.equal (counters.Attribute(XName.Get "total").Value) "5" "total"
            Expect.equal (counters.Attribute(XName.Get "failed").Value) "1" "failed"

            Expect.equal
                ((doc.Descendants(ns + "ResultSummary") |> Seq.head).Attribute(XName.Get "outcome").Value)
                "Failed"
                "outcome"

            Expect.stringContains
                ((doc.Descendants(ns + "Message") |> Seq.head).Value)
                "[Value] is 17, expected 1"
                "message"

            // Every result points at a definition.
            let definitions =
                doc.Descendants(ns + "UnitTest")
                |> Seq.map (fun e -> e.Attribute(XName.Get "id").Value)
                |> Set.ofSeq

            Expect.equal definitions.Count 5 "definitions"

            Expect.isTrue
                (doc.Descendants(ns + "UnitTestResult")
                 |> Seq.forall (fun e -> definitions.Contains(e.Attribute(XName.Get "testId").Value)))
                "ids"

            let j = XDocument.Load junit
            let root = j.Root
            Expect.equal root.Name.LocalName "testsuites" "root"

            Expect.equal
                [
                    for a in [ "tests"; "failures"; "errors"; "skipped" ] -> root.Attribute(XName.Get a).Value
                ]
                [ "5"; "1"; "1"; "2" ]
                "JUnit counts"

            Expect.equal
                [
                    for c in j.Descendants(XName.Get "testcase") ->
                        c.Elements() |> Seq.map (fun e -> e.Name.LocalName) |> Seq.tryHead
                ]
                [ None; Some "failure"; Some "error"; Some "skipped"; Some "skipped" ]
                "JUnit cases"

            // A report replaces a report, but never another kind of file without --force.
            Expect.equal
                (semctl [ "test"; "run"; path; "--trx"; trx; "--junit"; junit ]).Code
                ExitCode.findings
                "written again"

            let precious = semctl [ "test"; "run"; path; "--trx"; path ]
            Expect.equal precious.Code ExitCode.output precious.Err
            Expect.stringContains (File.ReadAllText path) "\"model\"" "the model is untouched"
            // In JSON too the refusal is the one document on stdout, and nothing was run.
            let refused = semctl [ "test"; "run"; path; "--trx"; path; "--json" ]
            Expect.equal refused.Code ExitCode.output refused.Out
            let refusedDoc = json refused

            Expect.equal
                (refusedDoc.GetProperty("error").GetProperty("code").GetString())
                "destination-not-empty"
                "the error alone"

            let other = t.Combine "notes.txt"
            File.WriteAllText(other, "notes")
            Expect.equal (semctl [ "test"; "run"; path; "--junit"; other ]).Code ExitCode.output "refused"
            Expect.equal (semctl [ "test"; "run"; path; "--junit"; other; "--force" ]).Code ExitCode.findings "--force"
            Expect.stringContains (File.ReadAllText other) "<testsuites" "replaced"

            // With --strict an unsupported test is a failure in the reports too.
            semctl [ "test"; "run"; path; "--strict"; "--trx"; trx ] |> ignore

            Expect.equal
                (XDocument.Load(trx).Descendants(ns + "UnitTestResult")
                 |> Seq.map (fun e -> e.Attribute(XName.Get "outcome").Value)
                 |> Seq.item 3)
                "Failed"
                "strict")

        testCase "variant snapshot cells retain dates, currency and infinities beside strings" (fun () ->
            let t, path = setup ()
            use _ = t

            tests
                t
                """  - name: mixed
    query: >
      EVALUATE SELECTCOLUMNS(Sales,
        "d", IF(Sales[Id]=1,DATE(2024,1,1),"n/a"),
        "c", IF(Sales[Id]=1,CURRENCY(1.23),"n/a"),
        "i", IF(Sales[Id]=1,1/0,"Infinity"))
    expect: { snapshot: true }
"""
            |> ignore

            let snap = semctl [ "test"; "snapshot"; path; "--save" ]
            Expect.equal snap.Code ExitCode.ok snap.Err
            let run = semctl [ "test"; "run"; path; "--json" ]
            Expect.equal (outcomes run) [ "mixed", "passed" ] run.Out)

        testCase "sibling suites cannot overwrite one another's snapshots" (fun () ->
            let t, path = setup ()
            use _ = t

            let yaml =
                tests t "  - name: yaml\n    expression: 1\n    expect: { snapshot: true }\n"

            let other =
                suite
                    t
                    "s.test.json"
                    """{"data":"../data","tests":[{"name":"json","expression":"2","expect":{"snapshot":true}}]}"""

            let earlier = suite t "a.test.yml" (File.ReadAllText yaml)

            for file in [ yaml; other ] do
                let dry = semctl [ "test"; "snapshot"; path; file ]
                Expect.equal dry.Code ExitCode.ok dry.Err

            for files in [ []; [ yaml ]; [ other ] ] do
                let save = semctl ([ "test"; "snapshot"; path; "--save" ] @ files)
                Expect.stringContains save.Err "multiple suites" save.Out

                for file in [ earlier; yaml ] do
                    Expect.isFalse (File.Exists(TestRun.Snapshots.fileOf file)) "no partial save")

        testCase "expected files accept query JSON and quoted typed CSV fields" (fun () ->
            let t, path = setup ()
            use _ = t

            let dax =
                """EVALUATE ROW("n", [Units], "b", TRUE(), "s", "17", "d", CURRENCY(1.25), "txt", "", "nothing", BLANK())"""

            let q = semctl [ "query"; path; "--data"; t.Combine "data"; dax; "--json" ]
            Expect.equal q.Code ExitCode.ok q.Err
            suite t "expected.json" q.Out |> ignore

            suite
                t
                "expected.csv"
                "\"n\",\"b\",\"s\",\"d\",\"txt\",\"nothing\"\n\"17\",\"TRUE\",\"17\",\"1.25\",\"\",\n"
            |> ignore

            tests
                t
                $"""  - name: json
    query: {dax}
    expect: {{ file: expected.json }}
  - name: csv
    query: {dax}
    expect: {{ file: expected.csv }}
"""
            |> ignore

            let run () =
                semctl [ "test"; "run"; path; "--json" ]

            let r = run ()
            Expect.equal (outcomes r) [ "json", "passed"; "csv", "passed" ] r.Out

            for invalid in
                [
                    """{"results":[]}"""
                    """{"results":[{},{}]}"""
                    """{"results":[{"columns":[],"rows":[],"truncated":true}]}"""
                ] do
                suite t "expected.json" invalid |> ignore
                Expect.equal (outcomes (run ())) [ "json", "error"; "csv", "passed" ] invalid)

        testCase "snapshots: a dry run, a recording, a regression, a refresh" (fun () ->
            let t, path = setup ()
            use _ = t

            let file =
                tests
                    t
                    """  - name: total
    measure: Amount
    expect: { snapshot: true }
  - name: by country
    query: EVALUATE SUMMARIZECOLUMNS ( Customer[Country], "Amount", [Amount], "Share", DIVIDE ( [Amount], 625 ) )
    expect: { snapshot: true }
  - name: by year, ordered
    query: EVALUATE SUMMARIZECOLUMNS ( 'Date'[Year], "Orders", [Orders] ) ORDER BY 'Date'[Year] DESC
    expect: { snapshot: true }
  - name: not a snapshot
    measure: Units
    expect: 17
  - name: cannot be recorded
    measure: Label
    expect: { snapshot: true }
"""

            let snapshots = t.Combine(".sm-tests", "s.snapshot.json")

            // Nothing recorded yet: the tests fail, saying how to record.
            let before = semctl [ "test"; "run"; path; "--json" ]
            Expect.equal before.Code ExitCode.findings before.Out
            Expect.stringContains (message before "total") "sm test snapshot" "how to record"

            // A dry run by default.
            let dry = semctl [ "test"; "snapshot"; path ]
            Expect.equal dry.Code ExitCode.findings dry.Out
            Expect.isFalse (File.Exists snapshots) "a dry run writes nothing"

            Expect.equal
                (lines dry.Out |> List.take 6)
                [
                    snapshots
                    "  + total"
                    "  + by country"
                    "  + by year, ordered"
                    "  ! cannot be recorded"
                    "      not recorded (unsupported): Not supported by the local DAX engine: the function PATHITEM (measure 'Sales'[Label] 1:1)"
                ]
                "what would change"

            Expect.stringContains dry.Out "Dry run: 3 snapshots would change" "dry run"
            Expect.stringContains dry.Err "1 snapshot could not be recorded" "the one that can't"

            let saved = semctl [ "test"; "snapshot"; path; "--save" ]
            Expect.equal saved.Code ExitCode.findings "still one that can't be recorded"
            let text = File.ReadAllText snapshots
            Expect.isFalse (text.Contains "\r") "LF line ends"
            Expect.stringContains text "\"by country\": {" "by name"
            Expect.isFalse (text.Contains "cannot be recorded") "an unsupported test is never recorded"
            // Unordered rows are sorted; ordered ones keep their order.
            Expect.isLessThan (text.IndexOf "[\"UK\"") (text.IndexOf "[\"US\"") "sorted"
            Expect.isLessThan (text.IndexOf "[2024,6]") (text.IndexOf "[2023,1]") "ORDER BY kept"

            // Recording again changes nothing, byte for byte.
            let again = semctl [ "test"; "snapshot"; path; "--save"; "--json" ]
            let doc = json again

            Expect.equal (doc.GetProperty("files").[0].GetProperty("changed").GetBoolean()) false "unchanged"

            Expect.equal (doc.GetProperty("summary").GetProperty("unchanged").GetInt32()) 3 "unchanged"
            Expect.equal (File.ReadAllText snapshots) text "the same bytes"

            // Now the tests pass (the one that can't be recorded is unsupported, a warning).
            let run = semctl [ "test"; "run"; path; "--json" ]
            Expect.equal run.Code ExitCode.ok run.Out
            Expect.equal (summary run) [ 4; 0; 0; 1; 0; 5 ] "summary"

            // The data changes: the snapshot tests fail with the difference, and `snapshot` shows it.
            File.AppendAllText(t.Combine("data", "Sales.csv"), "8,1,2,2024-02-01,2024-02-01,1,5\n")
            let regression = semctl [ "test"; "run"; path; "--json" ]
            Expect.equal regression.Code ExitCode.findings regression.Out
            Expect.equal (message regression "total") "row 0, [Value]: 630 (int64), expected 625 (int64)" "difference"

            Expect.equal
                (outcomes regression |> List.map snd)
                [ "failed"; "failed"; "failed"; "failed"; "unsupported" ]
                "outcomes"

            let changed = semctl [ "test"; "snapshot"; path; "--filter"; "total" ]
            Expect.equal changed.Code ExitCode.ok changed.Out

            Expect.equal
                (lines changed.Out |> List.take 3)
                [
                    snapshots
                    "  ~ total"
                    "      row 0, [Value]: 630 (int64), expected 625 (int64)"
                ]
                "changed"

            Expect.equal (File.ReadAllText snapshots) text "still a dry run"

            // Refresh one; the others stay as recorded.
            Expect.equal (semctl [ "test"; "snapshot"; path; "--filter"; "total"; "--save" ]).Code ExitCode.ok "saved"
            let after = semctl [ "test"; "run"; path; "--json" ]

            Expect.equal
                (outcomes after |> List.map snd)
                [ "passed"; "failed"; "failed"; "failed"; "unsupported" ]
                "only the refreshed one"

            // A test that is gone loses its snapshot.
            File.WriteAllText(
                file,
                "data: ../data\ntests:\n  - name: total\n    measure: Amount\n    expect: { snapshot: true }\n"
            )

            let removed = semctl [ "test"; "snapshot"; path; "--save" ]
            Expect.equal removed.Code ExitCode.ok removed.Out
            Expect.stringContains removed.Out "  - by country" "removed"
            Expect.isFalse ((File.ReadAllText snapshots).Contains "by country") "gone from the file"

            // A snapshot file that can't be read stops the run.
            File.WriteAllText(snapshots, "{ nope")
            Expect.equal (semctl [ "test"; "run"; path ]).Code ExitCode.input "unreadable")

        testCase "a snapshot with a tolerance compares numbers loosely" (fun () ->
            let t, path = setup ()
            use _ = t

            tests
                t
                """  - name: exact
    measure: Amount
    expect: { snapshot: true }
  - name: loose
    measure: Amount
    tolerance: 0.01
    expect: { snapshot: true }
"""
            |> ignore

            Expect.equal (semctl [ "test"; "snapshot"; path; "--save" ]).Code ExitCode.ok "recorded"
            File.AppendAllText(t.Combine("data", "Sales.csv"), "8,1,2,2024-02-01,2024-02-01,1,5\n")
            let r = semctl [ "test"; "run"; path; "--json" ]
            Expect.equal (outcomes r) [ "exact", "failed"; "loose", "passed" ] "tolerance")

        testCase "init writes a suite that reads back, and never overwrites" (fun () ->
            let odd = {
                star with
                    Measures =
                        star.Measures
                        @ [
                            "Sales", "Margin [%]: #1", "1"
                            "Sales", "\"quoted\" 'name'", "2"
                            "Sales", "  spaced & - yes", "3"
                            "Sales", "Año {x}", "4"
                        ]
            }

            let t, path = setupWith odd
            use _ = t
            let r = semctl [ "test"; "init"; path; "--data"; t.Combine "data" ]
            Expect.equal r.Code ExitCode.ok r.Err
            let file = t.Combine(".sm-tests", "measures.test.yaml")
            Expect.equal r.Out $"Wrote {file}: 7 tests.\n" "says what it wrote"

            let suite =
                match TestSuite.load file with
                | Ok s -> s
                | Error issues -> failtestf "%A" issues

            Expect.equal suite.Name "Test measures" "name"
            Expect.equal suite.Data (Some(t.Combine "data")) "data, relative to the suite"

            Expect.equal
                (suite.Tests |> List.map _.Name)
                [
                    "Amount"
                    "Units"
                    "Orders"
                    "Margin [%]: #1"
                    "\"quoted\" 'name'"
                    "  spaced & - yes"
                    "Año {x}"
                ]
                "a test per measure, whatever its name"

            Expect.equal suite.Tests.[3].Body (TestBody.Scalar "[Margin [%]]: #1]") "the measure's reference"
            Expect.isTrue (suite.Tests |> List.forall (fun t -> t.Skip = Some "pending")) "pending"

            // Pending tests are not a pass: the scaffold fails until someone fills it in.
            let pending = semctl [ "test"; "run"; path ]
            Expect.equal pending.Code ExitCode.findings pending.Out
            Expect.stringContains pending.Out "7 tests: 7 skipped" "all pending"

            let before = File.ReadAllText file
            let again = semctl [ "test"; "init"; path; "--json" ]
            Expect.equal again.Code ExitCode.output again.Out
            Expect.stringContains again.Out "never overwrites" "refuses"
            Expect.equal (File.ReadAllText file) before "untouched"

            // --snapshot: tests to record instead; the odd names work end to end.
            let other = t.Combine("elsewhere", "snap.test.yaml")

            let s =
                semctl [
                    "test"
                    "init"
                    path
                    "-o"
                    other
                    "--snapshot"
                    "--data"
                    t.Combine "data"
                    "--json"
                ]

            Expect.equal s.Code ExitCode.ok s.Out
            Expect.equal (semctl [ "test"; "snapshot"; path; other; "--save" ]).Code ExitCode.ok "recorded"
            let run = semctl [ "test"; "run"; path; other; "--json" ]
            Expect.equal run.Code ExitCode.ok run.Out
            Expect.equal (summary run) [ 7; 0; 0; 0; 0; 7 ] "all pass"

            Expect.equal
                (semctl [ "test"; "init"; path; "-o"; t.Combine "x.yaml" ]).Code
                ExitCode.usage
                "the name must be a suite's"

            // A model with no measures: nothing to write, and no suite that would be invalid.
            let bare, barePath = setupWith { star with Measures = [] }
            use _ = bare
            let nothing = semctl [ "test"; "init"; barePath ]
            Expect.equal nothing.Code ExitCode.output nothing.Err
            Expect.stringContains nothing.Err "no measures" "says why"
            Expect.isFalse (Directory.Exists(bare.Combine ".sm-tests")) "nothing written")

        testCase "list checks suites without a model" (fun () ->
            let t, _ = setup ()
            use _ = t

            let file =
                tests
                    t
                    "  - name: a\n    measure: Amount\n    tags: [x]\n    expect: 1\n  - name: b\n    measure: Units\n    pending: true\n"

            let r = semctl [ "test"; "list"; file ]
            Expect.equal r.Code ExitCode.ok r.Err
            Expect.equal (lines r.Out) [ $"S  ({file})"; "  a  [x]"; "  b  (pending)" ] "listed"
            let j = semctl [ "test"; "list"; t.Combine ".sm-tests"; "--json" ]
            let doc = json j
            let first = doc.GetProperty("suites").[0].GetProperty("tests").[0]

            Expect.equal
                (first.GetProperty("query").GetString())
                "EVALUATE ROW ( \"Value\",\n[Amount]\n)"
                "the query it runs as"

            File.WriteAllText(file, "tests: 1\n")
            Expect.equal (semctl [ "test"; "list"; file ]).Code ExitCode.findings "an invalid suite")

        testCase "the same suite against a server model" (fun () ->
            let t, _ = setup ()
            use _ = t
            let server = engineServer ()

            let file =
                tests
                    t
                    """  - name: total
    measure: Amount
    expect: 625
  - name: filtered
    measure: Amount
    filters:
      Date[Year]: 2024
    expect: 525
  - name: wrong
    measure: Units
    expect: 1
  - name: a server error can be expected
    measure: Nope
    expect: { error: query-failed }
  - name: a server error
    measure: Nope
    expect: 1
  - name: own data
    measure: Amount
    tables:
      Sales:
        - { Id: 1, Qty: 1, Price: 1 }
    expect: 1
"""

            let r = semctlOn server tokenEnv [ "test"; "run"; remote; file; "--json" ]
            Expect.equal r.Code ExitCode.findings r.Out

            Expect.equal
                (outcomes r |> List.map snd)
                [ "passed"; "passed"; "failed"; "passed"; "error"; "skipped" ]
                "outcomes"

            Expect.equal
                (testJson r "a server error" (fun t -> t.GetProperty("code").GetString()))
                "query-failed"
                "code"

            Expect.stringContains (message r "own data") "a server model is tested on the data it holds" "why skipped"
            let doc = json r
            Expect.equal (doc.GetProperty("source").GetString()) $"xmla:{workspace};Test" "source"

            // One connection for the whole run; the queries are the ones a local run evaluates.
            Expect.equal server.Requests.Length 1 "one connection"
            Expect.equal server.Closed 1 "closed"

            Expect.equal
                (server.Queries
                 |> List.map (fun (db, dax, limit) -> db, dax, limit)
                 |> List.item 1)
                ("Test",
                 "EVALUATE ROW ( \"Value\",\nCALCULATE (\n[Amount]\n, TREATAS ( { 2024 }, Date[Year] ) )\n)",
                 None)
                "the query sent"

            Expect.equal server.Queries.Length 5 "the skipped test is not sent"

            let usage =
                semctlOn server tokenEnv [ "test"; "run"; remote; file; "--data"; t.Combine "data" ]

            Expect.equal usage.Code ExitCode.usage "--data is for model files"

            // A server that can't be reached stops the run with the connection's exit code.
            let down = FakeServer()
            down.OpenError <- Some(exn "No such host is known")
            let r = semctlOn down tokenEnv [ "test"; "run"; remote; file ]
            Expect.equal r.Code ExitCode.remote r.Err

            // An invalid suite is reported before any connection is made.
            let broken = suite t "broken.test.yaml" "tests: 1\n"
            let quiet = FakeServer()
            let r = semctlOn quiet tokenEnv [ "test"; "run"; remote; broken ]
            Expect.equal r.Code ExitCode.findings r.Out
            Expect.isEmpty quiet.Requests "no connection")

        testCase "compare: two versions of a model, and model files against the deployed model" (fun () ->
            let t, path = setupWith star
            use _ = t

            let changed = {
                star with
                    Measures = [
                        "Sales", "Amount", "SUMX ( Sales, Sales[Qty] * Sales[Price] ) + 0.001"
                        "Sales", "Units", "SUM ( Sales[Qty] ) + 0"
                        "Sales", "Orders", "COUNTROWS ( Sales ) * 1.0"
                    ]
            }

            let db, _ = build changed
            let other = t.Combine "changed.bim"
            File.WriteAllText(other, JsonSerializer.SerializeDatabase db)

            let file =
                tests
                    t
                    """  - name: amount
    measure: Amount
    expect: 1
  - name: units
    measure: Units
    expect: 1
  - name: orders
    measure: Orders
    expect: 1
  - name: by country
    query: EVALUATE SUMMARIZECOLUMNS ( Customer[Country], "Units", [Units] )
    expect: { rows: 1 }
  - name: fails on both
    measure: Nope
    expect: { error: true }
  - name: pending
    measure: Amount
    pending: true
"""

            // The tests' own expectations (all wrong here) play no part: only the two results do.
            let r = semctl [ "test"; "compare"; path; "--against"; other; "--json" ]
            Expect.equal r.Code ExitCode.findings r.Out

            Expect.equal
                (outcomes r |> List.map snd)
                [ "failed"; "passed"; "passed"; "passed"; "passed"; "skipped" ]
                "only the changed value differs; a type alone is not a difference"

            Expect.equal (message r "amount") "row 0, [Value]: 625.001 (double), expected 625 (int64)" "difference"
            let doc = json r
            Expect.equal (doc.GetProperty("command").GetString()) "test compare" "command"
            Expect.equal (doc.GetProperty("against").GetString()) other "against"

            let types =
                semctl [ "test"; "compare"; path; "--against"; other; "--types"; "--json" ]

            Expect.equal (outcomes types |> List.map snd |> List.take 3) [ "failed"; "passed"; "failed" ] "--types"
            Expect.isTrue (differences types "orders" |> List.exists (fun d -> d.Contains "(type only)")) "type only"

            let typedWithTolerance =
                semctl [
                    "test"
                    "compare"
                    path
                    "--against"
                    other
                    "--types"
                    "--tolerance-abs"
                    "0"
                    "--json"
                ]

            Expect.contains (outcomes typedWithTolerance) ("orders", "failed") "tolerance preserves type checks"

            let loose =
                semctl [ "test"; "compare"; path; "--against"; other; "--tolerance"; "0.001" ]

            Expect.equal loose.Code ExitCode.ok loose.Out

            Expect.equal
                (semctl [ "test"; "compare"; path; "--against"; other; "--tolerance-abs"; "0.01" ]).Code
                ExitCode.ok
                "absolute"

            Expect.equal
                (semctl [ "test"; "compare"; path; "--against"; other; "--tolerance"; "-1" ]).Code
                ExitCode.usage
                "negative"

            Expect.equal (semctl [ "test"; "compare"; path ]).Code ExitCode.usage "--against is needed"

            // The other side over another fixture.
            write (t.Combine("other", "Sales.csv")) "Id,Qty,Price\n1,2,3\n"

            let data =
                semctl [
                    "test"
                    "compare"
                    path
                    "--against"
                    path
                    "--against-data"
                    t.Combine "other"
                    "--json"
                ]

            Expect.equal (message data "units") "row 0, [Value]: 2 (int64), expected 17 (int64)" "--against-data"

            // Model files against the deployed model: the local engine against the server.
            let server = engineServer ()

            let same =
                semctlOn server tokenEnv [ "test"; "compare"; path; "--against"; remote; file; "--json" ]

            Expect.equal same.Code ExitCode.ok same.Out
            Expect.equal (summary same) [ 5; 0; 0; 0; 1; 6 ] "the same everywhere"
            Expect.equal server.Requests.Length 1 "one connection"

            server.OnQuery <-
                fun dax ->
                    if dax.Contains "[Units]" then
                        raise (XmlaQueryError "boom")
                    else
                        [
                            {
                                Columns = [
                                    {
                                        Name = "[Value]"
                                        Type = QueryType.Int64
                                    }
                                ]
                                Rows = [ [| QueryValue.Int64 1L |] ]
                                Truncated = false
                            }
                        ]

            let differs =
                semctlOn server tokenEnv [ "test"; "compare"; path; "--against"; remote; file; "--json" ]

            Expect.equal differs.Code ExitCode.findings differs.Out

            Expect.equal
                (message differs "amount")
                "row 0, [Value]: 1 (int64), expected 625 (int64)"
                "the server's value"

            Expect.stringContains
                (message differs "units")
                "fails on the model compared against but not on the model: query-failed: Query failed: boom"
                "one side fails"

            Expect.stringContains
                (message differs "fails on both")
                "fails on the model but not on the one compared against"
                "the other way")

        testCase "compare treats an unsupported side as unsupported, not as a difference" (fun () ->
            let t, path = setup ()
            use _ = t

            tests
                t
                "  - name: label\n    measure: Label\n    expect: 1\n  - name: amount\n    measure: Amount\n    expect: 1\n"
            |> ignore

            let r = semctl [ "test"; "compare"; path; "--against"; path; "--json" ]
            Expect.equal r.Code ExitCode.ok r.Out
            Expect.equal (outcomes r) [ "label", "unsupported"; "amount", "passed" ] "outcomes"

            Expect.equal
                (semctl [ "test"; "compare"; path; "--against"; path; "--strict" ]).Code
                ExitCode.findings
                "--strict")

        testCase "now: pins the clock of the local engine, a test's replacing the suite's" (fun () ->
            let t, path = setup ()
            use _ = t

            suite
                t
                "s.test.yaml"
                """suite: S
data: ../data
now: 2024-03-05T14:30:00+02:00
tests:
  - name: today
    expression: TODAY ()
    expect: 2024-03-05
  - name: now
    expression: NOW ()
    expect: 2024-03-05T14:30:00
  - name: utc now
    expression: UTCNOW ()
    expect: 2024-03-05T12:30:00
  - name: a test's own
    now: "2023-12-31"
    expression: YEAR ( TODAY () ) * 10000 + MONTH ( NOW () ) * 100 + DAY ( UTCTODAY () )
    expect: 20231231
  - name: from a matrix
    matrix:
      - { day: "2024-02-29", expected: 2024-02-29 }
    now: "{day}"
    expression: TODAY ()
    expect: "{expected}"
"""
            |> ignore

            let r = semctl [ "test"; "run"; path; "--json" ]
            Expect.equal r.Code ExitCode.ok r.Out
            Expect.equal (summary r) [ 5; 0; 0; 0; 0; 5 ] r.Out

            suite
                t
                "s.test.yaml"
                "suite: S\ndata: ../data\nnow: yesterday\ntests:\n  - name: x\n    measure: Amount\n    expect: 1\n"
            |> ignore

            let r = semctl [ "test"; "run"; path ]
            Expect.equal r.Code ExitCode.findings r.Out
            Expect.stringContains (r.Out + r.Err) "s.test.yaml:3" "the line of the bad value"
            Expect.stringContains (r.Out + r.Err) "'yesterday' is not an ISO 8601 date and time" "why")

        testCase "a test that sets now: is skipped on a server" (fun () ->
            let t, _ = setup ()
            use _ = t
            let server = engineServer ()

            let file =
                tests
                    t
                    "  - name: total\n    measure: Amount\n    expect: 625\n  - name: dated\n    now: 2024-01-01\n    measure: Amount\n    expect: 625\n"

            let r = semctlOn server tokenEnv [ "test"; "run"; remote; file; "--json" ]
            Expect.equal r.Code ExitCode.ok r.Out
            Expect.equal (outcomes r |> List.map snd) [ "passed"; "skipped" ] "outcomes"
            Expect.stringContains (message r "dated") "a server's clock can't be set" "why skipped"
            Expect.equal server.Queries.Length 1 "the skipped test is not sent")
    ]
