namespace Dart.Engine

open System
open System.IO
open System.Text.RegularExpressions
open Microsoft.Data.Sqlite
open Sonde.Core.V3

/// The local SQLite dialect is deliberately smaller than native Sonde. A plan
/// outside it stops before opening any target, even if only one step uses it.
[<RequireQualifiedAccess>]
module internal LocalTrace =
    let private require condition message =
        if not condition then invalidOp message

    let private targetFiles (config: string) =
        let mutable section = ""
        let mutable names = Set.empty
        let mutable paths = Map.empty
        let mutable kinds = Set.empty
        let matches expression line = Regex.Match(line, expression, RegexOptions.NonBacktracking)
        for line in config.Replace("\r\n", "\n").Split('\n') |> Array.map _.Trim() do
            let header = matches @"^\[targets\.([A-Za-z_][\w-]*)\]$" line
            let path = matches """^db_path\s*=\s*"((?:\.\./fixtures/)?[a-zA-Z0-9_-]+\.sqlite)"$""" line
            match line with
            | "" -> ()
            | s when s.StartsWith("#", StringComparison.Ordinal) -> ()
            | "[bundle]" -> section <- ""
            | _ when header.Success ->
                section <- header.Groups[1].Value
                require (not (names.Contains section)) "Duplicate target."
                names <- names.Add section
            | _ when section = "" && (matches """^(name\s*=\s*"[^"]*"|redact_fields\s*=\s*\[[^\]]*\])$""" line).Success -> ()
            | _ when section <> "" && (matches """^kind\s*=\s*"sqlite"$""" line).Success ->
                require (not (kinds.Contains section)) "Duplicate target kind."
                kinds <- kinds.Add section
            | _ when section <> "" && path.Success ->
                require (not (paths.ContainsKey section)) "Duplicate database path."
                paths <- Map.add section path.Groups[1].Value paths
            | _ -> invalidOp "Only local SQLite targets with a declared kind and a confined .sqlite file are supported."
        require (names = kinds && names.Count = paths.Count && names.Count > 0) "Incomplete SQLite target configuration."
        paths

    let private targetPath root (relative: string) =
        let path = Path.GetFullPath(Path.Combine(root, relative))
        let rec physical (entry: FileSystemInfo) =
            require (entry.Exists && isNull entry.LinkTarget) "A target is missing or uses a link."
            match Directory.GetParent entry.FullName with
            | null -> ()
            | parent -> physical parent
        physical (FileInfo path)
        require (OperatingSystem.IsLinux()) "This pilot can prove local file permissions on Linux only."
        let status = File.ReadAllLines("/proc/self/status")
        let field name = status |> Array.find (fun s -> s.StartsWith(name + ":", StringComparison.Ordinal))
        require ((field "Uid").Split('\t')[2] <> "0" && (field "CapEff").EndsWith("0000000000000000", StringComparison.Ordinal))
            "Use an unprivileged operator without process capabilities."
        let write = UnixFileMode.UserWrite ||| UnixFileMode.GroupWrite ||| UnixFileMode.OtherWrite
        require (File.GetUnixFileMode(path) &&& write = enum<UnixFileMode> 0) "A configured target permits writes."
        for suffix in [ "-wal"; "-shm"; "-journal" ] do
            require (not (File.Exists(path + suffix))) "Use a frozen SQLite snapshot without sidecars."
        path

    let private validateStep (probe: Probe) =
        match probe.Request with
        | Select _ -> ()
        | _ -> invalidOp $"Unsupported local request in {probe.Id}."
        require (probe.Coverage.IsNone && probe.Options.IsEmpty) $"Unsupported coverage or limits in {probe.Id}."
        for capture in probe.Captures do
            match capture.Value.Source with
            | Column _ -> ()
            | _ -> invalidOp $"Unsupported capture at line {capture.Line}."
        for assertion in probe.Assertions do
            match assertion.Value with
            | Compare(Rows, _, Equal, Literal value) when value.ValueKind = System.Text.Json.JsonValueKind.Number ->
                value.GetInt32() |> ignore
            | Compare(Column _, _, Equal, _) -> ()
            | _ -> invalidOp $"Unsupported assertion at line {assertion.Line}. The pilot accepts row and column equality only."

    /// Hold the exact preflighted handles across execution. No trial writes.
    type Sessions() =
        let connections = Collections.Generic.Dictionary<string, SqliteConnection>()
        member _.Get target = connections[target]
        member _.Prepare(root, config, doc: Document, inputs: Map<string,string>) =
            try
                require (not doc.Probes.IsEmpty) "There are no probes to verify."
                let paths = targetFiles config
                for name in doc.Inputs @ (doc.Probes |> List.collect _.Parameters) do
                    require (inputs |> Map.tryFind name |> Option.exists (String.IsNullOrWhiteSpace >> not)) $"Enter a value for {name}."
                for probe in doc.Probes do
                    validateStep probe
                    require (paths.ContainsKey probe.Target) $"Unknown target {probe.Target}."
                let files = paths |> Map.map (fun _ relative -> targetPath root relative)
                for KeyValue(name, path) in files do
                    let builder = SqliteConnectionStringBuilder(DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false)
                    let conn = new SqliteConnection(builder.ConnectionString)
                    connections.Add(name, conn)
                    conn.Open()
                    use cmd = conn.CreateCommand()
                    cmd.CommandText <- "PRAGMA query_only = ON;"
                    cmd.ExecuteNonQuery() |> ignore
                    cmd.CommandText <- "PRAGMA query_only;"
                    require (Convert.ToInt32(cmd.ExecuteScalar()) = 1 &&
                             SQLitePCL.raw.sqlite3_db_readonly(conn.Handle, "main") = 1 &&
                             String.Equals(conn.DataSource, path, StringComparison.Ordinal))
                        $"Read-only proof failed for {name}."
                Ok()
            with ex -> Error ex.Message
        interface IDisposable with
            member _.Dispose() =
                for connection in connections.Values do connection.Dispose()
