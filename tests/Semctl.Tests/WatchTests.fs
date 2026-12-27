/// `--watch`: what counts as a change, how changes coalesce into runs, and the real thing driven
/// through a temp folder (FileSystemWatcher alone, polling alone) with a cancellation token.
module Semctl.Tests.WatchTests

open System
open System.Collections.Concurrent
open System.IO
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Argu
open Expecto
open Microsoft.AnalysisServices.Tabular
open Semctl
open Semctl.Cli
open Semctl.Cli.Common
open Semctl.Tests.Fixtures
open Semctl.Tests.CliHarness

/// Long enough for a slow CI machine; waits end as soon as the run happens.
let private patience = TimeSpan.FromSeconds 20.0

/// A watch running on a thread of its own, with what it wrote and the exit code of each run.
type private Watching private (json: bool, run: Watch.Changes -> CancellationToken -> (int -> unit) -> Ctx -> Outcome) =
    let out = new StringWriter()
    let err = new StringWriter()
    let runs = new SemaphoreSlim(0)
    let codes = ConcurrentQueue<int>()
    let stop = new CancellationTokenSource()
    let changes = new Watch.Changes()

    let ctx: Ctx = {
        In = TextReader.Null
        Out = TextWriter.Synchronized out
        Err = TextWriter.Synchronized err
        Json = json
        GetEnv = fun _ -> None
        Connector = XmlaFakes.NoConnections()
    }

    let task =
        Task.Run(fun () ->
            run
                changes
                stop.Token
                (fun code ->
                    codes.Enqueue code
                    runs.Release() |> ignore)
                ctx)

    new(options, scope, json, command) =
        new Watching(
            json,
            fun changes token onRun ctx -> Watch.runWithChanges changes options token onRun ctx scope command
        )

    new(options, model, outputs, command: Ctx -> CommandInputs -> Outcome) =
        new Watching(true, fun _ token onRun ctx -> Watch.runWithInputs options token onRun ctx model outputs command)

    member _.Changes = changes

    /// Wait for the next run (true) or give up after `timeout` (false).
    member _.NextRun(timeout: TimeSpan) = runs.Wait timeout

    member _.Runs = codes.Count
    member _.Codes = List.ofSeq codes

    /// Cancel (Ctrl+C) and return the outcome, stdout and stderr.
    member _.Stop() =
        stop.Cancel()

        if not (task.Wait patience) then
            failtest "the watch didn't stop when cancelled"

        task.Result, out.ToString(), err.ToString()

    interface IDisposable with
        member _.Dispose() =
            stop.Cancel()
            task.Wait patience |> ignore
            (changes :> IDisposable).Dispose()

let private quiet = {
    Watch.Options.defaults with
        Debounce = TimeSpan.FromMilliseconds 100.0
        Poll = None
        UseWatcher = false
}

let private expectRun (w: Watching) (what: string) =
    Expect.isTrue (w.NextRun patience) $"expected a run: {what}"

let private expectNoRun (w: Watching) (wait: TimeSpan) (what: string) =
    Expect.isFalse (w.NextRun wait) $"expected no run: {what}"

/// A TMDL model in a temp folder; returns its root.
let private tmdlModel (t: TempDir) =
    let root = t.Combine "Model"
    TmdlSerializer.SerializeDatabaseToFolder(sampleDatabase (), root)
    root

/// `sm validate <model>` as the watch runs it.
let private validateCommand (model: string) =
    let args =
        ArgumentParser.Create<ValidateCommand.Args>().ParseCommandLine([| model |])

    fun (c: Ctx) -> ValidateCommand.run c args

/// A change a poller sees too: the file grows.
let private touch (file: string) = File.AppendAllText(file, "\n")

[<Tests>]
let tests =
    testList "watch" [
        testList "what counts as a change" [
            let folder = Path.Combine(Path.GetTempPath(), "semctl-watch-scope", "Model")

            let scope = {
                Watch.Scope.empty with
                    Folders = [ folder, InputDirectory.Model Tmdl ]
                    Files = [ Path.Combine(Path.GetTempPath(), "semctl-watch-scope", "rules.json") ]
                    Exclude = [ Path.Combine(folder, "results.trx") ]
            }

            let at (parts: string list) =
                Path.Combine(Array.ofList (folder :: parts))

            testCase "files in the folder, at any depth"
            <| fun () ->
                Expect.isTrue (Watch.concerns scope (at [ "model.tmdl" ])) ""
                Expect.isTrue (Watch.concerns scope (at [ "tables"; "Sales.tmdl" ])) ""

            testCase "the single files, and nothing else beside them"
            <| fun () ->
                Expect.isTrue
                    (Watch.concerns scope (Path.Combine(Path.GetTempPath(), "semctl-watch-scope", "rules.json")))
                    ""

                Expect.isFalse
                    (Watch.concerns scope (Path.Combine(Path.GetTempPath(), "semctl-watch-scope", "other.json")))
                    ""

            testCase "outside the folder, including a sibling whose name starts the same"
            <| fun () ->
                Expect.isFalse (Watch.concerns scope (Path.Combine(Path.GetTempPath(), "elsewhere.tmdl"))) ""

                Expect.isFalse
                    (Watch.concerns scope (Path.Combine(Path.GetTempPath(), "semctl-watch-scope", "Model2", "x.tmdl")))
                    ""

            testCase "hidden folders: .git, .pbi"
            <| fun () ->
                Expect.isFalse (Watch.concerns scope (at [ ".git"; "index" ])) ""
                Expect.isFalse (Watch.concerns scope (at [ ".pbi"; "cache.abf" ])) ""

            testCase "editors' temporary files"
            <| fun () ->
                for name in
                    [
                        "model.tmdl~"
                        ".#model.tmdl"
                        "#model.tmdl#"
                        "~$model.tmdl"
                        "model.tmdl.swp"
                        ".model.tmdl.swx"
                        "4913"
                        "model.tmdl.tmp"
                        "model.tmdl___jb_tmp___"
                        "model.tmdl.crswap"
                    ] do
                    Expect.isFalse (Watch.concerns scope (at [ name ])) name

            testCase "the command's own outputs"
            <| fun () -> Expect.isFalse (Watch.concerns scope (at [ "results.trx" ])) ""

            testCase "report writes inside watched folders are ignored from creation through rename"
            <| fun () ->
                use t = new TempDir()
                let report = t.Combine "results.trx"

                let watched =
                    Watch.Scope.ofLocal (Set.singleton (LocalInput.Directory(t.Path, InputDirectory.Model Tmdl))) [
                        report
                    ]

                let mutable paths = [||]

                let written =
                    ReportOutput.write report (fun stream ->
                        stream.WriteByte 1uy
                        paths <- Directory.GetFiles t.Path)

                Expect.isOk written "report written"
                Expect.isTrue (File.Exists report) "final file"
                Expect.isNonEmpty paths "observed the write"

                for path in Array.append paths [| report |] do
                    Expect.isFalse (Watch.concerns watched path) path

            testCase "watch ignores an output reached through a different alias of the same folder"
            <| fun () ->
                if not (OperatingSystem.IsWindows()) then
                    use t = new TempDir()
                    let folder, alias = t.Combine "model", t.Combine "alias"
                    Directory.CreateDirectory folder |> ignore
                    Directory.CreateSymbolicLink(alias, folder) |> ignore

                    for root, destination in [ folder, alias; alias, folder ] do
                        let output = Path.Combine(destination, "issues.tmdl")

                        let watched =
                            Watch.Scope.ofLocal (Set.singleton (LocalInput.Directory(root, InputDirectory.Model Tmdl))) [
                                output
                            ]

                        let observed = Path.Combine(root, "issues.tmdl")
                        Expect.isFalse (Watch.concerns watched observed) observed
                        Expect.isTrue (Watch.concerns watched (Path.Combine(root, "model.tmdl"))) "model still watched"
        ]

        testList "a model's scope" [
            testCase "a .bim file is that one file"
            <| fun () ->
                use t = new TempDir()
                let bim = t.Combine "m.bim"
                File.WriteAllText(bim, JsonSerializer.SerializeDatabase(sampleDatabase ()))

                match Watch.Scope.ofModel bim with
                | Ok scope ->
                    Expect.equal scope.Folders [] ""
                    Expect.equal scope.Files [ Path.GetFullPath bim ] ""
                | Error e -> failtestf "%A" e

            testCase "a TMDL folder is the folder"
            <| fun () ->
                use t = new TempDir()
                let root = tmdlModel t

                match Watch.Scope.ofModel root with
                | Ok scope -> Expect.equal scope.Folders [ Path.GetFullPath root, InputDirectory.Model Tmdl ] ""
                | Error e -> failtestf "%A" e

            testCase "a .pbip project covers the semantic model and the links used to find it"
            <| fun () ->
                use t = new TempDir()
                let sm = writePbipProject t.Path "Sales"

                let project = t.Combine "Sales.pbip"

                match Watch.Scope.ofModel project with
                | Ok scope ->
                    Expect.isTrue (Watch.concerns scope project) "project file"
                    Expect.isTrue (Watch.concerns scope (t.Combine("Sales.Report", "definition.pbir"))) "report link"
                    Expect.isFalse (Watch.concerns scope (t.Combine("Sales.Report", "report.json"))) "report layout"
                    Expect.isTrue (Watch.concerns scope (Path.Combine(sm, "definition.pbism"))) "model metadata"
                    Expect.isTrue (Watch.concerns scope (Path.Combine(sm, "definition", "model.tmdl"))) "model"
                | Error e -> failtestf "%A" e

            testCase "a server model has no files to watch"
            <| fun () ->
                match Watch.modelScope "xmla:localhost;Sales" with
                | Error(RemoteSourceUnsupported _) -> ()
                | other -> failtestf "expected remote-source-unsupported, got %A" other
        ]

        testList "shared input discovery" [
            testCase "directory rules agree for change events, polling and future report destinations"
            <| fun () ->
                use t = new TempDir()
                let root = tmdlModel t
                let suites, data = t.Combine ".sm-tests", t.Combine "data"

                for path, included in
                    [
                        Path.Combine(root, "tables", "New.tmdl"), true
                        Path.Combine(root, "notes.json"), false
                        Path.Combine(suites, "sub", "new.test.YML"), true
                        Path.Combine(suites, "unrelated.json"), false
                        Path.Combine(data, "Table.CSV"), true
                        Path.Combine(data, "Table.json"), true
                        Path.Combine(data, "sub", "Other.csv"), false
                        Path.Combine(data, "notes.txt"), false
                    ] do
                    let inputs = CommandInputs([ root ], [ Some path ])
                    inputs.Suites suites
                    inputs.Fixtures data
                    let scope = Watch.Scope.ofLocal inputs.Local []
                    Expect.equal (Watch.concerns scope path) included path
                    Expect.equal (ReportOutput.checkInputs inputs |> Result.isError) included $"new destination {path}"
                    write path "test"
                    Expect.equal (Watch.snapshot scope |> Map.containsKey path) included $"poll {path}"
                    Expect.equal (ReportOutput.checkInputs inputs |> Result.isError) included $"existing {path}"

            testCase "a suite contributes relative files and both levels of fixture directories"
            <| fun () ->
                use t = new TempDir()
                let suite = t.Combine("specs", "s.test.yaml")
                let query, expected = t.Combine "query.dax", t.Combine "expected.csv"
                write query "EVALUATE ROW (\"K\", 1)"
                write expected "K\n1\n"

                write
                    suite
                    """data: ../default
tests:
  - name: example
    data: ../local
    query_file: ../query.dax
    expect: { file: ../expected.csv }
"""

                for path in
                    [
                        suite
                        query
                        expected
                        t.Combine("default", "a.csv")
                        t.Combine("local", "b.json")
                    ] do
                    let inputs = CommandInputs([], [ Some path ])

                    TestSuite.loadWith inputs.File inputs.Fixtures suite
                    |> fun result -> Expect.isOk result "valid suite"

                    Expect.isTrue (Watch.concerns (Watch.Scope.ofLocal inputs.Local []) path) path
                    Expect.isError (ReportOutput.checkInputs inputs) path
        ]

        testList "JSON Lines" [
            testCase "each document on one line"
            <| fun () ->
                let text = "{\n  \"a\": 1,\n  \"b\": [ 1, 2 ]\n}\n{ \"c\": \"x y\" }\r\n"
                Expect.equal (Watch.toJsonLines text) [ """{"a":1,"b":[1,2]}"""; """{"c":"x y"}""" ] ""

            testCase "no output, no lines"
            <| fun () -> Expect.equal (Watch.toJsonLines "  \n") [] ""

            testCase "text that isn't JSON stays one line"
            <| fun () -> Expect.equal (Watch.toJsonLines "oops\nmore\n") [ "oops more" ] ""
        ]

        testSequenced
        <| testList "runs" [
            testCase "a burst of changes is one run"
            <| fun () ->
                use w = new Watching(quiet, Watch.Scope.empty, false, (fun _ -> Done))
                expectRun w "the first run"

                for _ in 1..5 do
                    w.Changes.Notify()
                    Thread.Sleep 10

                expectRun w "after the burst"
                expectNoRun w (TimeSpan.FromMilliseconds 600.0) "the burst was one run"
                let outcome, _, _ = w.Stop()
                Expect.equal outcome Done "Ctrl+C: exit 0"
                Expect.equal w.Runs 2 ""

            testCase "changes during a run mean exactly one more run"
            <| fun () ->
                let started = new ManualResetEventSlim(false)
                let release = new ManualResetEventSlim(false)
                let mutable count = 0

                let command (_: Ctx) =
                    if Interlocked.Increment(&count) = 2 then
                        started.Set()
                        release.Wait patience |> ignore

                    Done

                use w = new Watching(quiet, Watch.Scope.empty, false, command)
                expectRun w "the first run"
                w.Changes.Notify()
                Expect.isTrue (started.Wait patience) "the second run started"

                for _ in 1..3 do
                    w.Changes.Notify()

                release.Set()
                expectRun w "the second run"
                expectRun w "one more, for the changes during it"
                expectNoRun w (TimeSpan.FromMilliseconds 600.0) "and no more"
                w.Stop() |> ignore

            testCase "a usage error on the first run ends the watch with it"
            <| fun () ->
                use w =
                    new Watching(quiet, Watch.Scope.empty, false, (fun _ -> UsageError "unknown rule 'x'"))

                let outcome, _, err = w.Stop()
                Expect.equal outcome (DoneWith ExitCode.usage) ""
                Expect.stringContains err "unknown rule" ""

            testCase "a later failure is reported, and the watch goes on (JSON: one line each)"
            <| fun () ->
                let mutable count = 0

                let command (c: Ctx) =
                    match Interlocked.Increment(&count) with
                    | 2 -> Failed(LoadFailed("m", "half-saved"))
                    | 3 -> failwith "boom"
                    | _ ->
                        Output.writeJson c.Out (Output.obj [ "ok", Output.bool true ])
                        Done

                use w = new Watching(quiet, Watch.Scope.empty, true, command)
                expectRun w "the first run"

                for _ in 1..3 do
                    w.Changes.Notify()
                    expectRun w "another run"

                let outcome, out, err = w.Stop()
                Expect.equal outcome Done ""
                Expect.equal w.Codes [ ExitCode.ok; ExitCode.input; ExitCode.internalError; ExitCode.ok ] ""
                Expect.equal err "" "JSON mode writes nothing to stderr"

                let lines = out.Replace("\r\n", "\n").TrimEnd('\n').Split('\n')
                Expect.equal lines.Length 4 out

                let codes =
                    lines
                    |> Array.map (fun l ->
                        use doc = JsonDocument.Parse l

                        match doc.RootElement.TryGetProperty "error" with
                        | true, e -> e.GetProperty("code").GetString()
                        | _ -> "ok")

                Expect.equal codes [| "ok"; "load-failed"; "internal"; "ok" |] ""

            testCase "text mode says what it watches, on stderr"
            <| fun () ->
                use t = new TempDir()
                let root = tmdlModel t

                match Watch.Scope.ofModel root with
                | Error e -> failtestf "%A" e
                | Ok scope ->
                    use w = new Watching(quiet, scope, false, validateCommand root)
                    expectRun w "the first run"
                    let _, out, err = w.Stop()
                    Expect.stringContains out "No issues." ""
                    Expect.stringContains err "watching" ""
                    Expect.stringContains err "Ctrl+C" ""
        ]

        testSequenced
        <| testList "on disk" [
            let watchModel (options: Watch.Options) (body: string -> Watching -> unit) =
                use t = new TempDir()
                let root = tmdlModel t

                match Watch.Scope.ofModel root with
                | Error e -> failtestf "%A" e
                | Ok scope ->
                    use w = new Watching(options, scope, true, validateCommand root)
                    expectRun w "the first run"
                    body root w
                    let outcome, out, _ = w.Stop()
                    Expect.equal outcome Done ""

                    for line in out.Replace("\r\n", "\n").TrimEnd('\n').Split('\n') do
                        use doc = JsonDocument.Parse line
                        Expect.equal (doc.RootElement.GetProperty("command").GetString()) "validate" line

            testCase "FileSystemWatcher: saving a file runs again"
            <| fun () ->
                watchModel { quiet with UseWatcher = true } (fun root w ->
                    touch (Path.Combine(root, "model.tmdl"))
                    expectRun w "after the save")

            testCase "FileSystemWatcher alone follows a discovered project config under .semctl"
            <| fun () ->
                use t = new TempDir()
                let model, rules = t.Combine "Sales.bim", t.Combine(".semctl", "bpa.json")
                let db = sampleDatabase ()
                write model (JsonSerializer.SerializeDatabase db)
                write rules "[]"

                let opts = {
                    Bpa.RuleOptions.defaults with
                        BuiltIn = false
                }

                let run _ (inputs: CommandInputs) =
                    match
                        inputs.Resolve model
                        |> Result.bind (fun source -> Bpa.collectRulesWith inputs.File source db opts)
                    with
                    | Ok _ -> Done
                    | Error e -> Failed e

                use w = new Watching({ quiet with UseWatcher = true }, model, [], run)
                expectRun w "initial discovery"
                touch rules
                expectRun w "discovered file changed"
                Expect.isTrue (w.Codes |> List.forall ((=) ExitCode.ok)) "rule collection succeeds"

            testCase "polling alone: saving a file runs again"
            <| fun () ->
                watchModel
                    {
                        quiet with
                            Poll = Some(TimeSpan.FromMilliseconds 100.0)
                    }
                    (fun root w ->
                        touch (Path.Combine(root, "model.tmdl"))
                        expectRun w "after the save")

            // Counting runs, or their absence, is left to polling, which is deterministic: a file system
            // watcher may report a change late or twice (macOS FSEvents batches events), and that only
            // ever means a harmless extra run.
            let polling = {
                quiet with
                    Poll = Some(TimeSpan.FromMilliseconds 75.0)
            }

            testCase "a changed suite drops its old reference and recovers when the new query appears"
            <| fun () ->
                use t = new TempDir()
                let model = tmdlModel t

                let suite, oldFile, newFile =
                    t.Combine "s.test.yaml", t.Combine "old.dax", t.Combine "new.dax"

                let pointAt name =
                    write suite $"tests:\n  - name: example\n    query_file: {name}\n    expect: {{ rows: 1 }}\n"

                write oldFile "EVALUATE ROW (\"K\", 1)"
                pointAt "old.dax"

                let run _ (inputs: CommandInputs) =
                    match TestSuite.loadWith inputs.File inputs.Fixtures suite with
                    | Ok _ -> Done
                    | Error _ -> DoneWith ExitCode.input

                use w = new Watching(polling, model, [], run)
                expectRun w "initial suite"
                pointAt "new.dax"
                expectRun w "changed suite"
                touch oldFile
                expectNoRun w (TimeSpan.FromMilliseconds 500.0) "old query no longer read"
                write newFile "EVALUATE ROW (\"K\", 2)"
                expectRun w "missing query created"
                touch newFile
                expectRun w "new query edited"
                Expect.equal w.Codes [ ExitCode.ok; ExitCode.input; ExitCode.ok; ExitCode.ok ] "repair"

            testCase "a new dependency edited before its watcher starts causes one more run"
            <| fun () ->
                use t = new TempDir()
                let model, query = tmdlModel t, t.Combine "q.dax"
                write query "before"

                let run _ (inputs: CommandInputs) =
                    inputs.File query

                    if File.ReadAllText query = "before" then
                        write query "after the read"

                    Done

                use w = new Watching(quiet, model, [], run)
                expectRun w "first read"
                expectRun w "change during discovery"
                expectNoRun w (TimeSpan.FromMilliseconds 350.0) "already current"

            testCase "replacing a polling scope retains an edit to an existing input during the run"
            <| fun () ->
                use t = new TempDir()
                let model, file, extra = tmdlModel t, t.Combine "rules.json", t.Combine "extra.json"
                write file "first"

                let run _ (inputs: CommandInputs) =
                    inputs.File file

                    match File.ReadAllText file with
                    | "first" -> ()
                    | "second" ->
                        inputs.File extra
                        write file "third"
                    | _ -> inputs.File extra

                    Done

                use w = new Watching(polling, model, [], run)
                expectRun w "initial subscription"
                write file "second"
                expectRun w "the run that discovers another file"
                expectRun w "the change before the next poll"
                expectNoRun w (TimeSpan.FromMilliseconds 350.0) "only one follow-up"

            testCase "relinking a PBIP through a broken intermediate state switches the watched model"
            <| fun () ->
                use t = new TempDir()
                let original = writePbipProject t.Path "Sales"
                let replacement = t.Combine "Other.SemanticModel"

                let project, link =
                    t.Combine "Sales.pbip", t.Combine("Sales.Report", "definition.pbir")

                let run _ (inputs: CommandInputs) =
                    match inputs.Resolve project with
                    | Ok _ -> Done
                    | Error e -> Failed e

                use w = new Watching(polling, project, [], run)
                expectRun w "initial project"
                write link "{"
                expectRun w "broken report link"
                write link (pbirByPath "../Other.SemanticModel")
                expectRun w "new model not yet available"
                writePbipProject t.Path "Other" |> ignore
                expectRun w "new model created without another link edit"
                touch (Path.Combine(original, "definition", "model.tmdl"))
                expectNoRun w (TimeSpan.FromMilliseconds 500.0) "old model"
                touch (Path.Combine(replacement, "definition", "model.tmdl"))
                expectRun w "new model"

                Expect.equal
                    w.Codes
                    [ ExitCode.ok; ExitCode.input; ExitCode.input; ExitCode.ok; ExitCode.ok ]
                    "model resolution"

            testCase "an editor's save-rename runs once"
            <| fun () ->
                watchModel
                    {
                        quiet with
                            UseWatcher = false
                            Poll = Some(TimeSpan.FromMilliseconds 100.0)
                    }
                    (fun root w ->
                        let file = Path.Combine(root, "model.tmdl")
                        let temp = file + ".tmp"
                        File.WriteAllText(temp, File.ReadAllText file + "\n")
                        File.Move(temp, file, true)
                        expectRun w "after the save"
                        expectNoRun w (TimeSpan.FromMilliseconds 800.0) "one save, one run")

            testCase "temporary files and hidden folders don't run it; a real change still does"
            <| fun () ->
                watchModel
                    {
                        quiet with
                            UseWatcher = false
                            Poll = Some(TimeSpan.FromMilliseconds 100.0)
                    }
                    (fun root w ->
                        File.WriteAllText(Path.Combine(root, "model.tmdl.swp"), "x")
                        File.WriteAllText(Path.Combine(root, "model.tmdl~"), "x")
                        Directory.CreateDirectory(Path.Combine(root, ".pbi")) |> ignore
                        File.WriteAllText(Path.Combine(root, ".pbi", "cache.abf"), "x")
                        expectNoRun w (TimeSpan.FromMilliseconds 800.0) "nothing that counts changed"
                        touch (Path.Combine(root, "model.tmdl"))
                        expectRun w "after a real change")

            testCase "files outside the model don't run it"
            <| fun () ->
                watchModel
                    {
                        quiet with
                            UseWatcher = false
                            Poll = Some(TimeSpan.FromMilliseconds 100.0)
                    }
                    (fun root w ->
                        File.WriteAllText(Path.Combine(Path.GetDirectoryName root, "notes.txt"), "x")
                        expectNoRun w (TimeSpan.FromMilliseconds 800.0) "outside the model")
        ]

        testList "the command line" [
            testCase "a server model: refused"
            <| fun () ->
                let r = semctl [ "validate"; "xmla:localhost;Sales"; "--watch" ]
                Expect.equal r.Code ExitCode.input r.Err
                Expect.stringContains r.Err "--watch" ""

            testCase "a missing model: refused"
            <| fun () ->
                use t = new TempDir()
                let r = semctl [ "lint"; t.Combine "nope"; "--watch" ]
                Expect.equal r.Code ExitCode.input r.Err

            testCase "lint --fix --save: refused (it would change what it watches)"
            <| fun () ->
                use t = new TempDir()
                let root = tmdlModel t
                let r = semctl [ "lint"; root; "--watch"; "--fix"; "--save" ]
                Expect.equal r.Code ExitCode.usage r.Err

            testCase "bpa rules: refused"
            <| fun () ->
                use t = new TempDir()
                let root = tmdlModel t
                let r = semctl [ "bpa"; "--watch"; "rules"; "list"; root ]
                Expect.equal r.Code ExitCode.usage r.Err

            testCase "a usage error stops at once, as JSON with --json"
            <| fun () ->
                use t = new TempDir()
                let root = tmdlModel t
                let r = semctl [ "validate"; root; "--watch"; "--rule"; "bogus"; "--json" ]
                Expect.equal r.Code ExitCode.usage r.Out
                let doc = json r
                Expect.equal (doc.GetProperty("error").GetProperty("code").GetString()) "usage" ""

            testCase "test run with a server model: refused"
            <| fun () ->
                for extra in [ []; [ "--data"; "fixtures" ] ] do
                    let r = semctl ([ "test"; "run"; "xmla:localhost;Sales"; "--watch" ] @ extra)
                    Expect.equal r.Code ExitCode.input r.Err

            testCase "--watch is in each command's help"
            <| fun () ->
                for command in [ [ "validate" ]; [ "lint" ]; [ "bpa" ]; [ "test"; "run" ] ] do
                    let r = semctl (command @ [ "--help" ])
                    Expect.stringContains r.Out "--watch" (String.concat " " command)
        ]
    ]
