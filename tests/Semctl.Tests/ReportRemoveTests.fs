/// Report-aware removal: `remove`, `bpa --fix` Delete() and `mcp apply_changes` remove refuse to
/// delete what a PBIR report next to the model uses (unless forced), and `mcp apply_changes` rename
/// rewrites the report as `sm rename` does.
module Semctl.Tests.ReportRemoveTests

open System.IO
open System.Text.Json
open Expecto
open Semctl
open Semctl.Tests.Fixtures
open Semctl.Tests.CliHarness
open Semctl.Cli.Common

/// The sample PBIP project with one visual (ReportTests.visual) on a page called "Overview".
let private withReport () =
    let t = project ()

    let file =
        t.Combine("Sales.Report", "definition", "pages", "p1", "visuals", "v1", "visual.json")

    write file ReportTests.visual
    write (t.Combine("Sales.Report", "definition", "pages", "p1", "page.json")) """{ "displayName": "Overview" }"""
    write (t.Combine("Sales.Report", "definition", "version.json")) """{ "version": "2.0.0" }"""
    t, file


let private errorOf (r: Run) =
    use doc = JsonDocument.Parse r.Out
    doc.RootElement.GetProperty("error").Clone()

/// Run `sm mcp <args>` over these JSON-RPC lines; the tools/call results by id.
let private mcp (args: string list) (calls: (int * string * obj) list) =
    let request (id: int) (name: string) (arguments: obj) =
        JsonSerializer.Serialize(
            dict [
                "jsonrpc", box "2.0"
                "id", box id
                "method", box "tools/call"
                "params", box (dict [ "name", box name; "arguments", arguments ])
            ]
        )

    let lines =
        [
            """{"jsonrpc":"2.0","id":0,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"t","version":"1"}}}"""
            """{"jsonrpc":"2.0","method":"notifications/initialized"}"""
        ]
        @ [ for id, name, arguments in calls -> request id name arguments ]

    use input = new StringReader(String.concat "\n" lines + "\n")
    use out = new StringWriter()
    use err = new StringWriter()

    let code =
        Semctl.Cli.App.runWithInput
            (Some input)
            (XmlaFakes.NoConnections())
            (fun _ -> None)
            out
            err
            (Array.ofList ("mcp" :: args))

    Expect.equal code 0 (err.ToString())

    let results =
        out.ToString().Split('\n')
        |> Array.filter (fun l -> l <> "")
        |> Array.map (fun l -> JsonDocument.Parse(l).RootElement.Clone())

    fun (id: int) ->
        let frame =
            results
            |> Array.find (fun f ->
                match f.TryGetProperty "id" with
                | true, v -> v.GetInt32() = id
                | _ -> false)

        let result = frame.GetProperty "result"
        result.GetProperty "structuredContent", result.GetProperty("isError").GetBoolean()

let private ops (operations: obj list) =
    box (dict [ "operations", box operations ])

[<Tests>]
let tests =
    testList "report-aware removal" [
        testCase "remove refuses a column a visual uses (through its hierarchy level), naming the visual"
        <| fun () ->
            let t, _ = withReport ()
            use _ = t
            let r = semctl [ "remove"; t.Path; "Date[Year]"; "--save" ]
            Expect.equal r.Code ExitCode.input r.Out
            Expect.stringContains r.Err "Can't remove column:Date/Year: a report uses it:" ""

            Expect.stringContains
                r.Err
                "level:Date/Calendar/Year <- Sales.Report: page 'Overview', visual v1 (tableEx)  (1 reference)"
                ""

            Expect.stringContains r.Err "--force" ""
            Expect.isTrue ((loadModel t.Path).Model.Tables.["Date"].Columns.ContainsName "Year") "nothing removed"

        testCase "schemacheck --drop-removed-columns keeps a column a visual uses, with a warning"
        <| fun () ->
            let t, _ = withReport ()
            use _ = t
            // Date's source returns every data column but Year, which the visual uses.
            let date = (loadModel t.Path).Model.Tables.["Date"]

            let columns = [
                for c in date.Columns do
                    match c with
                    | :? Microsoft.AnalysisServices.Tabular.DataColumn as d when d.SourceColumn <> "Year" ->
                        $"\"{d.SourceColumn}\""
                    | _ -> ()
            ]

            let schema = t.Combine "schema.json"
            write schema ("""{ "tables": { "Date": [ """ + String.concat ", " columns + " ] } }")

            let r =
                semctl [
                    "schemacheck"
                    t.Path
                    "Date"
                    "--source"
                    schema
                    "--update"
                    "--drop-removed-columns"
                    "--save"
                ]

            Expect.equal r.Code ExitCode.ok (r.Out + r.Err)
            Expect.stringContains r.Err "was kept: a report uses it" ""
            Expect.stringContains r.Err "visual v1" ""
            Expect.isTrue ((loadModel t.Path).Model.Tables.["Date"].Columns.ContainsName "Year") "kept"

        testCase "--json lists the usages; --force removes it anyway"
        <| fun () ->
            let t, _ = withReport ()
            use _ = t
            let r = semctl [ "remove"; t.Path; "Date[Year]"; "--json" ]
            Expect.equal r.Code ExitCode.input r.Out
            let e = errorOf r
            Expect.equal (e.GetProperty("code").GetString()) "used-by-report" ""
            Expect.equal (e.GetProperty("usages").GetArrayLength()) 1 ""

            let forced = semctl [ "remove"; t.Path; "Date[Year]"; "--force"; "--save" ]
            Expect.equal forced.Code ExitCode.ok forced.Err
            Expect.isFalse ((loadModel t.Path).Model.Tables.["Date"].Columns.ContainsName "Year") "removed"

        testCase "what no report uses is removed as before; --save-to isn't checked"
        <| fun () ->
            let t, _ = withReport ()
            use _ = t
            let r = semctl [ "remove"; t.Path; "Date[Month]"; "--save" ]
            Expect.equal r.Code ExitCode.ok r.Err
            Expect.isFalse ((loadModel t.Path).Model.Tables.["Date"].Columns.ContainsName "Month") ""

            let copy = t.Combine "copy.bim"
            let r = semctl [ "remove"; t.Path; "Date[Year]"; "--save-to"; copy ]
            Expect.equal r.Code ExitCode.ok r.Err

        testCase "a measure with --cascade: the report's use of it is found after the cascade"
        <| fun () ->
            let t, _ = withReport ()
            use _ = t
            let r = semctl [ "remove"; t.Path; "[Total]"; "--cascade" ]
            Expect.equal r.Code ExitCode.input r.Out
            Expect.stringContains r.Err "measure:Sales/Total <- Sales.Report: page 'Overview', visual v1" ""

        testCase "a whole table: one usage line per file, for the table"
        <| fun () ->
            let t, _ = withReport ()
            use _ = t
            let r = semctl [ "remove"; t.Path; "Sales"; "--cascade"; "--json" ]
            Expect.equal r.Code ExitCode.input r.Out
            let usages = (errorOf r).GetProperty "usages"
            Expect.equal (usages.GetArrayLength()) 1 (usages.GetRawText())
            Expect.stringStarts (usages.[0].GetString()) "table:Sales <- Sales.Report" ""

        testCase "report-level measures and PBIR-Legacy files that mention it block too"
        <| fun () ->
            let t = project ()
            use _ = t
            write (t.Combine("Sales.Report", "report.json")) """{ "sections": [ "Year" ] }"""
            let r = semctl [ "remove"; t.Path; "Date[Year]" ]
            Expect.equal r.Code ExitCode.input r.Out
            Expect.stringContains r.Err "Sales.Report: Sales.Report/report.json  (mentions it by name)" ""

        testCase "bpa --fix refuses a Delete() of what the report uses, unless --force"
        <| fun () ->
            let t, _ = withReport ()
            use _ = t

            let rules = t.Combine "rules.json"

            write
                rules
                (BpaTests.ruleJson [
                    [
                        "ID", box "DEL"
                        "Name", box "Rule DEL"
                        "Severity", box 2
                        "Category", box "Test"
                        "Scope", box "DataColumn"
                        "Expression", box "Name = \"Year\" and Table.Name = \"Date\""
                        "FixExpression", box "Delete()"
                    ]
                ])

            let r =
                semctl [ "bpa"; t.Path; "--no-builtin"; "--rules"; rules; "--fix"; "--save" ]

            Expect.equal r.Code ExitCode.ok r.Err
            Expect.stringContains r.Err "DEL: not fixed on column:Date/Year: a report uses it (1 report file;" ""
            Expect.isTrue ((loadModel t.Path).Model.Tables.["Date"].Columns.ContainsName "Year") "kept"

            let forced =
                semctl [
                    "bpa"
                    t.Path
                    "--no-builtin"
                    "--rules"
                    rules
                    "--fix"
                    "--save"
                    "--force"
                ]

            Expect.equal forced.Code ExitCode.ok forced.Err
            Expect.isFalse ((loadModel t.Path).Model.Tables.["Date"].Columns.ContainsName "Year") "removed"

        testCase "mcp remove: refused with the usages, unless force"
        <| fun () ->
            let t, _ = withReport ()
            use _ = t

            let remove (force: bool) =
                box (dict [ "op", box "remove"; "objects", box [ "Date[Year]" ]; "force", box force ])

            let result =
                mcp [ t.Path; "--allow"; "metadata-write" ] [
                    1, "apply_changes", ops [ remove false ]
                    2, "apply_changes", ops [ remove true ]
                ]

            let refused, isError = result 1
            Expect.isTrue isError (refused.GetRawText())
            Expect.equal (refused.GetProperty("error").GetProperty("code").GetString()) "used-by-report" ""
            let forced, isError = result 2
            Expect.isFalse isError (forced.GetRawText())

        testCase "MCP moves and renames the same visual reference in one batch" (fun () ->
            let t, file = withReport ()
            use _ = t
            let move = box (dict [ "op", "move"; "measure", "[Total]"; "table", "Date" ])

            let rename =
                box (dict [ "op", "rename"; "object", "[Total]"; "newName", "Revenue" ])

            let before = File.ReadAllBytes file

            let rejected =
                mcp [ t.Path; "--allow"; "metadata-write"; "--save" ] [
                    1,
                    "apply_changes",
                    ops [ move; box (dict [ "op", "rename"; "object", "[Missing]"; "newName", "X" ]) ]
                    2, "save_model", box (dict<string, obj> [])
                ]

            Expect.isTrue (snd (rejected 1)) "second operation failed"
            Expect.equal (File.ReadAllBytes file) before "failed batch discarded the visual edit"
            Expect.isTrue ((loadModel t.Path).Model.Tables.["Sales"].Measures.ContainsName "Total") "move discarded"

            let result =
                mcp [ t.Path; "--allow"; "metadata-write"; "--save" ] [
                    1, "apply_changes", ops [ move; rename ]
                    2, "save_model", box (dict<string, obj> [])
                ]

            for i in [ 1; 2 ] do
                let response, failed = result i
                Expect.isFalse failed (response.GetRawText())
                Expect.equal (response.GetProperty("reportFiles").GetArrayLength()) 1 "visual file"

            let text = File.ReadAllText file
            Expect.stringContains text "\"Entity\": \"Date\" } }, \"Property\": \"Revenue\"" "entity and property"
            Expect.isTrue ((loadModel t.Path).Model.Tables.["Date"].Measures.ContainsName "Revenue") "moved")

        testCase "a chained MCP rename preserves the identity of a tagless measure with an existing error" (fun () ->
            use t = new TempDir()
            let path = t.Combine "broken.bim"
            let db = sampleDatabase ()
            db.Model.Tables.["Sales"].Measures.["Total"].Expression <- "QUACK(1)"
            write path (Microsoft.AnalysisServices.Tabular.JsonSerializer.SerializeDatabase db)

            let rename a b =
                box (dict [ "op", "rename"; "object", a; "newName", b ])

            let result =
                mcp [ path; "--allow"; "metadata-write"; "--save" ] [
                    1, "apply_changes", ops [ rename "[Total]" "Subtotal"; rename "[Subtotal]" "Revenue" ]
                    2, "apply_changes", ops [ rename "[Revenue]" "Net Revenue" ]
                    3, "save_model", box (dict<string, obj> [])
                ]

            let applied, failed = result 1
            Expect.isFalse failed (applied.GetRawText())
            Expect.equal (applied.GetProperty("summary").GetProperty("moved").GetInt32()) 1 "one move"

            for field in [ "introducedErrors"; "resolvedErrors" ] do
                Expect.equal (applied.GetProperty(field).GetArrayLength()) 0 field

            Expect.equal (applied.GetProperty("errorsIntroducedSinceLoad").GetInt32()) 0 "gate"
            let next, failed = result 2
            Expect.isFalse failed (next.GetRawText())
            Expect.equal (next.GetProperty("errorsIntroducedSinceLoad").GetInt32()) 0 "origin survives separate calls"
            let saved, failed = result 3
            Expect.isFalse failed (saved.GetRawText())
            Expect.isTrue ((loadModel path).Model.Tables.["Sales"].Measures.ContainsName "Net Revenue") "saved")

        testCase "a tagless measure renamed with its table retains its existing error in an MCP batch" (fun () ->
            use t = new TempDir()
            let path = t.Combine "broken.bim"
            let db = sampleDatabase ()
            db.Model.Tables.["Sales"].Measures.["Total"].Expression <- "QUACK(1)"
            write path (Microsoft.AnalysisServices.Tabular.JsonSerializer.SerializeDatabase db)

            let rename a b =
                box (dict [ "op", "rename"; "object", a; "newName", b ])

            let result =
                mcp [ path; "--allow"; "metadata-write"; "--save" ] [
                    1, "apply_changes", ops [ rename "table:Sales" "Orders"; rename "[Total]" "Revenue" ]
                    2, "save_model", box (dict<string, obj> [])
                ]

            let applied, failed = result 1
            Expect.isFalse failed (applied.GetRawText())

            for field in [ "created"; "deleted" ] do
                Expect.equal (applied.GetProperty("summary").GetProperty(field).GetInt32()) 0 field

            for field in [ "introducedErrors"; "resolvedErrors" ] do
                Expect.equal (applied.GetProperty(field).GetArrayLength()) 0 field

            let saved, failed = result 2
            Expect.isFalse failed (saved.GetRawText())
            Expect.isTrue ((loadModel path).Model.Tables.["Orders"].Measures.ContainsName "Revenue") "saved")

        testCase "mcp rename rewrites the report: staged with the batch, written by save_model"
        <| fun () ->
            let t, file = withReport ()
            use _ = t

            let rename (o: string) (n: string) =
                box (dict [ "op", box "rename"; "object", box o; "newName", box n ])

            let before = File.ReadAllText file
            let mutable afterBatch = ""

            let result =
                mcp [ t.Path; "--allow"; "metadata-write"; "--save" ] [
                    // Two renames of the same field in one batch compose.
                    1, "apply_changes", ops [ rename "Sales[Amount]" "Net"; rename "Sales[Net]" "Net Amount" ]
                    2, "save_model", box (dict<string, obj> [])
                ]

            let applied, isError = result 1
            Expect.isFalse isError (applied.GetRawText())
            let files = applied.GetProperty "reportFiles"
            Expect.equal (files.GetArrayLength()) 1 ""
            Expect.equal (files.[0].GetProperty("references").GetInt32()) 4 "2 + 2"
            Expect.isFalse (applied.GetRawText().Contains "not updated by sm mcp") ""
            let saved, isError = result 2
            Expect.isFalse isError (saved.GetRawText())
            Expect.equal (saved.GetProperty("reportFiles").GetArrayLength()) 1 ""
            afterBatch <- File.ReadAllText file
            Expect.notEqual afterBatch before ""
            Expect.stringContains afterBatch "\"Property\": \"Net Amount\"" ""
            Expect.isFalse (afterBatch.Contains "\"Property\": \"Net\"") ""
            Expect.isTrue ((loadModel t.Path).Model.Tables.["Sales"].Columns.ContainsName "Net Amount") ""

        testCase "mcp: a failed batch drops its report edits; without save_model nothing is written"
        <| fun () ->
            let t, file = withReport ()
            use _ = t
            let before = File.ReadAllText file

            let result =
                mcp [ t.Path; "--allow"; "metadata-write" ] [
                    1,
                    "apply_changes",
                    ops [
                        box (dict [ "op", box "rename"; "object", box "Sales[Amount]"; "newName", box "Net" ])
                        box (dict [ "op", box "rename"; "object", box "Nope"; "newName", box "X" ])
                    ]
                    2, "model_overview", box (dict<string, obj> [])
                ]

            let _, isError = result 1
            Expect.isTrue isError ""
            let overview, _ = result 2
            Expect.equal (overview.GetProperty("unsavedChanges").GetInt32()) 0 ""
            Expect.equal (File.ReadAllText file) before "nothing written"
    ]
