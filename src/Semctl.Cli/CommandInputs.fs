namespace Semctl.Cli

open System
open System.Collections.Generic
open System.IO
open Semctl

module internal InputPath =
    /// Resolve aliases in the directory path as well as the final file name.
    let canonical path =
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

    /// An output's name inside a folder, even if either parent path uses a directory symlink.
    /// The writer replaces the final directory entry, so keep its name even if it is itself a link.
    let relativeDestination folder path =
        let full = Path.GetFullPath path

        match Path.GetDirectoryName full with
        | null -> None
        | parent ->
            let entry = Path.Combine(canonical parent, Path.GetFileName full)
            let relative = Path.GetRelativePath(canonical folder, entry)

            if
                relative = ".."
                || relative.StartsWith(".." + string Path.DirectorySeparatorChar, StringComparison.Ordinal)
                || Path.IsPathRooted relative
            then
                None
            else
                Some relative

/// A directory is an input even while empty or missing. Its selection rule applies both to
/// changes on disk and to destinations that would become new inputs on the next run.
[<RequireQualifiedAccess>]
type InputDirectory =
    | Model of ModelFormat
    | Fixtures
    | Suites

    member this.Recursive = this <> InputDirectory.Fixtures

    member this.Matches(relative: string) =
        match this with
        | Model format -> ModelIO.isManagedRelative format (relative.Replace('\\', '/'))
        | Fixtures -> Path.GetFileName relative = relative && Fixture.isDataFile relative
        | Suites -> TestSuite.isSuiteFile relative

    member this.Files(directory: string) =
        let search =
            if this.Recursive then
                SearchOption.AllDirectories
            else
                SearchOption.TopDirectoryOnly

        Directory.EnumerateFiles(directory, "*", search)
        |> Seq.filter (fun file -> this.Matches(Path.GetRelativePath(directory, file)))

[<RequireQualifiedAccess>]
type LocalInput =
    | File of path: string
    | Directory of path: string * kind: InputDirectory

/// Register dependencies before reading them so a failed read can recover when the file is repaired.
/// Resolution is shared by loading, watch mode and the preflight for all of a command's outputs.
type CommandInputs(models: string list, outputs: string option list, ?onInput: LocalInput -> unit) =
    let inputs = HashSet<LocalInput>()
    let outputs = List.choose id outputs
    let invalidPathChars = Path.GetInvalidPathChars()

    let add input =
        if inputs.Add input then
            onInput |> Option.iter (fun notify -> notify input)

    let file (path: string) =
        // A malformed optional model annotation must remain a warning in the rule loader.
        if not (String.IsNullOrEmpty path) && path.IndexOfAny(invalidPathChars) < 0 then
            add (LocalInput.File(Path.GetFullPath path))

    let folder kind path =
        add (LocalInput.Directory(Path.TrimEndingDirectorySeparator(Path.GetFullPath path), kind))

    let resolve model =
        ModelSource.resolveWithLinks file model
        |> Result.map (fun source ->
            match source.Format with
            | Bim -> file source.Path
            | Tmdl
            | DatabaseJson -> folder (InputDirectory.Model source.Format) source.Path
            | Xmla -> ()

            match source.SemanticModelFolder with
            | Some directory ->
                for name in [ Pbip.pbismFileName; Pbip.platformFileName; Pbip.modelBimFileName ] do
                    file (Path.Combine(directory, name))
            | None -> ()

            source)

    // Stay lazy for usage errors and invalid test suites. Never resolve a server address as a path.
    let local =
        models
        |> List.filter (XmlaAddress.isRemote >> not)
        |> List.distinct
        |> List.map (fun path -> path, lazy (resolve path))
        |> Map.ofList

    member _.Outputs = outputs
    member _.ModelPaths = local.Keys
    member _.Resolve model = local.[model].Value

    member _.File path = file path
    member _.Fixtures path = folder InputDirectory.Fixtures path
    member _.Suites path = folder InputDirectory.Suites path

    member _.Local =
        for source in local.Values do
            source.Force() |> ignore

        Set.ofSeq inputs
