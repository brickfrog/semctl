module Semctl.Cli.BpaCommand

open System
open System.IO
open System.Text.Json.Nodes
open Argu
open Semctl
open Semctl.Prelude
open Semctl.BpaRules
open Semctl.Cli.Output
open Semctl.Cli.Common

/// One-line description, shown in `sm --help`.
let summary =
    "check the model against Best Practice Analyzer rules (exit 1: findings)."

type Args =
    | [<MainCommand>] Model of path: string
    | [<AltCommandLine("-r")>] Rules of file: string
    | [<CustomCommandLine("--no-builtin"); AltCommandLine("--no-default-rules")>] No_Default_Rules
    | No_Model_Rules
    | Min_Severity of level: int
    | [<AltCommandLine("-c")>] Category of category: string
    | List_Rules
    | Trx of path: string
    | Sarif of file: string
    | Fail_On of level: string
    | Ci of system: string
    | Builtin_Only
    | No_Config
    | Allow_External_Rules
    | Path of pattern: string
    | Watch
    | Fix
    | Save
    | Save_To of path: string
    | Force
    | Stat
    | Name_Only
    | Vpax of file: string
    | [<CliPrefix(CliPrefix.None); CustomCommandLine("rules")>] Rules_Cmd of ParseResults<BpaRulesCommand.Args>

    interface IArgParserTemplate with
        member this.Usage =
            match this with
            | Model _ -> "model path (.bim, TMDL folder, .SemanticModel folder, .pbip, ...)."
            | Rules _ -> BpaRulesCommand.SourceUsage.rules
            | No_Default_Rules -> BpaRulesCommand.SourceUsage.noBuiltin
            | No_Model_Rules -> BpaRulesCommand.SourceUsage.noModelRules
            | Min_Severity _ -> "only run rules of at least this severity (1 info, 2 warning, 3 error)."
            | Category _ -> "only run rules in this category (repeatable or comma-separated)."
            | List_Rules -> "list the rules that would run, and whether each is supported, instead of running them."
            | Trx _ -> "also write the results as a VSTest .trx file (one test per rule), e.g. for Azure DevOps."
            | Sarif _ -> Semctl.Cli.Sarif.usage
            | Fail_On _ -> "exit 1 if any finding is this severe or more: error, warning or info (default: error)."
            | Ci _ -> $"also write CI annotations to stderr: {Findings.Ci.names}."
            | Builtin_Only -> BpaRulesCommand.SourceUsage.builtinOnly
            | No_Config -> BpaRulesCommand.SourceUsage.noConfig
            | Allow_External_Rules -> BpaRulesCommand.SourceUsage.allowExternal
            | Path _ ->
                "only report findings on objects whose reference matches: a glob (`measure:Sales/*`, `*:Sales/*`) "
                + "or a prefix (`column:`); repeatable or comma-separated."
            | Rules_Cmd _ -> "list, show, add or remove rules, and ignore rules on objects: `sm bpa rules --help`."
            | Watch -> Semctl.Cli.Watch.usage
            | Fix ->
                "apply the rules' fix expressions to their findings (a dry run unless --save or --save-to); "
                + "what can't be applied exactly is listed, not done."
            | Save -> "with --fix: " + Mutation.Usage.save
            | Save_To _ -> "with --fix: " + Mutation.Usage.saveTo
            | Force ->
                "with --fix: "
                + Mutation.Usage.force
                + " Also lets a Delete() fix remove what a report next to the model uses."
            | Stat -> "with --fix: " + Mutation.Usage.stat
            | Name_Only -> "with --fix: " + Mutation.Usage.nameOnly
            | Vpax _ ->
                "read VertiPaq Analyzer statistics from this .vpax file, for rules that read Vertipaq_* annotations "
                + "(`GetAnnotation(\"Vertipaq_Cardinality\")`); the model itself is not changed."

let private severityName (s: int) =
    if s >= 3 then "error"
    elif s = 2 then "warning"
    else "info"

let private scopesText (r: Rule) =
    (r.Scopes |> List.map Scope.name) @ r.UnknownScopes |> String.concat ", "

/// Unsupported or failed rules: (rule, stage, error).
let private problems (results: Bpa.RuleResult list) =
    results
    |> List.choose (fun r ->
        match r.Status with
        | Bpa.Unsupported e -> Some(r.Rule, "compile", e)
        | Bpa.Failed e -> Some(r.Rule, "evaluate", e)
        | _ -> None)

let private severityOf (s: int) =
    if s >= 3 then Findings.Severity.Error
    elif s = 2 then Findings.Severity.Warning
    else Findings.Severity.Info

/// A BPA finding in the shared envelope (see Findings.fs): code = rule ID, message = rule name.
let toFinding (f: Bpa.Finding) : Findings.Finding = {
    Findings.about f.Ref (severityOf f.Rule.Severity) "bpa" f.Rule.Id f.Rule.Name with
        Object = f.ObjectName
        RuleName = Some f.Rule.Name
        Category = Option.ofObj f.Rule.Category |> Option.filter (String.IsNullOrWhiteSpace >> not)
}

let private findingJson (f: Bpa.Finding) = Findings.findingJson (toFinding f)

let private ruleJson (r: Rule) (support: Result<unit, string>) =
    obj [
        "id", str r.Id
        "name", str r.Name
        "category", str r.Category
        "severity", num r.Severity
        "scope", str (scopesText r)
        "expression", str r.Expression
        "description", optStr r.Description
        "source", str (RuleSource.describe r.Source)
        "supported", bool (Result.isOk support)
        "error",
        (match support with
         | Error e -> str e
         | Ok() -> null)
    ]

type private Summary = {
    Rules: int
    Evaluated: int
    Findings: Bpa.Finding list
    Ignored: int
    Unsupported: int
    Skipped: int
}

let private summarize (results: Bpa.RuleResult list) = {
    Rules = results.Length
    Evaluated = results |> List.filter (fun r -> r.Status = Bpa.Evaluated) |> List.length
    Findings =
        results
        |> List.collect (fun r -> r.Findings)
        |> List.sortBy (fun f -> -f.Rule.Severity)
    Ignored = results |> List.sumBy (fun r -> r.Ignored.Length)
    Unsupported = (problems results).Length
    Skipped =
        results
        |> List.filter (fun r ->
            match r.Status with
            | Bpa.Skipped _
            | Bpa.Disabled -> true
            | _ -> false)
        |> List.length
}

let private countSeverity (s: Summary) (pred: int -> bool) =
    s.Findings |> List.filter (fun f -> pred f.Rule.Severity) |> List.length

let private resultsJson
    (duration: TimeSpan)
    (model: string)
    (results: Bpa.RuleResult list)
    (collected: Bpa.CollectedRules)
    =
    let s = summarize results

    Findings.envelope "bpa" duration (s.Findings |> List.map toFinding) [
        "model", str model
        "rulesEvaluated", num s.Evaluated
        "violations", num s.Findings.Length
        "ignored", arr (results |> List.collect (fun r -> r.Ignored) |> List.map findingJson)
        "ruleErrors",
        arr [
            for rule, stage, error in problems results ->
                obj [
                    "ruleId", str rule.Id
                    "ruleName", str rule.Name
                    "stage", str stage
                    "error", str error
                ]
        ]
        "skippedRules",
        arr [
            for r in results do
                match r.Status with
                | Bpa.Skipped level ->
                    obj [
                        "ruleId", str r.Rule.Id
                        "ruleName", str r.Rule.Name
                        "reason", str $"needs compatibility level {level}"
                    ]
                | Bpa.Disabled ->
                    obj [
                        "ruleId", str r.Rule.Id
                        "ruleName", str r.Rule.Name
                        "reason", str "ignored by the model's annotation"
                    ]
                | _ -> ()
        ]
        yield! BpaRulesCommand.collectedFields collected
        "rules",
        obj [
            "total", num s.Rules
            "evaluated", num s.Evaluated
            "ignoredFindings", num s.Ignored
            "errors", num s.Unsupported
            "skipped", num s.Skipped
        ]
    ]

/// severity  ref  ruleId  rule name, then a summary line. Problems with rules go to stderr.
let private resultsText (ctx: Ctx) (results: Bpa.RuleResult list) =
    for rule, stage, error in problems results do
        let what = if stage = "compile" then "not supported" else "failed"
        ctx.Err.WriteLine $"sm: bpa: rule {rule.Id} ({rule.Name}) {what}: {error}"

    let s = summarize results

    let width =
        s.Findings
        |> List.map (fun f -> (ObjectRef.format f.Ref).Length)
        |> List.fold max 0

    for f in s.Findings do
        let r = (ObjectRef.format f.Ref).PadRight width
        ctx.Out.WriteLine $"{(severityName f.Rule.Severity).PadRight 7}  {r}  {f.Rule.Id}  {f.Rule.Name}"

    let bySeverity =
        [
            countSeverity s (fun x -> x >= 3), "error"
            countSeverity s (fun x -> x = 2), "warning"
            countSeverity s (fun x -> x <= 1), "info"
        ]
        |> List.filter (fun (n, _) -> n > 0)
        |> List.map (fun (n, w) -> if w = "info" then $"{n} info" else plural n w)
        |> String.concat ", "

    let parts = [
        if s.Findings.IsEmpty then
            "No findings"
        else
            let findings = plural s.Findings.Length "finding"
            $"{findings} ({bySeverity})"
        let checkedRules = plural s.Evaluated "rule"
        $"{checkedRules} checked"

        if s.Ignored > 0 then
            $"{s.Ignored} ignored by annotations"

        if s.Unsupported > 0 then
            let unsupported = plural s.Unsupported "rule"
            $"{unsupported} unsupported"

        if s.Skipped > 0 then
            $"{s.Skipped} skipped"
    ]

    ctx.Out.WriteLine(String.concat "; " parts)

let private rulesText (out: TextWriter) (rules: (Rule * Result<unit, string>) list) =
    let width = rules |> List.map (fun (r, _) -> r.Id.Length) |> List.fold max 0

    for r, support in rules do
        let status =
            match support with
            | Ok() -> ""
            | Error e -> $"  [unsupported: {e}]"

        out.WriteLine
            $"{r.Id.PadRight width}  {r.Severity}  {r.Category}  {r.Name}  ({scopesText r}; {RuleSource.describe r.Source}){status}"

/// The results as a VSTest results file: one test per rule.
let trx (modelPath: string) (started: DateTime) (results: Bpa.RuleResult list) =
    let finished = DateTime.Now
    let timestamp = started.ToString("o")

    let outcome (r: Bpa.RuleResult) =
        match r.Status with
        | Bpa.Evaluated when r.Findings.IsEmpty -> "Passed", Trx.EntryOutput.None
        | Bpa.Evaluated ->
            let objects =
                r.Findings
                |> List.map (fun f -> $"{f.ObjectName} ({f.ObjectType})")
                |> String.concat "\n"

            let count = plural r.Findings.Length "object"
            "Failed", Trx.EntryOutput.ErrorInfo($"{count} in violation of rule \"{r.Rule.Name}\"", Some objects)
        | Bpa.Unsupported e -> "Inconclusive", Trx.EntryOutput.ErrorInfo($"Rule not supported: {e}", Some "")
        | Bpa.Failed e -> "Inconclusive", Trx.EntryOutput.ErrorInfo($"Rule failed: {e}", Some "")
        | Bpa.Skipped level ->
            "NotExecuted", Trx.EntryOutput.ErrorInfo($"Rule needs compatibility level {level}", Some "")
        | Bpa.Disabled -> "NotExecuted", Trx.EntryOutput.ErrorInfo("Rule ignored by the model's annotation", Some "")

    let entries: Trx.Entry list = [
        for r in results ->
            let o, output = outcome r

            {
                TestName = $"{r.Rule.Id}: {r.Rule.Name}"
                Storage = modelPath
                CodeBase = modelPath
                AdapterTypeName = "executor://semctl/bpa"
                ClassName = if r.Rule.Category = "" then "BPA" else r.Rule.Category
                MethodName = r.Rule.Id
                Outcome = o
                Duration = TimeSpan.Zero
                Output = output
                TestId = Trx.stableGuid ("test:" + r.Rule.Id)
                ExecutionId = Trx.stableGuid ("execution:" + r.Rule.Id + timestamp)
            }
    ]

    Trx.render {
        RunId = Guid.NewGuid()
        RunName = $"sm bpa {Path.GetFileName modelPath}"
        Started = started
        Finished = finished
        ComputerName = Environment.MachineName
        Entries = entries
        RunInfos = []
    }

/// The results as SARIF: the rules that ran, every finding, and the rules that couldn't run as
/// notifications. Findings ignored by annotations are left out, as they are from "findings" (code
/// scanning doesn't document SARIF suppressions, so they could show up as open alerts).
let sarif (modelPath: string) (source: ModelSource) (results: Bpa.RuleResult list) =
    let index = SourceLocations.build source

    let rules = [
        for r in results ->
            let rule = r.Rule

            {
                Sarif.Rule.Id = rule.Id
                Sarif.Rule.ShortDescription = rule.Name
                Sarif.Rule.FullDescription = rule.Description |> Option.filter (String.IsNullOrWhiteSpace >> not)
                Sarif.Rule.Level = Some(severityOf rule.Severity)
                Sarif.Rule.HelpUri = Sarif.helpUri rule.LearnMoreUrl
                Sarif.Rule.Category = Option.ofObj rule.Category
            }
    ]

    let findings = (summarize results).Findings |> List.map toFinding

    let notifications = [
        for rule, stage, error in problems results ->
            {
                Sarif.Notification.RuleId = rule.Id
                Sarif.Notification.Level = Findings.Severity.Warning
                Sarif.Notification.Message =
                    if stage = "compile" then
                        $"rule not supported: {error}"
                    else
                        $"rule failed: {error}"
            }
    ]

    Sarif.log (Sarif.rootFor modelPath) rules (Sarif.modelItems index findings) notifications

/// A --path pattern: a glob (* and ?) over the whole reference, or else a prefix of it.
/// Case-insensitive, like names in Tabular.
let private pathMatcher (pattern: string) : ObjectRef -> bool =
    if pattern.Contains '*' || pattern.Contains '?' then
        let rx =
            Text.RegularExpressions.Regex(
                "^"
                + Text.RegularExpressions.Regex.Escape(pattern).Replace("\\*", ".*").Replace("\\?", ".")
                + "$",
                Text.RegularExpressions.RegexOptions.IgnoreCase
                ||| Text.RegularExpressions.RegexOptions.CultureInvariant
            )

        fun r -> rx.IsMatch(ObjectRef.format r)
    else
        fun r -> (ObjectRef.format r).StartsWith(pattern, StringComparison.OrdinalIgnoreCase)

/// What --fix did, for the editing pipeline's notes and warnings.
let private fixEffect (unfixable: int) (result: BpaFix.FixResult) : Semctl.Mutation.Effect =
    let fixedFindings = BpaFix.FixResult.fixedFindings result

    let byRule =
        fixedFindings
        |> List.countBy (fun o -> o.Finding.Rule.Id)
        |> List.map (fun (id, n) -> $"{id}: {n}")
        |> String.concat ", "

    {
        Semctl.Mutation.Effect.none with
            Notes = [
                if fixedFindings.IsEmpty then
                    "Nothing to fix."
                else
                    $"""Fixed {plural fixedFindings.Length "finding"} ({byRule})."""
                yield! result.Notes
            ]
            Warnings = [
                // One line per rule and reason.
                for (id, reason), outcomes in
                    BpaFix.FixResult.refused result
                    |> List.choose (fun o -> o.Refused |> Option.map (fun reason -> o, reason))
                    |> List.groupBy (fun (o, reason) -> o.Finding.Rule.Id, reason) do
                    let refs = outcomes |> List.map (fun (o, _) -> ObjectRef.format o.Finding.Ref)

                    let where =
                        match refs with
                        | [ one ] -> one
                        | first :: rest -> $"{first} and {rest.Length} more"
                        | [] -> ""

                    $"{id}: not fixed on {where}: {reason}"

                if unfixable > 0 then
                    $"""{plural unfixable "finding"} of rules without a fix expression; `sm bpa` lists them"""
            ]
    }

let private analyze (args: ParseResults<Args>) modelPath trxPath sarifPath (ctx: Ctx) (inputs: CommandInputs) =
    let started = DateTime.Now
    let clock = Diagnostics.Stopwatch.StartNew()
    let categories = parseList (args.GetResults Args.Category) |> Set.ofList
    let minSeverity = args.TryGetResult Args.Min_Severity |> Option.defaultValue 0

    let paths = parseList (args.GetResults Args.Path) |> List.map pathMatcher

    let inPaths (f: Bpa.Finding) =
        paths.IsEmpty || paths |> List.exists (fun m -> m f.Ref)

    let opts =
        BpaRulesCommand.ruleOptions ctx {
            Rules = args.GetResults Args.Rules
            NoBuiltin = args.Contains Args.No_Default_Rules
            BuiltinOnly = args.Contains Args.Builtin_Only
            NoModelRules = args.Contains Args.No_Model_Rules
            NoConfig = args.Contains Args.No_Config
            AllowExternal = args.Contains Args.Allow_External_Rules
        }

    let selected (r: Rule) =
        r.Severity >= minSeverity
        && (categories.IsEmpty
            || categories
               |> Set.exists (fun c -> String.Equals(c, r.Category, StringComparison.OrdinalIgnoreCase)))

    let failOn =
        match
            args.TryGetResult Args.Fail_On
            |> Option.map (fun s -> s.Trim().ToLowerInvariant())
        with
        | None
        | Some "error" -> Ok 3
        | Some "warning" -> Ok 2
        | Some "info" -> Ok 1
        | Some other -> Error(unknownValue "--fail-on" "severity" other [ "error"; "warning"; "info" ])

    let ci =
        match args.TryGetResult Args.Ci with
        | None -> Ok Findings.NoCi
        | Some c ->
            Findings.Ci.tryParse c
            |> Option.map Ok
            |> Option.defaultValue (Error(ValidateCommand.ciUnknown c))

    let fixing = args.Contains Args.Fix

    let editSwitches =
        args.Contains Args.Save
        || args.Contains Args.Save_To
        || args.Contains Args.Force
        || args.Contains Args.Stat
        || args.Contains Args.Name_Only

    let reportSwitches =
        [
            args.Contains Args.Fail_On, "--fail-on"
            args.Contains Args.Ci, "--ci"
            args.Contains Args.Trx, "--trx"
            args.Contains Args.Sarif, "--sarif"
            args.Contains Args.List_Rules, "--list-rules"
        ]
        |> List.filter fst
        |> List.map snd

    match failOn, ci, opts with
    | Error problem, _, _
    | _, Error problem, _ -> usage problem
    | _, _, Error message -> UsageError message
    | Ok _, Ok _, Ok _ when fixing && args.Contains Args.Vpax ->
        UsageError
            "--vpax doesn't combine with --fix: the fix would save the statistics into the model. To keep them as annotations, run `sm vertipaq <model> --import <file.vpax> --annotate --save` first"
    | Ok _, Ok _, Ok _ when not fixing && editSwitches ->
        UsageError "--save, --save-to, --force, --stat and --name-only need --fix"
    | Ok _, Ok _, Ok _ when fixing && not reportSwitches.IsEmpty ->
        let names = String.concat ", " reportSwitches
        UsageError $"{names} report findings; they don't combine with --fix"
    | Ok _, Ok _, Ok opts when fixing ->
        match
            Mutation.options
                (args.Contains Args.Save)
                (args.TryGetResult Args.Save_To)
                (args.Contains Args.Force)
                (args.Contains Args.Stat)
                (args.Contains Args.Name_Only)
        with
        | Error message -> UsageError message
        | Ok mopts ->
            Mutation.runWithResolver inputs.Resolve ctx "bpa" mopts modelPath (fun source db ->
                Bpa.collectRulesWith inputs.File source db opts
                |> Result.bind (fun collected ->
                    BpaRulesCommand.reportCollected ctx "bpa" collected
                    let rules = collected.Effective |> List.filter selected

                    let results = Bpa.analyze db rules

                    for rule, stage, error in problems results do
                        let what = if stage = "compile" then "not supported" else "failed"
                        ctx.Err.WriteLine $"sm: bpa: rule {rule.Id} ({rule.Name}) {what}: {error}"

                    let findings = results |> List.collect (fun r -> r.Findings) |> List.filter inPaths

                    let fixable, unfixable =
                        findings |> List.partition (fun f -> f.Rule.FixExpression.IsSome)

                    // A Delete() of what a report next to the model uses is refused, unless --force.
                    let reportCheck =
                        match mopts.Target with
                        | _ when mopts.Force -> fun _ -> []
                        | Mutation.SaveTo _ -> fun _ -> []
                        | _ -> Staging.reportCheckFor source

                    BpaFix.applyWith reportCheck db fixable
                    |> Result.map (fun result -> fixEffect unfixable.Length result, [])))
    | Ok failOn, Ok ci, Ok opts ->

        // --vpax: the file's statistics as Vertipaq_* annotations, on this in-memory copy only.
        let withStats (source, db: Microsoft.AnalysisServices.Tabular.Database) =
            match args.TryGetResult Args.Vpax with
            | None -> Ok(source, db)
            | Some vpax ->
                inputs.File vpax

                VertipaqVpax.read vpax
                |> Result.map (fun imported ->
                    let applied = Vertipaq.Annotations.apply [] imported.Stats db

                    for w in imported.Stats.Warnings do
                        ctx.Err.WriteLine($"sm: warning: {vpax}: {w}")

                    if not applied.Unmatched.IsEmpty then
                        ctx.Err.WriteLine(
                            $"sm: warning: {vpax} has statistics for {applied.Unmatched.Length} objects the model doesn't have (first: {applied.Unmatched.Head})"
                        )

                    source, db)

        match
            Source.loadWith inputs.Resolve ctx modelPath
            |> Result.bind withStats
            |> Result.bind (fun (source, db) ->
                Bpa.collectRulesWith inputs.File source db opts
                |> Result.map (fun x -> (source, db), x))
        with
        | Error e -> Failed e
        | Ok((source, db), collected) ->
            BpaRulesCommand.reportCollected ctx "bpa" collected
            let rules = collected.Effective |> List.filter selected

            if args.Contains Args.List_Rules then
                let checkedRules = rules |> List.map (fun r -> r, Bpa.compile r)

                if ctx.Json then
                    writeJson ctx.Out (arr [ for r, support in checkedRules -> ruleJson r support ])
                else
                    rulesText ctx.Out checkedRules

                Done
            else
                let results =
                    Bpa.analyze db rules
                    |> List.map (fun r -> {
                        r with
                            Findings = r.Findings |> List.filter inPaths
                            Ignored = r.Ignored |> List.filter inPaths
                    })

                let written =
                    ReportOutput.checkInputs inputs
                    |> Result.bind (fun () ->
                        match trxPath with
                        | None -> Ok()
                        | Some path -> ReportOutput.text path (trx modelPath started results))

                let written =
                    written
                    |> Result.bind (fun () ->
                        match sarifPath with
                        | None -> Ok()
                        | Some path -> Sarif.write path (sarif modelPath source results))

                match written with
                | Error e -> Failed e
                | Ok() ->
                    if ctx.Json then
                        writeJson ctx.Out (resultsJson clock.Elapsed modelPath results collected)
                    else
                        resultsText ctx results

                    let findings =
                        results
                        |> List.collect (fun r -> r.Findings)
                        |> List.sortBy (fun f -> -f.Rule.Severity)

                    Findings.annotate ci ctx.Err (findings |> List.map toFinding)

                    if findings |> List.exists (fun f -> f.Rule.Severity >= failOn) then
                        DoneWith ExitCode.findings
                    else
                        Done

let run (ctx: Ctx) (args: ParseResults<Args>) =
    let watch = args.Contains Args.Watch

    match args.TryGetResult Args.Rules_Cmd, args.GetResults Args.Model with
    | Some _, _ when watch -> UsageError "--watch is for `sm bpa <model>`, not `sm bpa rules`"
    | None, _ when watch && (args.Contains Args.Save || args.Contains Args.Save_To) ->
        UsageError "--watch doesn't combine with --save or --save-to: each run would change the files it watches"
    | Some sub, [] when args.GetAllResults().Length = 1 -> BpaRulesCommand.run ctx sub
    | Some _, _ ->
        UsageError
            "`sm bpa rules` takes its own options after the subcommand, e.g. `sm bpa rules list <model> --rules x.json`"
    | None, [] -> UsageError(args.Parser.PrintUsage(message = "missing the model path"))
    | None, [ model ] ->
        let trx = args.TryGetResult Args.Trx
        let sarif = args.TryGetResult Args.Sarif
        Watch.command ctx watch model [ trx; sarif ] (analyze args model trx sarif)
    | None, _ -> UsageError "bpa takes one model path"
