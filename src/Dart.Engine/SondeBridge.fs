namespace Dart.Engine

open System
open System.Globalization
open System.IO
open System.Security.Cryptography
open System.Text
open System.Text.RegularExpressions
open System.Threading.Tasks
open Microsoft.Data.Sqlite
open Dart.Core

type SondeStaticCheckSummary =
    { RelativePath: string
      Title: string
      Outline: (string * string * int * int) list
      ProbeIds: string list
      Targets: string list
      Inputs: string list
      Diagnostics: DocumentDiagnostic list
      Verdict: AssayVerdict }

type SondeSqliteVerificationReport =
    { BundleDir: string
      BundleDigest: DocumentDigest
      IsOperatorSealed: bool
      Verdict: AssayVerdict
      ProbesObserved: int
      LineageSummary: string
      DriftSummary: string
      Observations: (string * int * int * string) list
      CapturedStageValues: Map<string, string> }

/// Thin adapter (`SN-ADAPTER`) over unchanged `Sonde.Core` (`ContentDigest`, `Redactor`, `Sonde.Core.V3.Parser`)
/// plus isolated read-only SQLite probe verification (`SqliteOpenMode.ReadOnly` + `PRAGMA query_only = ON`).
[<RequireQualifiedAccess>]
module SondeBridge =
    /// Scrubs explicit secrets and common credential patterns using `Sonde.Core.Redactor`.
    let scrubText (knownSecrets: string list) (rawText: string) : string =
        if String.IsNullOrEmpty rawText then
            ""
        else
            let afterKnown, _ = Sonde.Core.Redactor.scrubSecrets knownSecrets rawText
            let afterPatterns, _ = Sonde.Core.Redactor.scrubDiagnosticStream knownSecrets [] afterKnown
            afterPatterns

    /// Validates a `sonde/v3` Markdown document using `Sonde.Core.V3.Parser.parse`.
    let checkSondeV3Markdown (relativePath: string) (rawMarkdown: string) : SondeStaticCheckSummary =
        match Sonde.Core.V3.Parser.parse relativePath rawMarkdown with
        | Error diag ->
            { RelativePath = relativePath
              Title = relativePath
              Outline = []
              ProbeIds = []
              Targets = []
              Inputs = []
              Diagnostics =
                [ { RelativePath = relativePath
                    Line = diag.Line
                    Message = diag.Format()
                    IsBlocking = true } ]
              Verdict = Fail }
        | Ok doc ->
            { RelativePath = relativePath
              Title = doc.Title |> Option.defaultValue relativePath
              Outline = doc.Probes |> List.map (fun p -> p.Id, p.Target, p.Span.First, p.Assertions.Length)
              ProbeIds = doc.Probes |> List.map _.Id
              Targets = doc.Probes |> List.map _.Target |> List.distinct
              Inputs = doc.Inputs
              Diagnostics = []
              Verdict = Pass }

    /// Computes a deterministic `SONDE_BUNDLE_SHA256` digest over all `.toml` and `.md` files in a Sonde bundle folder,
    /// validated through `Sonde.Core.ContentDigest.fromHexBytes`.
    let computeBundleDigest (bundleDirectoryPath: string) : Result<DocumentDigest, string> =
        if not (Directory.Exists bundleDirectoryPath) then
            Error $"Sonde bundle directory '{bundleDirectoryPath}' does not exist."
        else
            let files =
                Directory.EnumerateFiles(bundleDirectoryPath, "*", SearchOption.AllDirectories)
                |> Seq.filter (fun p ->
                    let ext = Path.GetExtension(p).ToLowerInvariant()
                    ext = ".md" || ext = ".toml")
                |> Seq.map (fun full ->
                    let rel = Path.GetRelativePath(bundleDirectoryPath, full).Replace('\\', '/')
                    rel, full)
                |> Seq.sortBy fst
                |> Seq.toList

            let registry = Path.Combine(bundleDirectoryPath, "sonde.reads.json")
            let settings = Path.Combine(bundleDirectoryPath, "sonde.toml")
            if File.Exists registry && File.Exists settings then
                // Sonde CLI TracePlan.definitionDigest. Hash membership is distinct from validation.
                let hash (bytes: byte[]) = "sha256:" + Convert.ToHexStringLower(SHA256.HashData bytes)
                let content = File.ReadAllBytes >> hash
                let entries =
                    files |> List.filter (fun (rel, _) -> rel.EndsWith(".md", StringComparison.Ordinal) && not (rel.StartsWith(".sonde/", StringComparison.Ordinal)))
                          |> List.map (fun (rel, full) -> rel, content full)
                let definition = "sonde/v3", content settings, content registry, entries
                System.Text.Json.JsonSerializer.SerializeToUtf8Bytes definition |> hash |> DocumentDigest.parse
            elif files.IsEmpty then
                Error $"Sonde bundle directory '{bundleDirectoryPath}' contains no .md or .toml files."
            else
                use sha = SHA256.Create()
                use ms = new MemoryStream()

                for (rel, full) in files do
                    let headerBytes = Encoding.UTF8.GetBytes($"file:{rel}\n")
                    ms.Write(headerBytes, 0, headerBytes.Length)
                    let contentBytes = File.ReadAllBytes(full)
                    ms.Write(contentBytes, 0, contentBytes.Length)
                    ms.WriteByte(byte '\n')

                let hashBytes = sha.ComputeHash(ms.ToArray())
                match Sonde.Core.ContentDigest.fromHexBytes hashBytes with
                | Error err -> Error err
                | Ok sondeDigest -> DocumentDigest.parse (Sonde.Core.ContentDigest.value sondeDigest)

    let private sqlParamRegex =
        Regex(@":'([A-Za-z_][A-Za-z0-9_]*)'", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds 200.)

    /// Executes a read-only verification pass over a local SQLite Sonde v3 bundle.
    /// Blocks execution with `Inconclusive` if the bundle lacks an operator-approved `SONDE_BUNDLE_SHA256` seal.
    let verifySealedSqliteBundleAsync
        (workspaceRoot: string)
        (bundleRelativeDir: string)
        (sealedApprovalOpt: SealedBundleApproval option)
        (inputs: Map<string, string>)
        : Task<SondeSqliteVerificationReport> =
        task {
            let normBundleDir = bundleRelativeDir.Replace('\\', '/').Trim('/')
            let fullBundleDir = Path.Combine(workspaceRoot, normBundleDir)

            match computeBundleDigest fullBundleDir with
            | Error msg ->
                return
                    { BundleDir = normBundleDir
                      BundleDigest = DocumentDigest.computeUtf8 ""
                      IsOperatorSealed = false
                      Verdict = ToolFailure
                      ProbesObserved = 0
                      LineageSummary = "Bundle digest calculation failed."
                      DriftSummary = msg
                      Observations = []
                      CapturedStageValues = Map.empty }
            | Ok liveDigest ->
                let isSealed =
                    sealedApprovalOpt
                    |> Option.exists (fun s -> s.BundleDigest = liveDigest && s.BundleRelativeDir = normBundleDir && not (String.IsNullOrWhiteSpace s.ApprovedBy))

                let sondeMdPath = Path.Combine(fullBundleDir, "sonde.md")
                let sondeTomlPath = Path.Combine(fullBundleDir, "sonde.toml")

                if not (File.Exists sondeMdPath) then
                    return
                        { BundleDir = normBundleDir
                          BundleDigest = liveDigest
                          IsOperatorSealed = isSealed
                          Verdict = Fail
                          ProbesObserved = 0
                          LineageSummary = "Missing sonde.md in bundle."
                          DriftSummary = $"Expected {sondeMdPath}."
                          Observations = []
                          CapturedStageValues = Map.empty }
                else
                    let! rawMd = File.ReadAllTextAsync(sondeMdPath)
                    match Sonde.Core.V3.Parser.parse "sonde.md" rawMd with
                    | Error diag ->
                        return
                            { BundleDir = normBundleDir
                              BundleDigest = liveDigest
                              IsOperatorSealed = isSealed
                              Verdict = Fail
                              ProbesObserved = 0
                              LineageSummary = "Static OKF v3 grammar check failed."
                              DriftSummary = diag.Format()
                              Observations = []
                              CapturedStageValues = Map.empty }
                    | Ok doc ->
                        let probeChain = doc.Probes |> List.map _.Id |> String.concat " -> "
                        if not isSealed then
                            return
                                { BundleDir = normBundleDir
                                  BundleDigest = liveDigest
                                  IsOperatorSealed = false
                                  Verdict = Inconclusive
                                  ProbesObserved = 0
                                  LineageSummary = $"Static plan valid ({doc.Probes.Length} probes: {probeChain})."
                                  DriftSummary =
                                    "Execution blocked: human operator must approve & seal SONDE_BUNDLE_SHA256 before reading targets."
                                  Observations = []
                                  CapturedStageValues = Map.empty }
                        else
                            let! tomlText =
                                if File.Exists sondeTomlPath then
                                    File.ReadAllTextAsync(sondeTomlPath)
                                else
                                    Task.FromResult("")

                            use sessions = new LocalTrace.Sessions()
                            let preparation =
                                if normBundleDir <> "sonde" then Error "Only the workspace sonde/ folder is supported."
                                elif File.Exists(Path.Combine(fullBundleDir, "sonde.reads.json")) then
                                    Error "Use the native Sonde runner for registered v3 plans."
                                elif computeBundleDigest fullBundleDir <> Ok liveDigest then Error "Bundle changed. Review it again."
                                else sessions.Prepare(fullBundleDir, tomlText, doc, inputs)
                            let mutable captures = Map.empty<string, string>
                            let failures = ResizeArray<string>()
                            let observed = ResizeArray<string * int * int * string>()
                            let mutable observedCount = 0
                            let mutable toolFault = match preparation with Ok () -> None | Error reason -> Some reason

                            for probe in doc.Probes do
                                if toolFault.IsNone then
                                    match probe.Request with
                                    | Sonde.Core.V3.Request.Select sqlStmt ->
                                        try
                                            let conn = sessions.Get probe.Target
                                            use cmd = conn.CreateCommand()
                                            let parameterizedSql =
                                                sqlParamRegex.Replace(
                                                    sqlStmt,
                                                    MatchEvaluator(fun m -> "@" + m.Groups[1].Value)
                                                )

                                            cmd.CommandText <- parameterizedSql

                                            for pName in probe.Parameters do
                                                let pVal =
                                                    inputs[pName]
                                                cmd.Parameters.AddWithValue("@" + pName, pVal) |> ignore

                                            use! reader = cmd.ExecuteReaderAsync()
                                            let rows = ResizeArray<Map<string, string>>()

                                            while reader.Read() do
                                                let mutable row = Map.empty
                                                for cIdx = 0 to reader.FieldCount - 1 do
                                                    let colName = reader.GetName(cIdx)
                                                    let colVal =
                                                        if reader.IsDBNull(cIdx) then
                                                            invalidOp "NULL observations require native Sonde."
                                                        else
                                                            Convert.ToString(reader.GetValue(cIdx), CultureInfo.InvariantCulture)
                                                    row <- Map.add colName colVal row
                                                rows.Add(row)

                                            observedCount <- observedCount + 1

                                            if rows.Count > 1 && (not probe.Captures.IsEmpty ||
                                                (probe.Assertions |> List.exists (fun item ->
                                                    match item.Value with
                                                    | Sonde.Core.V3.Assertion.Compare(Sonde.Core.V3.Selector.Column _, _, _, _) -> true
                                                    | _ -> false))) then
                                                invalidOp "The local runner requires exactly one row for column observations."
                                            let before = failures.Count
                                            let mutable firstMismatch = 0
                                            if rows.Count = 0 && not probe.Captures.IsEmpty then
                                                firstMismatch <- probe.Captures.Head.Line
                                                failures.Add($"Probe '{probe.Id}' returned no row to capture.")
                                            // Extract [Captures] from the single observed row.
                                            if rows.Count > 0 then
                                                let firstRow = rows[0]
                                                for cap in probe.Captures do
                                                    match cap.Value.Source with
                                                    | Sonde.Core.V3.Selector.Column colName ->
                                                        match Map.tryFind colName firstRow with
                                                        | Some v ->
                                                            captures <- Map.add $"{probe.Id}.{cap.Value.Name}" v captures
                                                        | None -> invalidOp "Missing capture column."
                                                    | _ -> invalidOp "Unsupported capture."

                                            // Evaluate [Asserts].
                                            for assertion in probe.Assertions do
                                                match assertion.Value with
                                                | Sonde.Core.V3.Assertion.Compare(Sonde.Core.V3.Selector.Rows, _, Sonde.Core.V3.Comparison.Equal, Sonde.Core.V3.Operand.Literal lit) ->
                                                    let expectedRows = lit.GetInt32()
                                                    if rows.Count <> expectedRows then
                                                        failures.Add(
                                                            $"Probe '{probe.Id}' expected rows == {expectedRows}, observed {rows.Count}."
                                                        )
                                                | Sonde.Core.V3.Assertion.Compare(Sonde.Core.V3.Selector.Column colName, _, Sonde.Core.V3.Comparison.Equal, operand) ->
                                                    if rows.Count = 0 then
                                                        failures.Add(
                                                            $"Probe '{probe.Id}' cannot check column '{colName}' because 0 rows were returned."
                                                        )
                                                    else
                                                        let actual =
                                                            rows[0][colName]

                                                        let expected =
                                                            match operand with
                                                            | Sonde.Core.V3.Operand.Input inp ->
                                                                inputs[inp]
                                                            | Sonde.Core.V3.Operand.Reference(stage, cap) ->
                                                                captures[$"{stage}.{cap}"]
                                                            | Sonde.Core.V3.Operand.Literal lit ->
                                                                lit.ToString()
                                                            | Sonde.Core.V3.Operand.SameRow(otherCol, _) ->
                                                                rows[0][otherCol]

                                                        if actual <> expected then
                                                            failures.Add(
                                                                $"Drift in probe '{probe.Id}' column '{colName}': observed '{actual}' != expected '{expected}'."
                                                            )
                                                | _ -> invalidOp "Unsupported assertion."
                                                if failures.Count > before && firstMismatch = 0 then firstMismatch <- assertion.Line
                                            let reason = failures |> Seq.skip before |> String.concat "\n"
                                            observed.Add(probe.Id, rows.Count, firstMismatch, reason)
                                        with ex ->
                                            toolFault <- Some(scrubText [] ex.Message)
                                    | _ ->
                                        toolFault <- Some $"Probe '{probe.Id}' uses non-SQLite target in local pilot runner."

                            let verdict, driftText =
                                match preparation, toolFault with
                                | Error reason, _ -> Inconclusive, $"No queries ran. {reason}"
                                | _, Some fault -> ToolFailure, $"Tool failure: {fault}"
                                | _, None when failures.Count > 0 ->
                                    Fail, String.concat " | " failures
                                | _, None ->
                                    Pass, $"All {observedCount} read-only SQLite probes agreed across stages."

                            return
                                { BundleDir = normBundleDir
                                  BundleDigest = liveDigest
                                  IsOperatorSealed = true
                                  Verdict = verdict
                                  ProbesObserved = observedCount
                                  LineageSummary =
                                    $"Executed {observedCount}/{doc.Probes.Length} probes ({probeChain}) in read-only mode."
                                  DriftSummary = driftText
                                  Observations = List.ofSeq observed
                                  CapturedStageValues = captures }
        }
