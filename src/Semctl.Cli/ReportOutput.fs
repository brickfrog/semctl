/// Output shared by SARIF, TRX and JUnit. Validate every destination before writing the first.
module Semctl.Cli.ReportOutput

open System
open System.Collections.Generic
open System.IO
open Semctl

/// Resolve aliases in the directory path as well as the final file name.
let private canonical path =
    let mutable links = 0

    let rec resolve (name: string) =
        let root = Path.GetPathRoot name

        let parts =
            name.Substring(root.Length).Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries)

        let follow (parent: string) (part: string) =
            let current = Path.Combine(parent, part)

            let info: FileSystemInfo =
                if Directory.Exists current then
                    DirectoryInfo current
                else
                    FileInfo current

            match (if info.Exists then info.ResolveLinkTarget(false) else null) with
            | null -> current
            | target ->
                // A target can itself have linked parents, e.g. /var on macOS.
                links <- links + 1

                if links > 40 then
                    raise (IOException($"too many symbolic links in {path}"))

                resolve target.FullName

        Array.fold follow root parts

    resolve (Path.GetFullPath path)

let private modelFiles model =
    seq {
        if not (XmlaAddress.isRemote model) then
            yield model

            match ModelSource.resolve model with
            | Error _ -> ()
            | Ok source ->
                yield! ModelIO.managedFiles source

                match source.SemanticModelFolder with
                | Some folder ->
                    yield Path.Combine(folder, Pbip.pbismFileName)
                    yield Path.Combine(folder, Pbip.platformFileName)
                | None -> ()
    }

let private inputFiles path =
    seq {
        if Directory.Exists path then
            for file in Directory.EnumerateFiles path do
                match (Path.GetExtension file).ToLowerInvariant() with
                | ".csv"
                | ".json" -> yield file
                | _ -> ()
        else
            yield path
    }

let check models inputs (outputs: string option list) : Result<unit, SemctlError> =
    match List.choose id outputs with
    | [] -> Ok()
    | first :: _ as paths ->
        try
            let seen = HashSet<string>(StringComparer.OrdinalIgnoreCase)

            let protectedFiles =
                seq {
                    for model in models do
                        yield! modelFiles model

                    for input in inputs do
                        yield! inputFiles input
                }

            for file in protectedFiles do
                seen.Add(canonical file) |> ignore

            match paths |> List.tryFind (fun path -> not (seen.Add(canonical path))) with
            | Some path ->
                Error(SaveFailed(path, "a report destination must be distinct from every input and other report"))
            | None -> Ok()
        with e ->
            Error(SaveFailed(first, e.Message))

/// Replace the directory entry so a report never truncates another name for the same file (hard links).
let write (path: string) (render: Stream -> unit) =
    try
        let full = Path.GetFullPath path
        let temp = Path.Combine(Path.GetDirectoryName full, Path.GetRandomFileName())

        let stream =
            new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None)

        try
            do
                use output = stream
                render output

            File.Move(temp, full, true)
            Ok()
        with _ ->
            File.Delete temp
            reraise ()
    with e ->
        Error(SaveFailed(path, e.Message))

let text path (body: string) =
    write path (fun stream -> stream.Write(Text.Encoding.UTF8.GetBytes body))
