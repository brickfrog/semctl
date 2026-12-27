/// Protect command inputs from report, export and log destinations before writing anything.
module Semctl.Cli.ReportOutput

open System
open System.Collections.Generic
open System.IO
open Semctl

let private protectInput protect destinations =
    function
    | LocalInput.File path -> protect path
    | LocalInput.Directory(directory, kind) ->
        protect directory
        // Check existing files too: an input may be a symlink to the requested output.
        // Suite discovery already registers each suite individually, including invalid suites.
        if kind <> InputDirectory.Suites && Directory.Exists directory then
            kind.Files directory |> Seq.iter protect

        for path in destinations do
            match InputPath.relativeDestination directory path with
            | Some relative when kind.Matches relative -> protect path
            | _ -> ()

/// Snapshot recording determines its destinations only after the suites have been read.
let checkDestinations (inputs: CommandInputs) destinations : Result<unit, SemctlError> =
    match destinations with
    | [] -> Ok()
    | first :: _ as paths ->
        try
            let seen = HashSet<string>(StringComparer.OrdinalIgnoreCase)

            let protect file =
                seen.Add(InputPath.canonical file) |> ignore

            inputs.ModelPaths |> Seq.iter protect
            inputs.Local |> Set.iter (protectInput protect paths)

            match paths |> List.tryFind (fun path -> not (seen.Add(InputPath.canonical path))) with
            | Some path ->
                Error(SaveFailed(path, "an output must be distinct from model files, inputs and other outputs"))
            | None -> Ok()
        with e ->
            Error(SaveFailed(first, e.Message))

let checkInputs (inputs: CommandInputs) = checkDestinations inputs inputs.Outputs

/// Commands with only explicit inputs can use the same checks without collecting paths as they load.
let check models paths outputs =
    let inputs = CommandInputs(models, outputs)

    for path in paths do
        if Directory.Exists path then
            inputs.Fixtures path
        else
            inputs.File path

    checkInputs inputs

/// Replace the directory entry so an output never truncates another name for the same file (hard links).
let private writeFile overwrite (path: string) (render: Stream -> unit) =
    try
        let full = Path.GetFullPath path
        // Watch ignores .tmp files, including the old path in the final rename event.
        let temp =
            Path.Combine(Path.GetDirectoryName full, Path.GetRandomFileName() + ".tmp")

        let stream =
            new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None)

        try
            do
                use output = stream
                render output

            File.Move(temp, full, overwrite)
            Ok()
        with _ ->
            File.Delete temp
            reraise ()
    with e ->
        Error(SaveFailed(path, e.Message))

let write path render = writeFile true path render

let private writeText overwrite path (body: string) =
    writeFile overwrite path (fun stream -> stream.Write(Text.Encoding.UTF8.GetBytes body))

let text path body = writeText true path body

/// --force permits replacing an earlier export, while the source model stays protected.
let exportText model force path body =
    if File.Exists path && not force then
        Error(DestinationNotEmpty(Path.GetFullPath path))
    else
        check [ model ] [] [ Some path ]
        |> Result.bind (fun () -> writeText force path body)
