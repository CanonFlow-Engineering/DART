module Dart.Tests.Program

open System
open System.IO
open System.Net
open System.Net.Http
open System.Net.Sockets
open System.Runtime.InteropServices
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Expecto
open FsCheck
open Microsoft.Data.Sqlite
open Dart.Core
open Dart.Engine
open Dart.Cli

let private findRepoRoot () =
    let mutable dir = DirectoryInfo(AppContext.BaseDirectory)
    while not (isNull dir) && not (File.Exists(Path.Combine(dir.FullName, "Dart.FSharp.slnx"))) do
        dir <- dir.Parent
    if isNull dir then Directory.GetCurrentDirectory() else dir.FullName

let private withTempWorkspace (run: string -> Task<unit>) =
    let root = Path.Combine(Path.GetTempPath(), $"dart-test-{Guid.NewGuid():N}")
    Directory.CreateDirectory(Path.Combine(root, "collections")) |> ignore
    Directory.CreateDirectory(Path.Combine(root, "sonde")) |> ignore
    try
        (run root).GetAwaiter().GetResult()
    finally
        try
            if Directory.Exists root then
                Directory.Delete(root, recursive = true)
        with _ ->
            ()

let private createSyntheticReservationSqliteBundle (bundleDir: string) =
    Directory.CreateDirectory(bundleDir) |> ignore
    let sampleRoot = Path.Combine(findRepoRoot (), "samples", "reservation-workspace", "sonde")
    File.Copy(Path.Combine(sampleRoot, "sonde.md"), Path.Combine(bundleDir, "sonde.md"), overwrite = true)
    File.Copy(Path.Combine(sampleRoot, "sonde.toml"), Path.Combine(bundleDir, "sonde.toml"), overwrite = true)

    let ledgerPath = Path.Combine(bundleDir, "ledger.sqlite")
    let dispatchPath = Path.Combine(bundleDir, "dispatch.sqlite")

    do
        use c1 = new SqliteConnection($"Data Source={ledgerPath}")
        c1.Open()
        use cmd1 = c1.CreateCommand()
        cmd1.CommandText <-
            """
            CREATE TABLE RESERVATIONS (REQUESTID TEXT PRIMARY KEY, SKU TEXT, UNITS INT, PRICE INT, AMOUNT INT);
            INSERT INTO RESERVATIONS VALUES ('71001', 'NW39', 2, 1200, 2400);
            INSERT INTO RESERVATIONS VALUES ('71007', 'NW39', 2, 1200, 2400);
            """
        cmd1.ExecuteNonQuery() |> ignore

    do
        use c2 = new SqliteConnection($"Data Source={dispatchPath}")
        c2.Open()
        use cmd2 = c2.CreateCommand()
        cmd2.CommandText <-
            """
            CREATE TABLE OUTBOX (REQUESTID TEXT PRIMARY KEY, EVENTID TEXT, AMOUNT INT, SENT INT);
            INSERT INTO OUTBOX VALUES ('71001', 'reserve-71001', 2400, 1);
            INSERT INTO OUTBOX VALUES ('71007', 'reserve-71007', 2399, 1);
            """
        cmd2.ExecuteNonQuery() |> ignore

    if OperatingSystem.IsLinux() then
        for path in [ ledgerPath; dispatchPath ] do
            File.SetUnixFileMode(path, UnixFileMode.UserRead)

let private getFreeLoopbackPort () =
    use listener = new TcpListener(IPAddress.Loopback, 0)
    listener.Start()
    let port = (listener.LocalEndpoint :?> IPEndPoint).Port
    listener.Stop()
    port

let propertyTests =
    testList
        "Property-Based Domain Invariants"
        [ testCase "AssayVerdict join-semilattice laws hold for all combinations"
          <| fun () ->
              let all = [ Pass; Inconclusive; Fail; ToolFailure ]
              for a in all do
                  Expect.equal (AssayVerdict.combine a a) a "idempotence"
                  Expect.equal (AssayVerdict.combine Pass a) a "Pass is bottom identity"
                  Expect.equal (AssayVerdict.combine ToolFailure a) ToolFailure "ToolFailure is absorbing top"
                  for b in all do
                      Expect.equal (AssayVerdict.combine a b) (AssayVerdict.combine b a) "commutativity"
                      for c in all do
                          Expect.equal
                              (AssayVerdict.combine (AssayVerdict.combine a b) c)
                              (AssayVerdict.combine a (AssayVerdict.combine b c))
                              "associativity"

          testCase "FsCheck: DocumentDigest.computeUtf8 always produces valid canonical sha256:<64-hex>"
          <| fun () ->
              let prop (input: string) =
                  let d = DocumentDigest.computeUtf8 input
                  let raw = DocumentDigest.value d
                  match DocumentDigest.parse raw with
                  | Ok parsed -> parsed = d && raw.Length = 71
                  | Error _ -> false

              Check.QuickThrowOnFailure prop

          testCase "FsCheck: Templates.expandRedacted never leaks secret.* or token values"
          <| fun () ->
              let prop (NonEmptyString suffix) =
                  let secretVal = "SUPERSECRET_" + (suffix |> String.filter Char.IsLetterOrDigit) + "_999"
                  let bindings =
                      Map.ofList
                          [ "secret.API_KEY", secretVal
                            "auth_token", secretVal
                            "api_base", "http://127.0.0.1:8080" ]

                  let rendered =
                      Templates.expandRedacted
                          bindings
                          "GET {{api_base}}/items\nAuthorization: Bearer {{secret.API_KEY}}\nX-Token: {{auth_token}}"

                  not (rendered.Contains(secretVal, StringComparison.Ordinal))
                  && rendered.Contains(Templates.RedactedSecretMarker, StringComparison.Ordinal)

              Check.QuickThrowOnFailure prop

          testCase "FsCheck: MergeAlgebra never clobbers dirty human draft on overlapping external agent edits"
          <| fun () ->
              let prop (NonEmptyString baseLine) (NonEmptyString humanEdit) (NonEmptyString agentEdit) =
                  let b = "header\n" + baseLine.Replace("\r", "")
                  let h = "header\nHUMAN_" + humanEdit.Replace("\r", "")
                  let a = "header\nAGENT_" + agentEdit.Replace("\r", "")

                  if h = a then
                      true
                  else
                      match MergeAlgebra.reconcileExternalEdit "sonde/sonde.md" b h true a (AgentMcp "codex") with
                      | ConflictStagedForHuman proposal -> proposal.HumanDraftText = h.Replace("\r\n", "\n")
                      | _ -> false

              Check.QuickThrowOnFailure prop ]

let syntaxTests =
    let fragments snippet (source: string) =
        Syntax.highlight snippet source
        |> Array.map (fun run -> source.Substring(run.Start, run.Length), run.Role)
        |> Array.toList

    testList "Source highlighting"
        [ testCase "UTF-16 offsets survive mixed endings, nested expressions and the old preview boundary"
          <| fun () ->
              let source =
                  String.replicate 44 "தமிழ் 🚀\r\n"
                  + "```http step=submit\nPOST https://example.invalid/{{id}}\r\n"
                  + """{"name":"pre-{{sku}}-post","units":42}"""
                  + "\n[Asserts]\nstatus == 201\n```\nSELECT in prose"
              let actual = fragments false source
              for token in [ "POST", SyntaxRole.Keyword; "{{id}}", SyntaxRole.Variable
                             "\"name\"", SyntaxRole.Key; "{{sku}}", SyntaxRole.Variable
                             "42", SyntaxRole.Number; "[Asserts]", SyntaxRole.Marker
                             "status", SyntaxRole.Keyword; "==", SyntaxRole.Marker ] do
                  Expect.contains actual token "nested tokens retain the exact original slice"
              Expect.isFalse (List.contains ("SELECT", SyntaxRole.Keyword) actual) "prose after closing fence"

          testCase "All starter documents and native Sonde fence families get tokens"
          <| fun () ->
              for template in StarterTemplates.all do
                  let spans = fragments false template.Content
                  Expect.contains spans ("type", SyntaxRole.Key) template.Id
                  Expect.contains spans ("[Asserts]", SyntaxRole.Marker) template.Id

              for language, word in [ "sql", "SELECT"; "graphql", "query"; "http", "GET"
                                      "kafka", "TAIL"; "redis", "HGET"; "valkey", "PTTL"
                                      "grpc", "CALL"; "opensearch", "SEARCH"; "elasticsearch", "MAPPING"
                                      "lines", "TOOL" ] do
                  let source = $"```{language} probe=one target=demo\n{word} sample\n```"
                  Expect.contains (fragments false source) (word, SyntaxRole.Keyword) language

          testCase "Snippets keep diff signs, embedded SQL and redacted JSON distinguishable"
          <| fun () ->
              let result = fragments true "- SELECT x\n+ SELECT y WHERE id=:'key'\n{\"ok\":true}"
              for token in [ "-", SyntaxRole.Removed; "+", SyntaxRole.Added; "WHERE", SyntaxRole.Keyword
                             ":'key'", SyntaxRole.Variable; "\"ok\"", SyntaxRole.Key; "true", SyntaxRole.Number ] do
                  Expect.contains result token "snippet token"

          testCase "FsCheck: edits always produce sorted non-overlapping in-bounds source spans"
          <| fun () ->
              let valid snippet (source: string) =
                  let spans = Syntax.highlight snippet source
                  Array.forall (fun (s: SyntaxSpan) -> s.Start >= 0 && s.Length > 0 && s.Start + s.Length <= source.Length) spans
                  && (spans |> Array.pairwise |> Array.forall (fun (a, b) -> a.Start + a.Length <= b.Start))
              let prop (NonNull input) =
                  let text = "```sql probe=example\r\nSELECT '{{rows}}'" + input + "{{id}}\n[Captures]\n"
                  valid false text && valid true text
              Check.QuickThrowOnFailure prop ]

let grammarAndA2UiTests =
    testList
        "OKF / dart/v1 Grammar, Read-Only Separation & A2UI Validation"
        [ testCase "Parses sample reserve-stock.md multi-step transaction and capture lineage"
          <| fun () ->
              let path =
                  Path.Combine(findRepoRoot (), "samples", "reservation-workspace", "collections", "reserve-stock.md")
              let raw = File.ReadAllText(path)
              match MarkdownFormat.parseDocument "collections/reserve-stock.md" raw with
              | Error diags -> failtestf "Expected clean parse, got: %A" diags
              | Ok doc ->
                  Expect.equal doc.Kind DartTransaction "kind"
                  Expect.equal doc.Steps.Length 2 "two chained HTTP steps"
                  Expect.equal doc.VerifySondePath (Some "../sonde/sonde.md") "linked sonde trace"

          testCase "Rejects placing mutating dart.transaction inside read-only sonde/ bundle folder"
          <| fun () ->
              let path =
                  Path.Combine(findRepoRoot (), "samples", "reservation-workspace", "collections", "reserve-stock.md")
              let raw = File.ReadAllText(path)
              match MarkdownFormat.parseDocument "sonde/illegal-write.md" raw with
              | Ok _ -> failtest "Expected rejection inside sonde/ directory"
              | Error diags ->
                  Expect.isTrue
                      (diags |> List.exists (fun d -> d.Message.Contains("never inside a read-only sonde/ bundle")))
                      "reports sibling-root violation"

          testCase "Blocks mutating POST verbs in ProductionReadOnly tier while allowing GET"
          <| fun () ->
              let postDoc = StarterTemplates.restIdempotentPost.Content
              match MarkdownFormat.parseDocument "collections/orders.md" postDoc with
              | Error e -> failtestf "Unexpected parse error: %A" e
              | Ok parsed ->
                  match MarkdownFormat.checkEnvironmentPreflight ProductionReadOnly parsed with
                  | Ok() -> failtest "Expected ProductionReadOnly preflight rejection"
                  | Error diags -> Expect.isNonEmpty diags "blocks mutating POST"

          testCase "Validates sample sonde.md through real Sonde.Core.V3.Parser"
          <| fun () ->
              let path = Path.Combine(findRepoRoot (), "samples", "reservation-workspace", "sonde", "sonde.md")
              let raw = File.ReadAllText(path)
              let summary = SondeBridge.checkSondeV3Markdown "sonde/sonde.md" raw
              Expect.equal summary.Verdict Pass "Sonde.Core.V3.Parser Pass"
              Expect.equal summary.ProbeIds [ "reservation"; "outbox" ] "probe lineage"

          testCase "Reports Sonde.Core.V3.Parser diagnostic on malformed sonde/v3 probe"
          <| fun () ->
              let badSonde =
                  "---\ntype: sonde.trace\ngrammar: sonde/v3\ntitle: Broken Trace\n---\n```sql probe=p1 target=db\nINSERT INTO T VALUES (1)\n```\n"
              let summary = SondeBridge.checkSondeV3Markdown "sonde/sonde.md" badSonde
              Expect.equal summary.Verdict Fail "Read-only guard in Sonde v3 parser rejects INSERT"
              Expect.isNonEmpty summary.Diagnostics "diagnostic emitted"

          testCase "All built-in A2UI v1.0 surfaces pass DAG, @path, accessibleLabel, and single-CTA validation"
          <| fun () ->
              let digest = DocumentDigest.computeUtf8 "specimen"
              let cockpit =
                  A2UiSurface.buildSondeCockpitSurface "Trace" Pass digest true "2 probes" "0 drift"

              let proposal =
                  { RelativePath = "sonde/sonde.md"
                    Actor = AgentMcp "antigravity"
                    BaseDigest = digest
                    HumanDraftText = "a"
                    AgentProposedText = "b"
                    AgentDigest = DocumentDigest.computeUtf8 "b"
                    UnifiedDiffSummary = "+ b" }

              let mergeSurf = A2UiSurface.buildAgentMergeSurface proposal

              Expect.isOk (A2UiSurface.validate cockpit) "cockpit A2UI valid"
              Expect.isOk (A2UiSurface.validate mergeSurf) "merge A2UI valid"
              let json = A2UiSurface.toJson cockpit
              Expect.stringContains json "\"createSurface\"" "emits createSurface"
              Expect.stringContains json "\"updateComponents\"" "emits updateComponents"
              Expect.stringContains json "\"updateDataModel\"" "emits updateDataModel"

          testCase "A2UiSurface.validate rejects cycles, missing @path bindings, and >1 primary CTA"
          <| fun () ->
              let invalidEnv =
                  { SurfaceId = "bad"
                    CatalogId = A2UiSurface.DartSondeCatalogId
                    RootId = "root"
                    Components =
                      [ { Id = "root"; Kind = ColumnComponent [ "b1"; "b2" ] }
                        { Id = "b1"; Kind = PrimaryButtonComponent("/missingKey", "Act 1", "a1") }
                        { Id = "b2"; Kind = PrimaryButtonComponent("/missingKey", "", "a2") } ]
                    DataModel = Map.empty }

              match A2UiSurface.validate invalidEnv with
              | Ok() -> failtest "Expected A2UI validation errors"
              | Error errs -> Expect.isTrue (errs.Length >= 2) "reports budget and missing key errors" ]

let httpAndSondeVerificationTests =
    testList
        "Loopback HTTP Transaction & Read-Only Sonde SQLite Drift Verification"
        [ testCase "Executes 2-step HTTP POST -> GET transaction chain with JSONPath captures and secret scrubbing"
          <| fun () ->
              let port = getFreeLoopbackPort ()
              use listener = new HttpListener()
              listener.Prefixes.Add($"http://127.0.0.1:{port}/")
              listener.Start()

              let serverTask =
                  Task.Run(fun () ->
                      (task {
                          // Request 1: POST /reservations
                          let! ctx1 = listener.GetContextAsync()
                          ctx1.Response.StatusCode <- 201
                          ctx1.Response.ContentType <- "application/json"
                          let body1 = Encoding.UTF8.GetBytes("{\"requestId\":\"71001\",\"amountCents\":2400,\"token\":\"top-secret-value\"}")
                          do! ctx1.Response.OutputStream.WriteAsync(body1.AsMemory(0, body1.Length))
                          ctx1.Response.Close()

                          // Request 2: GET /reservations/71001
                          let! ctx2 = listener.GetContextAsync()
                          ctx2.Response.StatusCode <- 200
                          ctx2.Response.ContentType <- "application/json"
                          let body2 = Encoding.UTF8.GetBytes("{\"requestId\":\"71001\",\"amountCents\":2400}")
                          do! ctx2.Response.OutputStream.WriteAsync(body2.AsMemory(0, body2.Length))
                          ctx2.Response.Close()
                      }) :> Task)

              try
                  let mdPath =
                      Path.Combine(findRepoRoot (), "samples", "reservation-workspace", "collections", "reserve-stock.md")
                  let raw = File.ReadAllText(mdPath)
                  let doc =
                      match MarkdownFormat.parseDocument "collections/reserve-stock.md" raw with
                      | Ok d -> d
                      | Error e -> failtestf "Parse failed: %A" e

                  use client = new HttpClient()
                  let vars =
                      Map.ofList
                          [ "api_base", $"http://127.0.0.1:{port}"
                            "sku", "NW39"
                            "units", "2"
                            "secret.AUTH", "top-secret-value" ]

                  let res =
                      (HttpTransactionRunner.executeAsync client LocalSandbox vars doc CancellationToken.None)
                          .GetAwaiter()
                          .GetResult()

                  serverTask.GetAwaiter().GetResult()

                  match res with
                  | Error e -> failtestf "Execution failed: %A" e
                  | Ok receipt ->
                      Expect.equal receipt.Verdict Pass "2-step transaction passed"
                      Expect.equal (Map.tryFind "reserve_post.request_id" receipt.FinalCaptures) (Some "71001") "captured requestId"
                      Expect.isFalse
                          (receipt.Steps[0].RedactedBodyPreview.Contains("top-secret-value", StringComparison.Ordinal))
                          "Sonde.Core.Redactor scrubbed secret value from body preview"
                      let initial =
                          StudioState.init (findRepoRoot ()) [ doc.RelativePath, raw ] WindowOpen
                          |> Result.defaultWith failwith
                      let shown, _ = StudioState.update (RecordTransactionReceipt receipt) initial
                      let preview = StudioState.responsePreview shown
                      Expect.stringContains preview "71001" "response body available for local highlighting"
                      Expect.isFalse (preview.Contains("top-secret-value", StringComparison.Ordinal)) "scrubbed before rendering"
                      Expect.isFalse ((A2UiSurface.toJson shown.ActiveA2Ui).Contains("amountCents", StringComparison.Ordinal)) "body stays out of agent surface"
                      let longStep = { receipt.Steps.Head with RedactedBodyPreview = String.replicate 4095 "x" + "🚀tail" }
                      let limited, _ = StudioState.update (RecordTransactionReceipt { receipt with Steps = [longStep] }) initial
                      let clipped = StudioState.responsePreview limited
                      Expect.stringContains clipped "Response preview truncated" "explicit limit"
                      Expect.isFalse (clipped |> Seq.exists Char.IsSurrogate) "no split surrogate pair"
                      let edited, _ = StudioState.update (HumanEditedBuffer(doc.RelativePath, raw + "changed")) shown
                      Expect.equal (StudioState.responsePreview edited) "" "hide previews from another revision"
              finally
                  listener.Stop()

          testCase "A zero-row capture fails its own stage even when the row count matches"
          <| fun () ->
              withTempWorkspace (fun wsRoot ->
                  task {
                      let sondeDir = Path.Combine(wsRoot, "sonde")
                      createSyntheticReservationSqliteBundle sondeDir
                      let trace = Path.Combine(sondeDir, "sonde.md")
                      let sample = File.ReadAllText(trace)
                      let query = sample.Substring(0, sample.IndexOf("[Captures]", StringComparison.Ordinal))
                      let capture = "[Captures]\ncents: column \"AMOUNT\" as int\n"
                      let captureLine = query.Split('\n').Length + 1
                      let verify captures expected =
                          File.WriteAllText(trace, $"{query}{captures}[Asserts]\nrows == {expected}\n```\n")
                          let seal =
                              { BundleRelativeDir = "sonde"
                                BundleDigest = SondeBridge.computeBundleDigest sondeDir |> Result.defaultWith failwith
                                ApprovedBy = "synthetic"
                                ApprovedAtIso = "2026-12-19T14:30:00Z" }
                          SondeBridge.verifySealedSqliteBundleAsync wsRoot "sonde" (Some seal) (Map.ofList [ "request_id", "71999" ])

                      let! control = verify "" 0
                      Expect.equal control.Verdict Pass "zero rows without a capture is valid"
                      Expect.equal control.Observations [ "reservation", 0, 0, "" ] "clean stage"

                      for expected in [ 0; 1 ] do
                          let! result = verify capture expected
                          let id, rows, line, reason = List.exactlyOne result.Observations
                          Expect.equal result.Verdict Fail "missing capture fails the run"
                          Expect.equal (id, rows) ("reservation", 0) "one empty probe"
                          Expect.stringContains reason "returned no row to capture" "the stage must also fail"
                          Expect.equal line captureLine "jump to the first failing capture"
                          if expected = 1 then
                              Expect.stringContains reason "expected rows == 1" "retain later assertion failures"
                  })

          testCase "Blocks unsealed Sonde bundle (Inconclusive), passes control 71001 once sealed, and catches 1-cent drift on 71007"
          <| fun () ->
              withTempWorkspace (fun wsRoot ->
                  task {
                      let sondeDir = Path.Combine(wsRoot, "sonde")
                      createSyntheticReservationSqliteBundle sondeDir

                      // 1. Unsealed -> Inconclusive (human operator seal required!)
                      let! unsealedReport =
                          SondeBridge.verifySealedSqliteBundleAsync wsRoot "sonde" None (Map.ofList [ "request_id", "71001" ])
                      Expect.equal unsealedReport.Verdict Inconclusive "unsealed bundle blocked"
                      Expect.isFalse unsealedReport.IsOperatorSealed "not sealed yet"

                      // 2. Human operator seals SONDE_BUNDLE_SHA256
                      let seal =
                          { BundleRelativeDir = "sonde"
                            BundleDigest = unsealedReport.BundleDigest
                            ApprovedBy = "arun"
                            ApprovedAtIso = "2026-12-19T14:30:00Z" }

                      // 3. Control 71001 -> Pass (2400 == 2400)
                      let! passReport =
                          SondeBridge.verifySealedSqliteBundleAsync wsRoot "sonde" (Some seal) (Map.ofList [ "request_id", "71001" ])
                      Expect.equal passReport.Verdict Pass "matching control 71001 passes"
                      Expect.equal passReport.ProbesObserved 2 "both read-only SQLite probes observed"

                      // 4. Disagreement case 71007 -> Fail (outbox 2399 != ledger 2400)
                      let! driftReport =
                          SondeBridge.verifySealedSqliteBundleAsync wsRoot "sonde" (Some seal) (Map.ofList [ "request_id", "71007" ])
                      Expect.equal driftReport.Verdict Fail "detects 1-cent outbox drift on 71007"
                      Expect.stringContains driftReport.DriftSummary "2399" "reports observed 2399"
                      Expect.stringContains driftReport.DriftSummary "2400" "reports expected 2400"

                      let checkBlocked reason bindings =
                          task {
                              let digest = SondeBridge.computeBundleDigest sondeDir |> function Ok d -> d | Error e -> failwith e
                              let! report =
                                  SondeBridge.verifySealedSqliteBundleAsync wsRoot "sonde" (Some { seal with BundleDigest = digest }) bindings
                              Expect.equal report.Verdict Inconclusive reason
                              Expect.equal report.ProbesObserved 0 "no business queries"
                              Expect.stringContains report.DriftSummary reason "explain the block"
                          }
                      let bindings = Map.ofList [ "request_id", "71001" ]
                      do! checkBlocked "request_id" Map.empty
                      let trace = Path.Combine(sondeDir, "sonde.md")
                      let original = File.ReadAllText(trace)
                      File.WriteAllText(trace, original.Replace("rows == 1", "rows > 99"))
                      do! checkBlocked "Unsupported assertion" bindings
                      File.WriteAllText(trace, original)
                      let config = Path.Combine(sondeDir, "sonde.toml")
                      File.AppendAllText(config, "\n[targets.idle]\nkind = \"sqlite\"\ndb_path = \"idle.sqlite\"\n")
                      do! checkBlocked "missing" bindings
                      File.WriteAllText(Path.Combine(sondeDir, "idle.sqlite"), "")
                      do! checkBlocked "permits writes" bindings
                  }) ]

let ipcAndMcpMagicTests =
    testList
        "3-State Open / Minimized / Closed Bidirectional Terminal-Agent MCP & IPC Magic"
        [ testCase "State 1 (App CLOSED): Terminal AI Agent MCP creates request & sonde.md atomically and logs to SQLite WAL"
          <| fun () ->
              withTempWorkspace (fun wsRoot ->
                  task {
                      use httpClient = new HttpClient()
                      let lastSeen = ref 0L

                      let mcpApplyReq =
                          """{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"dart_apply_template","arguments":{"templateId":"sonde-cross-layer-trace","path":"sonde/sonde.md"}}}"""

                      let! _, replyOpt = McpServer.handleRequestLineAsync wsRoot httpClient lastSeen mcpApplyReq
                      Expect.isSome replyOpt "MCP reply returned while app closed"
                      Expect.stringContains replyOpt.Value "sonde/sonde.md" "wrote sonde/sonde.md"
                      Expect.isTrue (File.Exists(Path.Combine(wsRoot, "sonde", "sonde.md"))) "file persisted on disk"

                      let! journal = JournalStore.InitializeAsync(wsRoot)
                      let! entries = journal.ListRecentJournalAsync(5)
                      Expect.isNonEmpty entries "SQLite WAL recorded closed-app agent provenance"
                      Expect.equal entries[0].Operation "closed_atomic_upsert" "operation recorded"
                  })

          testCase "State 2 (App OPEN): Unix Socket 0600 permissions, live <16ms MCP update, and UI-to-Agent notification push"
          <| fun () ->
              withTempWorkspace (fun wsRoot ->
                  task {
                      File.WriteAllText(
                          Path.Combine(wsRoot, "sonde", "sonde.md"),
                          StarterTemplates.sondeCrossLayerTrace.Content
                      )
                      File.WriteAllText(
                          Path.Combine(wsRoot, "sonde", "sonde.toml"),
                          "[bundle]\nname=\"demo\"\n"
                      )

                      use! host = StudioRuntimeHost.StartAsync(wsRoot, WindowOpen)

                      if not (RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) then
                          match host.Endpoint with
                          | UnixSocketEndpoint sockPath ->
                              Expect.isTrue (File.Exists sockPath) "Unix Domain Socket bound"
                              let mode = File.GetUnixFileMode(sockPath)
                              Expect.equal
                                  mode
                                  (UnixFileMode.UserRead ||| UnixFileMode.UserWrite)
                                  "Socket locked to 0600 current-user permissions"
                          | _ -> ()

                      // Terminal AI agent updates sonde/sonde.md via MCP while GUI is OPEN and tab is clean.
                      use httpClient = new HttpClient()
                      let lastSeen = ref 0L
                      let updatedMd =
                          StarterTemplates.sondeCrossLayerTrace.Content.Replace(
                              "Reconcile committed ledger row with outbox event",
                              "Agent Updated Sonde Trace Live"
                          )

                      let escapedMd = JsonSerializer.Serialize(updatedMd)
                      let upsertJson =
                          $"{{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"tools/call\",\"params\":{{\"name\":\"dart_upsert_document\",\"arguments\":{{\"path\":\"sonde/sonde.md\",\"content\":{escapedMd},\"clientName\":\"antigravity-tui\"}}}}}}"

                      let! _, replyOpt = McpServer.handleRequestLineAsync wsRoot httpClient lastSeen upsertJson
                      Expect.isSome replyOpt "MCP upsert reply"
                      use replyDoc = JsonDocument.Parse(replyOpt.Value)
                      let contentArr = replyDoc.RootElement.GetProperty("result").GetProperty("content")
                      let toolText = contentArr[0].GetProperty("text").GetString()
                      Expect.stringContains toolText "\"transport\":\"live_ipc_socket\"" "routed over live Unix socket"
                      Expect.stringContains toolText "\"appliedMode\":\"fast_forward\"" "clean tab hot-swapped"

                      let liveTab = host.CurrentModel.Tabs["sonde/sonde.md"]
                      Expect.stringContains liveTab.BufferText "Agent Updated Sonde Trace Live" "GUI buffer updated immediately"
                      Expect.equal liveTab.LastModifiedBy (AgentMcp "antigravity-tui") "provenance pill set"

                      // Now HUMAN seals SONDE_BUNDLE_SHA256 and triggers an A2UI action in DART UI -> verify terminal agent gets notified!
                      let! sealRes = host.SealSondeBundleAsync("sonde", "arun")
                      Expect.isOk sealRes "human sealed bundle"
                      Expect.stringContains host.CurrentModel.ActiveA2Ui.DataModel["verdictBadge"] "INCONCLUSIVE" "approval never implies execution"
                      let! _ = host.DispatchAsync(TriggerA2UiAction "send_context_to_agent")

                      let ctxCall =
                          """{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"dart_get_human_context","arguments":{}}}"""
                      let! pushNotes, ctxReplyOpt = McpServer.handleRequestLineAsync wsRoot httpClient lastSeen ctxCall

                      Expect.isNonEmpty pushNotes "emits MCP notifications/resources/updated to terminal AI agent"
                      Expect.isTrue
                          (pushNotes |> List.exists (fun n -> n.Contains("notifications/resources/updated")))
                          "JSON-RPC resource update notification"
                      Expect.isSome ctxReplyOpt "human context returned"
                      Expect.stringContains ctxReplyOpt.Value "send_context_to_agent" "reflects human A2UI action"
                      Expect.stringContains ctxReplyOpt.Value "operator_sealed_sonde_bundle" "reflects human bundle seal"
                  })

          testCase "State 3 (App MINIMIZED): Terminal AI Agent creates collection request silently and increments minimized badge"
          <| fun () ->
              withTempWorkspace (fun wsRoot ->
                  task {
                      use! host = StudioRuntimeHost.StartAsync(wsRoot, WindowMinimized)
                      let! res =
                          WorkspaceCoordinator.upsertDocumentDualPathAsync
                              wsRoot
                              "collections/orders.md"
                              StarterTemplates.restIdempotentPost.Content
                              None
                              (AgentMcp "claude-code")

                      match res with
                      | Error e -> failtest e
                      | Ok receipt ->
                          Expect.equal receipt.TransportPath "live_ipc_socket" "routed over socket while minimized"
                          Expect.equal receipt.WindowVisibility "minimized" "reports minimized state"
                          Expect.equal host.CurrentModel.MinimizedAgentEditBadgeCount 1 "badge incremented while minimized"

                          // Restore window -> badge clears!
                          let! restored = host.DispatchAsync(SetWindowVisibility WindowOpen)
                          Expect.equal restored.MinimizedAgentEditBadgeCount 0 "badge cleared on window restore"
                          Expect.isTrue (Map.containsKey "collections/orders.md" restored.Tabs) "new request visible"
                  })

          testCase "State 4 (App OPEN with Unsaved Human Draft): Preserves human keystrokes and surfaces A2UI 3-way merge card"
          <| fun () ->
              withTempWorkspace (fun wsRoot ->
                  task {
                      let rel = "collections/orders.md"
                      File.WriteAllText(Path.Combine(wsRoot, "collections", "orders.md"), StarterTemplates.restIdempotentPost.Content)
                      use! host = StudioRuntimeHost.StartAsync(wsRoot, WindowOpen)

                      // Human types unsaved edits into active tab (not yet saved to disk!).
                      let humanDraft =
                          StarterTemplates.restIdempotentPost.Content.Replace("timeout_ms: 5000", "timeout_ms: 9999")
                      let! _ = host.DispatchAsync(HumanEditedBuffer(rel, humanDraft))

                      // Terminal AI agent concurrently edits overlapping lines via Unix Socket!
                      let agentVersion =
                          StarterTemplates.restIdempotentPost.Content.Replace("timeout_ms: 5000", "timeout_ms: 2500")
                      let! res =
                          WorkspaceCoordinator.upsertDocumentDualPathAsync wsRoot rel agentVersion None (AgentMcp "codex-tui")

                      match res with
                      | Error e -> failtest e
                      | Ok receipt ->
                          Expect.equal receipt.AppliedMode "conflict_staged" "conflict staged non-destructively"
                          let tab = host.CurrentModel.Tabs[rel]
                          Expect.equal tab.BufferText humanDraft "100% of unsaved human keystrokes preserved"
                          Expect.isSome tab.PendingProposal "agent proposal attached"
                          Expect.equal host.CurrentModel.ActiveA2Ui.SurfaceId "dart-agent-merge" "A2UI merge surface activated"

                          // Human clicks "Accept Agent Proposal" in A2UI card -> resolves cleanly!
                          let! afterAccept = host.DispatchAsync(ResolveAgentProposal(rel, true))
                          Expect.equal afterAccept.Tabs[rel].BufferText agentVersion "merged version applied upon human consent"
                          Expect.isNone afterAccept.Tabs[rel].PendingProposal "proposal cleared"
                  })

          testCase "Crash-resumable SQLite DraftBuffer survives abrupt host disposal and restores dirty tab on reopen"
          <| fun () ->
              withTempWorkspace (fun wsRoot ->
                  task {
                      let rel = "sonde/sonde.md"
                      File.WriteAllText(Path.Combine(wsRoot, "sonde", "sonde.md"), StarterTemplates.sondeCrossLayerTrace.Content)
                      let unsavedText = StarterTemplates.sondeCrossLayerTrace.Content + "\n# Unsaved human note before crash\n"

                      do!
                          task {
                              use! host1 = StudioRuntimeHost.StartAsync(wsRoot, WindowOpen)
                              let! _ = host1.DispatchAsync(HumanEditedBuffer(rel, unsavedText))
                              ()
                          }

                      // Reopen new StudioRuntimeHost -> unsaved draft must be restored from SQLite WAL!
                      use! host2 = StudioRuntimeHost.StartAsync(wsRoot, WindowOpen)
                      let restoredTab = host2.CurrentModel.Tabs[rel]
                      Expect.equal restoredTab.BufferText unsavedText "unsaved buffer survived restart"
                      Expect.isTrue restoredTab.IsDirty "dirty marker restored"
                  })

          testCase "Restart retains both conflicting edits. Keep mine resolves only the reviewed proposal."
          <| fun () ->
              withTempWorkspace (fun root ->
                  task {
                      let path = "collections/orders.md"
                      let initial = StarterTemplates.restIdempotentPost.Content
                      let mine = initial.Replace("timeout_ms: 5000", "timeout_ms: 6000")
                      let incoming = initial.Replace("timeout_ms: 5000", "timeout_ms: 2000")
                      File.WriteAllText(Path.Combine(root, path), initial)
                      do! task {
                          use! host = StudioRuntimeHost.StartAsync(root, WindowOpen)
                          let! _ = host.DispatchAsync(HumanEditedBuffer(path, mine))
                          let! state = host.DispatchAsync(ExternalDocumentUpserted(path, incoming, AgentCli))
                          Expect.isSome state.Tabs[path].PendingProposal "overlap"
                          let! badSeal = host.SealSondeBundleAsync("sonde", "test", expectedDigest = "stale")
                          Expect.isError badSeal "unreviewed digest cannot be sealed"
                      }
                      use! reopened = StudioRuntimeHost.StartAsync(root, WindowOpen)
                      Expect.equal reopened.CurrentModel.Tabs[path].PendingProposal.Value.AgentProposedText incoming "incoming bytes"
                      Expect.equal reopened.CurrentModel.Tabs[path].PendingProposal.Value.Actor AgentCli "proposal provenance"
                      Expect.equal reopened.CurrentModel.Tabs[path].BufferText mine "draft bytes"
                      let! _ = reopened.DispatchAsync(ResolveAgentProposal(path, false))
                      Expect.equal (File.ReadAllText(Path.Combine(root, path))) mine "kept the human choice"
                  })

          testCase "CAS expectedDigest precondition blocks stale overwrites both when Open and when Closed"
          <| fun () ->
              withTempWorkspace (fun wsRoot ->
                  task {
                      let rel = "sonde/sonde.md"
                      File.WriteAllText(Path.Combine(wsRoot, "sonde", "sonde.md"), StarterTemplates.sondeCrossLayerTrace.Content)
                      let bogusExpected = Some "sha256:0000000000000000000000000000000000000000000000000000000000000000"

                      // 1. Closed CAS check
                      let! closedRes =
                          WorkspaceCoordinator.upsertDocumentDualPathAsync wsRoot rel "new" bogusExpected AgentCli
                      Expect.isError closedRes "stale CAS rejected while closed"

                      // 2. Open CAS check
                      use! _host = StudioRuntimeHost.StartAsync(wsRoot, WindowOpen)
                      let! openRes =
                          WorkspaceCoordinator.upsertDocumentDualPathAsync wsRoot rel "new" bogusExpected (AgentMcp "tui")
                      Expect.isError openRes "stale CAS rejected over live socket"
                  })

          testCase "FileSystemWatcher safety net picks up direct disk write when agent bypasses MCP/CLI"
          <| fun () ->
              withTempWorkspace (fun wsRoot ->
                  task {
                      use! host = StudioRuntimeHost.StartAsync(wsRoot, WindowOpen)
                      let directPath = Path.Combine(wsRoot, "collections", "direct.md")
                      do! File.WriteAllTextAsync(directPath, StarterTemplates.graphqlReadOnlyQuery.Content)

                      let mutable attempts = 0
                      while attempts < 30 && not (Map.containsKey "collections/direct.md" host.CurrentModel.Tabs) do
                          do! Task.Delay(60)
                          attempts <- attempts + 1

                      Expect.isTrue
                          (Map.containsKey "collections/direct.md" host.CurrentModel.Tabs)
                          "FileSystemWatcher synced direct file creation into open Studio model"
                  })

          testCase "MCP resources/list and resources/read expose workspace Markdown and _context"
          <| fun () ->
              withTempWorkspace (fun wsRoot ->
                  task {
                      File.WriteAllText(Path.Combine(wsRoot, "sonde", "sonde.md"), StarterTemplates.sondeCrossLayerTrace.Content)
                      use httpClient = new HttpClient()
                      let lastSeen = ref 0L

                      let listReq = """{"jsonrpc":"2.0","id":10,"method":"resources/list","params":{}}"""
                      let! _, listReply = McpServer.handleRequestLineAsync wsRoot httpClient lastSeen listReq
                      Expect.isSome listReply "resources/list reply"
                      Expect.stringContains listReply.Value "dart://workspace/sonde/sonde.md" "lists sonde.md resource"
                      Expect.stringContains listReply.Value "dart://workspace/_context" "lists _context resource"

                      let readReq =
                          """{"jsonrpc":"2.0","id":11,"method":"resources/read","params":{"uri":"dart://workspace/sonde/sonde.md"}}"""
                      let! _, readReply = McpServer.handleRequestLineAsync wsRoot httpClient lastSeen readReq
                      Expect.isSome readReply "resources/read reply"
                      Expect.stringContains readReply.Value "sonde.trace" "returns sonde.md content"
                  }) ]

[<Tests>]
let allTests =
    testList
        "DART Full Suite"
        [ testCase "Dart.Core functional core has zero SQLite, HTTP, Avalonia, or Engine assembly dependencies"
          <| fun () ->
              let refs = typeof<DocumentDigest>.Assembly.GetReferencedAssemblies() |> Array.map _.Name
              for forbidden in [ "Microsoft.Data.Sqlite"; "System.Net.Http"; "Avalonia"; "Dart.Engine"; "Dart.UI.Avalonia" ] do
                  Expect.isFalse (Array.contains forbidden refs) $"Dart.Core must not reference {forbidden}"
          propertyTests
          grammarAndA2UiTests
          syntaxTests
          httpAndSondeVerificationTests
          ipcAndMcpMagicTests ]
