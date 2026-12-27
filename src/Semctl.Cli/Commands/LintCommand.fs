module Semctl.Cli.LintCommand

open System
open System.IO
open Argu
open Semctl
open Semctl.Prelude
open Semctl.Cli.Output
open Semctl.Cli.Common

/// One-line description, shown in `sm --help`.
let summary =
    "check DAX against code actions (unused variables, unqualified columns, IFERROR...) (exit 1: issues); --fix rewrites them."

type Args =
    | [<MainCommand; ExactlyOnce>] Model of model: string
    | Rule of rules: string
    | Min_Severity of level: string
    | Fail_On of level: string
    | Ci of system: string
    | Fix
    | Save
    | Save_To of path: string
    | Force
    | Stat
    | Name_Only
    | Sarif of file: string
    | Watch

    interface IArgParserTemplate with
        member this.Usage =
            match this with
            | Model _ -> "model path."
            | Rule _ ->
                let ids = Lint.rules |> List.map (fun r -> r.Id) |> String.concat ", "
                $"only these rules (repeatable or comma-separated): {ids}."
            | Min_Severity _ ->
                "only show (or with --fix, only fix) findings this severe or more: error, warning or info (default: info)."
            | Fail_On _ ->
                "exit 1 if any finding is this severe or more, shown or not: error, warning or info (default: error)."
            | Ci _ -> $"also write CI annotations to stderr: {Findings.Ci.names}."
            | Fix -> "rewrite the DAX to fix what can be fixed safely (a dry run unless --save or --save-to)."
            | Save -> "with --fix: " + Mutation.Usage.save
            | Save_To _ -> "with --fix: " + Mutation.Usage.saveTo
            | Force -> "with --fix: " + Mutation.Usage.force
            | Stat -> "with --fix: " + Mutation.Usage.stat
            | Name_Only -> "with --fix: " + Mutation.Usage.nameOnly
            | Sarif _ -> Semctl.Cli.Sarif.usage
            | Watch -> Semctl.Cli.Watch.usage

/// A lint finding in the shared envelope (see Findings.fs).
let toFinding (f: Lint.Finding) : Findings.Finding = {
    ValidateCommand.toFinding (Lint.Finding.toIssue f) with
        Source = "lint"
        RuleName = Some f.Rule.Name
        Category = Some f.Rule.Category
        Fixable = Lint.Finding.fixable f
}

/// A lint rule, for SARIF.
let sarifRule (r: Lint.Rule) : Sarif.Rule = {
    Id = r.Id
    ShortDescription = r.Name
    FullDescription = Some r.Description
    Level =
        Some(
            match r.Severity with
            | Validate.Severity.Error -> Findings.Severity.Error
            | Validate.Severity.Warning -> Findings.Severity.Warning
            | Validate.Severity.Info -> Findings.Severity.Info
        )
    HelpUri = None
    Category = Some r.Category
}

/// The aligned validate-style report, plus how many findings --fix would fix.
let lintText (out: TextWriter) (findings: Lint.Finding list) =
    ValidateCommand.validateText out (findings |> List.map Lint.Finding.toIssue)

    match findings |> List.filter Lint.Finding.fixable |> List.length with
    | 0 -> ()
    | n -> out.WriteLine($"{n} can be fixed with --fix.")

/// `lintText`, plus how many findings the ignore annotation suppressed.
let lintTextIgnoring (out: TextWriter) (findings: Lint.Finding list) (ignored: int) =
    lintText out findings

    if ignored > 0 then
        out.WriteLine($"""{plural ignored "finding"} ignored by {Lint.ignoreAnnotation} annotations.""")

/// The findings envelope, plus "fixable": how many findings --fix would fix.
let lintJson (duration: TimeSpan) (findings: Lint.Finding list) =
    Findings.envelope "lint" duration (findings |> List.map toFinding) [
        "fixable", num (findings |> List.filter Lint.Finding.fixable |> List.length)
    ]

/// `lintJson`, plus "ignored": the findings the ignore annotation suppressed.
let lintJsonIgnoring (duration: TimeSpan) (findings: Lint.Finding list) (ignored: Lint.Finding list) =
    Findings.envelope "lint" duration (findings |> List.map toFinding) [
        "fixable", num (findings |> List.filter Lint.Finding.fixable |> List.length)
        "ignored", arr (ignored |> List.map (toFinding >> Findings.findingJson))
    ]

/// What --fix did, for the editing pipeline's notes and warnings.
let private effect (result: Lint.FixResult) : Semctl.Mutation.Effect =
    let fixedCount = result.Fixes |> List.sumBy (fun f -> f.Fixed |> List.sumBy snd)

    let byRule =
        result.Fixes
        |> List.collect (fun f -> f.Fixed)
        |> List.groupBy fst
        |> List.map (fun (id, xs) -> id, xs |> List.sumBy snd)
        |> List.sortBy (fun (id, _) -> Lint.rules |> List.findIndex (fun r -> r.Id = id))
        |> List.map (fun (id, n) -> $"{id}: {n}")
        |> String.concat ", "

    {
        Semctl.Mutation.Effect.none with
            Notes = [
                if result.Fixes.IsEmpty then
                    "Nothing to fix."
                else
                    $"""Fixed {plural fixedCount "finding"} in {plural result.Fixes.Length "expression"} ({byRule})."""
            ]
            Warnings = [
                match result.Remaining.Length with
                | 0 -> ()
                | n -> $"""{plural n "finding"} can't be fixed automatically; `sm lint` lists them"""

                for s in result.Unsettled do
                    $"{ObjectRef.format s.Owner.Ref} {s.Property}: the fixes didn't settle, so it was left unchanged"

                if
                    result.Fixes
                    |> List.exists (fun f -> f.Fixed |> List.exists (fun (id, _) -> id = "DI014"))
                then
                    "DI014: DIVIDE returns the alternate result for a zero or blank divisor, where / gave infinity, "
                    + "and doesn't catch errors raised by its operands; leave it out with --rule if that matters"
            ]
    }

let private lint (args: ParseResults<Args>) modelPath sarif (ctx: Ctx) (inputs: CommandInputs) =
    let ruleIds = parseList (args.GetResults Args.Rule)
    let fixing = args.Contains Args.Fix

    let selected =
        match ruleIds |> List.tryFind (fun id -> (Lint.tryRule id).IsNone) with
        | Some bad -> Error(unknownValue "--rule" "rule" bad (Lint.rules |> List.map (fun r -> r.Id)))
        | None -> Ok(ruleIds |> List.choose Lint.tryRule |> List.map (fun r -> r.Id) |> Set.ofList)

    let options =
        selected
        |> Result.bind (fun selected ->
            ValidateCommand.severityArgWith
                "--min-severity"
                (args.TryGetResult Args.Min_Severity)
                Validate.Severity.Info
            |> Result.bind (fun minimum ->
                ValidateCommand.severityArgWith "--fail-on" (args.TryGetResult Args.Fail_On) Validate.Severity.Error
                |> Result.bind (fun failOn ->
                    ValidateCommand.ciArgWith (args.TryGetResult Args.Ci)
                    |> Result.map (fun ci -> selected, minimum, failOn, ci))))

    let isSelected (selected: Set<string>) (f: Lint.Finding) =
        selected.IsEmpty || selected.Contains f.Rule.Id

    let editSwitches =
        [
            args.Contains Args.Save
            args.Contains Args.Save_To
            args.Contains Args.Force
            args.Contains Args.Stat
            args.Contains Args.Name_Only
        ]
        |> List.exists id

    match options with
    | Error problem -> usage problem
    | Ok _ when not fixing && editSwitches -> UsageError "--save, --save-to, --force, --stat and --name-only need --fix"
    | Ok _ when fixing && (args.Contains Args.Fail_On || args.Contains Args.Ci) ->
        UsageError "--fail-on and --ci report findings; they don't combine with --fix"
    | Ok _ when fixing && args.Contains Args.Sarif ->
        UsageError "--sarif reports findings; it doesn't combine with --fix"
    | Ok(selected, minimum, _, _) when fixing ->
        let opts =
            Mutation.options
                (args.Contains Args.Save)
                (args.TryGetResult Args.Save_To)
                (args.Contains Args.Force)
                (args.Contains Args.Stat)
                (args.Contains Args.Name_Only)

        match opts with
        | Error message -> UsageError message
        | Ok opts ->
            Mutation.runWithResolver inputs.Resolve ctx "lint" opts modelPath (fun _ db ->
                let result =
                    Lint.fix db (fun f -> isSelected selected f && Validate.Severity.atLeast minimum f.Rule.Severity)

                Lint.apply result
                Ok(effect result, []))
    | Ok(selected, minimum, failOn, ci) ->
        let clock = Diagnostics.Stopwatch.StartNew()

        let linted =
            Source.loadWith inputs.Resolve ctx modelPath
            |> Result.bind (fun (source, db) ->
                let findings, ignored = Lint.lintWithIgnored db
                let findings = findings |> List.filter (isSelected selected)

                let ignored =
                    ignored
                    |> List.filter (fun f ->
                        isSelected selected f && Validate.Severity.atLeast minimum f.Rule.Severity)

                let shown =
                    findings
                    |> List.filter (fun f -> Validate.Severity.atLeast minimum f.Rule.Severity)

                match sarif with
                | Some path ->
                    let ruleSet =
                        Lint.rules
                        |> List.filter (fun r -> selected.IsEmpty || selected.Contains r.Id)
                        |> List.map sarifRule

                    ReportOutput.checkInputs inputs
                    |> Result.bind (fun () ->
                        ValidateCommand.writeSarif path modelPath source ruleSet (shown |> List.map toFinding))
                    |> Result.map (fun () -> findings, shown, ignored)
                | None -> Ok(findings, shown, ignored))

        match linted with
        | Error e -> Failed e
        | Ok(findings, shown, ignored) ->

            if ctx.Json then
                writeJson ctx.Out (lintJsonIgnoring clock.Elapsed shown ignored)
            else
                lintTextIgnoring ctx.Out shown ignored.Length

            Findings.annotate ci ctx.Err (shown |> List.map toFinding)

            // --fail-on looks at every selected finding, so hiding warnings can't turn a failing check green.
            if
                findings
                |> List.exists (fun f -> Validate.Severity.atLeast failOn f.Rule.Severity)
            then
                DoneWith ExitCode.findings
            else
                Done

let run ctx (args: ParseResults<Args>) =
    let watch = args.Contains Args.Watch

    if watch && (args.Contains Args.Save || args.Contains Args.Save_To) then
        UsageError "--watch doesn't combine with --save or --save-to: each run would change the files it watches"
    else
        let model = args.GetResult Args.Model
        let sarif = args.TryGetResult Args.Sarif
        Watch.command ctx watch model [ sarif ] (lint args model sarif)
