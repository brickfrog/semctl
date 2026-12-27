/// `--watch`: run a command again whenever the files it reads change.
///
/// A run happens at the start, then after every burst of changes: a change starts a quiet period
/// (Options.Debounce), each further change restarts it, and the command runs once it ends. A change
/// during a run means exactly one more run after it. Changes come from a FileSystemWatcher and, as
/// a safety net for file systems that don't report changes (network drives, some container and WSL
/// mounts) or a watcher that overflows or can't be created (inotify limits), from polling the
/// files' sizes and times. Editors' temporary files, hidden folders (.git, .pbi, .vs) and the
/// command's own outputs never trigger a run.
module Semctl.Cli.Watch

open System
open System.Collections.Generic
open System.IO
open System.Text
open System.Text.Encodings.Web
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Semctl
open Semctl.Cli.Common
open Semctl.Cli.Output

/// The --watch option's help, shared by the commands that take it.
let usage =
    "run again whenever an input file changes, until Ctrl+C (exit 0); with --json, one JSON document per run."

// ---- What to watch ----------------------------------------------------------------------------

/// Filesystem subscriptions for a set of discovered inputs.
type Scope = {
    Folders: (string * InputDirectory) list
    Files: string list
    Exclude: string list
}

/// Paths compare case-insensitively where the file system usually does (Windows, macOS).
let private comparison =
    if OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() then
        StringComparison.OrdinalIgnoreCase
    else
        StringComparison.Ordinal

let private full (path: string) =
    Path.TrimEndingDirectorySeparator(Path.GetFullPath path)

module Scope =
    let empty = {
        Folders = []
        Files = []
        Exclude = []
    }

    let ofLocal (inputs: Set<LocalInput>) outputs =
        let folders, files =
            (([], []), inputs)
            ||> Set.fold (fun (folders, files) input ->
                match input with
                | LocalInput.File path -> folders, path :: files
                | LocalInput.Directory(path, kind) -> (path, kind) :: folders, files)

        // Watchers report names under each watched root, including symlink aliases.
        let excluded = [
            for path in outputs do
                yield full path

                for folder, _ in folders do
                    match InputPath.relativeDestination folder path with
                    | Some relative -> yield Path.Combine(folder, relative)
                    | None -> ()
        ]

        {
            Folders = folders
            Files = files
            Exclude = List.distinct excluded
        }

    let ofInputs (inputs: CommandInputs) = ofLocal inputs.Local inputs.Outputs

    /// The model's files and the project links used to locate it.
    let resolve model (inputs: CommandInputs) =
        if XmlaAddress.isRemote model then
            Error(RemoteSourceUnsupported(model, "--watch watches model files, so it needs a model on disk"))
        else
            inputs.Resolve model |> Result.map (fun _ -> ofInputs inputs)

    let ofModel model =
        resolve model (CommandInputs([ model ], []))

    /// Keep large suites and their snapshot paths from filling the terminal after every run.
    let describe (scope: Scope) =
        let paths =
            List.map fst scope.Folders @ (scope.Files |> List.filter File.Exists)
            |> List.distinct

        let paths = if paths.IsEmpty then scope.Files else paths
        let names = paths |> List.truncate 6 |> String.concat ", "

        if paths.Length <= 6 then
            names
        else
            $"{names} and {paths.Length - 6} more"

/// Editors' and tools' temporary and backup files (vim, emacs, JetBrains, VS Code, Office, Kate).
let isTemporary (name: string) =
    let lower = name.ToLowerInvariant()

    lower.StartsWith "~"
    || lower.StartsWith ".#"
    || (lower.StartsWith "#" && lower.EndsWith "#")
    || lower.EndsWith "~"
    || lower = "4913"
    || lower.Contains "___jb_"
    || [ ".tmp"; ".temp"; ".swp"; ".swo"; ".swx"; ".crswap"; ".kate-swp"; ".part" ]
       |> List.exists lower.EndsWith

let private under (folder: string) (path: string) =
    let prefix =
        if Path.EndsInDirectorySeparator folder then
            folder
        else
            folder + string Path.DirectorySeparatorChar

    path.StartsWith(prefix, comparison)

let private ignored (scope: Scope) (path: string) =
    isTemporary (Path.GetFileName path)
    || scope.Exclude
       |> List.exists (fun output -> String.Equals(output, path, comparison))

// Keep hidden caches out of model scans. Explicitly discovered files (e.g. .semctl/bpa.json)
// and suites have their own discovery rules, even when they live under a hidden directory.
let private visible kind (relative: string) =
    match kind with
    | InputDirectory.Model _ ->
        relative.Split([| Path.DirectorySeparatorChar; Path.AltDirectorySeparatorChar |])
        |> Array.forall (fun segment -> not (segment.StartsWith "."))
    | _ -> true

/// A change to a declared file, a directory itself, or a file the loader discovers in it.
let concerns (scope: Scope) (path: string) =
    let p = full path
    let same (a: string) = String.Equals(a, p, comparison)

    let inFolder (folder, kind: InputDirectory) =
        if under folder p then
            let relative = Path.GetRelativePath(folder, p)
            kind.Matches relative && visible kind relative
        else
            same folder

    not (ignored scope p)
    && (scope.Files |> List.exists same || scope.Folders |> List.exists inFolder)

// ---- Change signals ---------------------------------------------------------------------------

/// Changes not yet acted on. Notify from any thread; the watch loop waits on it.
type Changes() =
    let signal = new SemaphoreSlim(0, 1)
    let mutable last = 0L
    let mutable pending = 0

    /// Something changed.
    member _.Notify() =
        Interlocked.Exchange(&last, Diagnostics.Stopwatch.GetTimestamp()) |> ignore

        if Interlocked.Exchange(&pending, 1) = 0 then
            try
                signal.Release() |> ignore
            with
            | :? SemaphoreFullException -> ()
            // A watcher's late event, after the watch ended.
            | :? ObjectDisposedException -> ()

    /// How long since the last change.
    member _.Quiet = Diagnostics.Stopwatch.GetElapsedTime(Interlocked.Read &last)

    /// Wait until something has changed since the last Take.
    member _.Wait(token: CancellationToken) = signal.Wait(token)

    /// Mark the changes so far as acted on.
    member _.Take() =
        Interlocked.Exchange(&pending, 0) |> ignore

    interface IDisposable with
        member _.Dispose() = signal.Dispose()

/// Sizes and times of the files in scope, for polling.
let snapshot (scope: Scope) : Map<string, int64 * DateTime> =
    let entry (file: string) =
        try
            let info = FileInfo file

            if info.Exists then
                Some(file, (info.Length, info.LastWriteTimeUtc))
            elif Directory.Exists file then
                // Presence, not the directory timestamp: writing a report changes that too.
                Some(file, (-1L, DateTime.MinValue))
            else
                None
        with _ ->
            None

    let files directory (kind: InputDirectory) =
        try
            kind.Files directory
            |> Seq.filter (fun path -> visible kind (Path.GetRelativePath(directory, path)))
            |> Seq.toList
        with _ -> []

    seq {
        yield! scope.Files

        for folder, kind in scope.Folders do
            yield folder
            yield! files folder kind
    }
    |> Seq.distinct
    |> Seq.filter (ignored scope >> not)
    |> Seq.choose entry
    |> Map.ofSeq

/// Polls the files in scope every `interval` and notifies when they differ from the baseline.
type Poller(scope: Scope, interval: TimeSpan, changes: Changes) =
    let gate = Object()
    let mutable baseline = snapshot scope
    let stop = new CancellationTokenSource()

    let check () =
        lock gate (fun () ->
            let now = snapshot scope

            if now <> baseline then
                baseline <- now
                changes.Notify())

    let loop =
        task {
            try
                while not stop.IsCancellationRequested do
                    do! Task.Delay(interval, stop.Token)
                    check ()
            with :? OperationCanceledException ->
                ()
        }

    /// Take the files as they are now as the baseline (at the start of a run, so a change already
    /// reported by the watcher isn't reported again).
    member _.Rebase() =
        lock gate (fun () -> baseline <- snapshot scope)

    /// Don't discard changes that arrived since the last tick when replacing this scope.
    member _.Check() = check ()

    interface IDisposable with
        member _.Dispose() =
            stop.Cancel()

            try
                loop.Wait(TimeSpan.FromSeconds 5.0) |> ignore
            with _ ->
                ()

            stop.Dispose()

/// FileSystemWatchers over the scope's folders (and the folders of its files). `onError` is told
/// when one can't be created or fails (the poller still covers the files).
let private watchers (scope: Scope) (changes: Changes) (onError: string -> unit) : IDisposable list =
    let notifyIf (path: string) =
        if not (isNull path) && concerns scope path then
            changes.Notify()

    let watch (folder: string) (recursive: bool) =
        try
            let w = new FileSystemWatcher(folder)

            try
                w.IncludeSubdirectories <- recursive

                w.NotifyFilter <-
                    NotifyFilters.FileName
                    ||| NotifyFilters.DirectoryName
                    ||| NotifyFilters.LastWrite
                    ||| NotifyFilters.Size
                    ||| NotifyFilters.CreationTime

                w.InternalBufferSize <- 64 * 1024
                // A report written inside a watched folder can update the folder's timestamp.
                w.Changed.Add(fun e ->
                    if not (Directory.Exists e.FullPath) then
                        notifyIf e.FullPath)

                w.Created.Add(fun e -> notifyIf e.FullPath)
                w.Deleted.Add(fun e -> notifyIf e.FullPath)

                w.Renamed.Add(fun e ->
                    // An editor's save-rename: the old name is often a temporary file, the new one counts.
                    notifyIf e.FullPath
                    notifyIf e.OldFullPath)

                w.Error.Add(fun e ->
                    // A buffer overflow loses events: run again to be safe, and let the poller carry on.
                    onError (e.GetException().Message)
                    changes.Notify())

                w.EnableRaisingEvents <- true
                Some(w :> IDisposable)
            with _ ->
                w.Dispose()
                reraise ()
        with e ->
            onError e.Message
            None

    let recursive, direct =
        scope.Folders |> List.partition (fun (_, kind) -> kind.Recursive)

    let recursive = recursive |> List.map fst |> List.distinct

    let fileFolders =
        scope.Files
        |> List.choose (Path.GetDirectoryName >> Option.ofObj)
        |> List.append (List.map fst direct)
        |> List.distinct
        // A folder watched recursively already covers these.
        |> List.filter (fun d -> not (recursive |> List.exists (fun f -> String.Equals(f, d, comparison) || under f d)))

    [
        for folder in recursive do
            if Directory.Exists folder then
                yield! Option.toList (watch folder true)
        for folder in fileFolders do
            if Directory.Exists folder then
                yield! Option.toList (watch folder false)
    ]

// ---- Runs -------------------------------------------------------------------------------------

type Options = {
    Debounce: TimeSpan
    /// None: no polling (the watcher alone).
    Poll: TimeSpan option
    /// Use FileSystemWatcher (off: polling alone).
    UseWatcher: bool
    /// Clear the screen before each run (text output to a terminal only).
    Clear: bool
}

module Options =
    let defaults = {
        Debounce = TimeSpan.FromMilliseconds 300.0
        Poll = Some(TimeSpan.FromSeconds 1.0)
        UseWatcher = true
        Clear = false
    }

let private compactOptions =
    JsonSerializerOptions(WriteIndented = false, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping)

/// Each JSON document in `text` on a line of its own (JSON Lines). Text that isn't JSON is passed
/// on with its line breaks removed, so every line stays one document or one message.
let toJsonLines (text: string) : string list =
    let bytes = Encoding.UTF8.GetBytes text

    let rec read (offset: int) acc =
        let rest = ReadOnlySpan<byte>(bytes, offset, bytes.Length - offset)
        let mutable reader = Utf8JsonReader(rest)

        // The reader refuses input that is only whitespace: that is the end.
        if rest.Trim(" \t\r\n"B).IsEmpty || not (reader.Read()) then
            List.rev acc
        else
            use doc = JsonDocument.ParseValue(&reader)
            let line = JsonSerializer.Serialize(doc.RootElement, compactOptions)
            read (offset + int reader.BytesConsumed) (line :: acc)

    try
        read 0 []
    with _ ->
        match text.Trim() with
        | "" -> []
        | t -> [ t.Replace("\r\n", " ").Replace('\n', ' ') ]

/// What App does with an outcome, for one run: the exit code, with errors written out.
let private settle (ctx: Ctx) (outcome: Outcome) =
    match outcome with
    | Done -> ExitCode.ok
    | DoneWith code -> code
    | UsageError message ->
        if ctx.Json then
            writeJson ctx.Out (errorJson "usage" message)
        else
            ctx.Err.WriteLine message

        ExitCode.usage
    | UsageErrorSuggest(message, suggestions) ->
        if ctx.Json then
            writeJson ctx.Out (errorJsonWith "usage" message suggestions)
        else
            ctx.Err.WriteLine message

        ExitCode.usage
    | Failed e ->
        if ctx.Json then
            writeJson ctx.Out (semctlErrorJson e)
        else
            ctx.Err.WriteLine($"sm: {SemctlError.message e}")

        ExitCode.ofError e

/// A run that threw: reported as App reports it, and the watch goes on.
let private crashed (ctx: Ctx) (e: exn) =
    if ctx.Json then
        writeJson ctx.Out (errorJson "internal" e.Message)
    else
        ctx.Err.WriteLine($"sm: internal error: {e}")

    None, ExitCode.internalError

/// One run: in JSON mode its output becomes JSON Lines; in text mode it goes straight through.
/// The outcome is None when the command threw.
let private runOnce (options: Options) (ctx: Ctx) (command: Ctx -> Outcome) =
    let attempt (runCtx: Ctx) =
        try
            let outcome = command runCtx
            Some outcome, settle runCtx outcome
        with e ->
            crashed runCtx e

    if ctx.Json then
        use buffer = new StringWriter()
        let result = attempt { ctx with Out = buffer }

        for line in toJsonLines (buffer.ToString()) do
            ctx.Out.Write(line + "\n")

        ctx.Out.Flush()
        result
    else
        if options.Clear then
            try
                Console.Clear()
            with _ ->
                ()

        let result = attempt ctx
        ctx.Out.Flush()
        result

/// Run `command`, then again after each burst of changes in `scope`, until `token` is cancelled
/// (Ctrl+C), which ends it with exit 0. A usage error on the first run ends it at once, with that
/// error; later failures (a model saved half-way, say) are reported and the watch goes on.
/// `onRun` is told each run's exit code (tests wait on it).
/// `changes` also takes notifications from elsewhere (tests drive the loop through it).
let private loop
    (changes: Changes)
    (options: Options)
    (token: CancellationToken)
    (onRun: int -> unit)
    (ctx: Ctx)
    (initial: Scope)
    (run: (Scope -> unit) -> Ctx -> Outcome)
    : Outcome =
    let reported = HashSet<string>()
    let errGate = Object()

    let writeErr (line: string) =
        lock errGate (fun () -> ctx.Err.WriteLine line)

    let onError (message: string) =
        if not ctx.Json && lock reported (fun () -> reported.Add message) then
            writeErr $"sm: watch: {message}; polling for changes instead"

    let subscribe scope =
        let watching =
            if options.UseWatcher then
                watchers scope changes onError
            else
                []

        let poller =
            options.Poll
            |> Option.map (fun interval -> new Poller(scope, interval, changes))

        let close () =
            for w in watching do
                w.Dispose()

            poller |> Option.iter (fun p -> (p :> IDisposable).Dispose())

        scope, poller, close

    let mutable active = subscribe initial

    let replace scope =
        let previous, poller, close = active

        if scope <> previous then
            // Start the new subscriptions before dropping the old ones.
            active <- subscribe scope
            poller |> Option.iter (fun p -> p.Check())
            close ()

    let command = run replace

    let status () =
        if not ctx.Json then
            let time =
                DateTime.Now.ToString("HH:mm:ss", Globalization.CultureInfo.InvariantCulture)

            let scope, _, _ = active
            writeErr $"[{time}] watching {Scope.describe scope} (Ctrl+C to stop)"

    let rebase () =
        let _, poller, _ = active
        poller |> Option.iter (fun p -> p.Rebase())

    try
        match runOnce options ctx command with
        | Some(UsageError _ | UsageErrorSuggest _), code -> DoneWith code
        | _, code ->
            onRun code
            status ()

            try
                while not token.IsCancellationRequested do
                    changes.Wait(token)

                    // Debounce: wait until nothing has changed for a quiet period.
                    let mutable quiet = changes.Quiet

                    while quiet < options.Debounce do
                        if token.WaitHandle.WaitOne(options.Debounce - quiet) then
                            raise (OperationCanceledException token)

                        quiet <- changes.Quiet

                    // Clear pending before rebase/run so watcher events arriving during either aren't dropped.
                    changes.Take()
                    rebase ()
                    let _, code = runOnce options ctx command
                    onRun code
                    status ()
            with :? OperationCanceledException ->
                ()

            Done
    finally
        let _, _, close = active
        close ()

let runWithChanges changes options token onRun ctx scope command =
    loop changes options token onRun ctx scope (fun _ -> command)

/// Run the normal command with fresh discovery on every pass. Reuse the model resolution that
/// established the first scope. On later failures keep the last model reachable for repairs.
let runWithInputs options token onRun ctx model outputs (command: Ctx -> CommandInputs -> Outcome) =
    use changes = new Changes()
    let mutable previous = Set.empty
    let added = ResizeArray<Scope * Map<string, int64 * DateTime>>()
    let destinations = List.choose id outputs

    let observe input =
        match input with
        // The initial model folder will be subscribed before the command reads it.
        | LocalInput.Directory _ when previous.IsEmpty -> ()
        | _ when previous.Contains input -> ()
        | _ ->
            // A newly discovered file can change during the run, before its watcher starts.
            let scope = Scope.ofLocal (Set.singleton input) destinations
            added.Add(scope, snapshot scope)

    let fresh () =
        CommandInputs([ model ], outputs, observe)

    let mutable inputs = fresh ()

    match Scope.resolve model inputs with
    | Error e -> Failed e
    | Ok initial ->
        previous <- inputs.Local

        let run replace runCtx =
            try
                command runCtx inputs
            finally
                let local = inputs.Local

                let next =
                    match inputs.Resolve model with
                    | Ok _ ->
                        previous <- local
                        local
                    | Error _ -> Set.union previous local

                replace (Scope.ofLocal next inputs.Outputs)

                if added |> Seq.exists (fun (scope, before) -> snapshot scope <> before) then
                    changes.Notify()

                added.Clear()
                inputs <- fresh ()

        loop changes options token onRun ctx initial run

/// One entry point for a single run and --watch. Both use the same input and output declarations.
let command (ctx: Ctx) watch model outputs action =
    if not watch then
        action ctx (CommandInputs([ model ], outputs))
    else
        use cancel = new CancellationTokenSource()

        let handler =
            ConsoleCancelEventHandler(fun _ e ->
                e.Cancel <- true
                cancel.Cancel())

        Console.CancelKeyPress.AddHandler handler

        try
            let toTerminal =
                not ctx.Json
                && Object.ReferenceEquals(ctx.Out, Console.Out)
                && not Console.IsOutputRedirected

            runWithInputs
                {
                    Options.defaults with
                        Clear = toTerminal
                }
                cancel.Token
                ignore
                ctx
                model
                outputs
                action
        finally
            Console.CancelKeyPress.RemoveHandler handler

let modelScope model = Scope.ofModel model
