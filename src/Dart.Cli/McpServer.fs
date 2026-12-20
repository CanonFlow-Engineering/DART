namespace Dart.Cli

open System
open System.IO
open System.Net.Http
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Dart.Core
open Dart.Engine

/// Bidirectional stdio JSON-RPC 2.0 Model Context Protocol (MCP) server connecting Terminal-TUI AI Agents
/// to DART across Open, Minimized, and Closed desktop states.
[<RequireQualifiedAccess>]
module McpServer =
    let private writeIdProperty (writer: Utf8JsonWriter) (idOpt: JsonElement option) =
        match idOpt with
        | None -> writer.WriteNull("id")
        | Some elem ->
            writer.WritePropertyName("id")
            elem.WriteTo(writer)

    let private buildResultEnvelope (idOpt: JsonElement option) (writeBody: Utf8JsonWriter -> unit) : string =
        use ms = new MemoryStream()
        use writer = new Utf8JsonWriter(ms)
        writer.WriteStartObject()
        writer.WriteString("jsonrpc", "2.0")
        writeIdProperty writer idOpt
        writer.WritePropertyName("result")
        writeBody writer
        writer.WriteEndObject()
        writer.Flush()
        Encoding.UTF8.GetString(ms.ToArray())

    let private buildErrorEnvelope (idOpt: JsonElement option) (code: int) (rawMessage: string) : string =
        let cleanMsg = SondeBridge.scrubText [] rawMessage
        use ms = new MemoryStream()
        use writer = new Utf8JsonWriter(ms)
        writer.WriteStartObject()
        writer.WriteString("jsonrpc", "2.0")
        writeIdProperty writer idOpt
        writer.WriteStartObject("error")
        writer.WriteNumber("code", code)
        writer.WriteString("message", cleanMsg)
        writer.WriteEndObject()
        writer.WriteEndObject()
        writer.Flush()
        Encoding.UTF8.GetString(ms.ToArray())

    let private buildToolResult (idOpt: JsonElement option) (isError: bool) (jsonText: string) : string =
        buildResultEnvelope idOpt (fun writer ->
            writer.WriteStartObject()
            writer.WriteBoolean("isError", isError)
            writer.WriteStartArray("content")
            writer.WriteStartObject()
            writer.WriteString("type", "text")
            writer.WriteString("text", jsonText)
            writer.WriteEndObject()
            writer.WriteEndArray()
            writer.WriteEndObject())

    let buildResourceUpdatedNotification (relativePath: string) : string =
        use ms = new MemoryStream()
        use writer = new Utf8JsonWriter(ms)
        writer.WriteStartObject()
        writer.WriteString("jsonrpc", "2.0")
        writer.WriteString("method", "notifications/resources/updated")
        writer.WriteStartObject("params")
        writer.WriteString("uri", $"dart://workspace/{relativePath.TrimStart('/')}")
        writer.WriteEndObject()
        writer.WriteEndObject()
        writer.Flush()
        Encoding.UTF8.GetString(ms.ToArray())

    let private writeToolSchema
        (writer: Utf8JsonWriter)
        (name: string)
        (description: string)
        (requiredProps: string list)
        (props: (string * string * string) list)
        =
        writer.WriteStartObject()
        writer.WriteString("name", name)
        writer.WriteString("description", description)
        writer.WriteStartObject("inputSchema")
        writer.WriteString("type", "object")
        writer.WriteStartObject("properties")
        for (pName, pType, pDesc) in props do
            writer.WriteStartObject(pName)
            writer.WriteString("type", pType)
            writer.WriteString("description", pDesc)
            writer.WriteEndObject()
        writer.WriteEndObject()
        writer.WriteStartArray("required")
        for req in requiredProps do
            writer.WriteStringValue(req)
        writer.WriteEndArray()
        writer.WriteEndObject()
        writer.WriteEndObject()

    let private tryGetStringArg (argsOpt: JsonElement option) (propName: string) : string option =
        match argsOpt with
        | None -> None
        | Some el when el.ValueKind = JsonValueKind.Object ->
            let mutable p = Unchecked.defaultof<JsonElement>
            if el.TryGetProperty(propName, &p) && p.ValueKind = JsonValueKind.String then
                p.GetString() |> Option.ofObj
            else
                None
        | _ -> None

    let private parseVarsMap (argsOpt: JsonElement option) : Map<string, string> =
        match argsOpt with
        | None -> Map.empty
        | Some el when el.ValueKind = JsonValueKind.Object ->
            let mutable p = Unchecked.defaultof<JsonElement>
            if el.TryGetProperty("vars", &p) && p.ValueKind = JsonValueKind.Object then
                p.EnumerateObject()
                |> Seq.map (fun prop ->
                    let v =
                        match prop.Value.ValueKind with
                        | JsonValueKind.String -> prop.Value.GetString() |> Option.ofObj |> Option.defaultValue ""
                        | _ -> prop.Value.GetRawText()
                    prop.Name, v)
                |> Map.ofSeq
            else
                Map.empty
        | _ -> Map.empty

    let private checkWorkspaceJson (workspaceRoot: string) : bool * string =
        let docs = WorkspaceCoordinator.listMarkdownDocuments workspaceRoot
        use ms = new MemoryStream()
        use w = new Utf8JsonWriter(ms)
        w.WriteStartObject()
        let mutable verdicts = []
        w.WriteStartArray("documents")

        for (rel, digest) in docs do
            let full = Path.Combine(workspaceRoot, rel.Replace('/', Path.DirectorySeparatorChar))
            let raw = File.ReadAllText(full)
            w.WriteStartObject()
            w.WriteString("path", rel)
            w.WriteString("digest", DocumentDigest.value digest)

            match MarkdownFormat.parseDocument rel raw with
            | Error diags ->
                verdicts <- Fail :: verdicts
                w.WriteString("verdict", "FAIL")
                w.WriteStartArray("diagnostics")
                for d in diags do
                    w.WriteStringValue($"{d.RelativePath}:{d.Line}: {d.Message}")
                w.WriteEndArray()
            | Ok doc when doc.Kind = SondeTrace ->
                let sondeCheck = SondeBridge.checkSondeV3Markdown rel raw
                verdicts <- sondeCheck.Verdict :: verdicts
                w.WriteString("verdict", AssayVerdict.label sondeCheck.Verdict)
                w.WriteStartArray("diagnostics")
                for d in sondeCheck.Diagnostics do
                    w.WriteStringValue(d.Message)
                w.WriteEndArray()
            | Ok _ ->
                verdicts <- Pass :: verdicts
                w.WriteString("verdict", "PASS")
                w.WriteStartArray("diagnostics")
                w.WriteEndArray()

            w.WriteEndObject()

        w.WriteEndArray()
        let agg = AssayVerdict.combineMany (List.rev verdicts)
        w.WriteString("aggregateVerdict", AssayVerdict.label agg)
        w.WriteNumber("exitCode", AssayVerdict.exitCode agg)
        w.WriteEndObject()
        w.Flush()
        agg <> Pass, Encoding.UTF8.GetString(ms.ToArray())

    /// Handles a single JSON-RPC 2.0 request line and returns `(notificationsToEmitBeforeReply, optionalReplyLine)`.
    let handleRequestLineAsync
        (workspaceRoot: string)
        (httpClient: HttpClient)
        (lastSeenEventIdRef: int64 ref)
        (jsonLine: string)
        : Task<string list * string option> =
        task {
            let fullRoot = Path.GetFullPath(workspaceRoot)
            let! journal = JournalStore.InitializeAsync(fullRoot)
            let! recentEvents = journal.ListRecentAgentFeedbackAsync(10)

            let unseenNotifications =
                recentEvents
                |> List.filter (fun e -> e.EventId > lastSeenEventIdRef.Value)
                |> List.sortBy _.EventId

            match unseenNotifications |> List.tryLast with
            | Some latest -> lastSeenEventIdRef.Value <- latest.EventId
            | None -> ()

            let pushLines =
                unseenNotifications
                |> List.map (fun ev -> buildResourceUpdatedNotification ev.RelativePath)
                |> List.distinct

            try
                use doc = JsonDocument.Parse(jsonLine)
                let root = doc.RootElement

                let idOpt =
                    let mutable idProp = Unchecked.defaultof<JsonElement>
                    if root.TryGetProperty("id", &idProp) then Some(idProp.Clone()) else None

                let methodName =
                    let mutable mProp = Unchecked.defaultof<JsonElement>
                    if root.TryGetProperty("method", &mProp) && mProp.ValueKind = JsonValueKind.String then
                        mProp.GetString() |> Option.ofObj |> Option.defaultValue ""
                    else
                        ""

                let paramsOpt =
                    let mutable pProp = Unchecked.defaultof<JsonElement>
                    if root.TryGetProperty("params", &pProp) then Some(pProp.Clone()) else None

                match methodName with
                | "notifications/initialized" ->
                    return pushLines, None

                | "ping" ->
                    let reply = buildResultEnvelope idOpt (fun w -> w.WriteStartObject(); w.WriteEndObject())
                    return pushLines, Some reply

                | "initialize" ->
                    let reply =
                        buildResultEnvelope idOpt (fun w ->
                            w.WriteStartObject()
                            w.WriteString("protocolVersion", "2024-11-05")
                            w.WriteStartObject("capabilities")
                            w.WriteStartObject("tools")
                            w.WriteBoolean("listChanged", false)
                            w.WriteEndObject()
                            w.WriteStartObject("resources")
                            w.WriteBoolean("subscribe", true)
                            w.WriteBoolean("listChanged", true)
                            w.WriteEndObject()
                            w.WriteEndObject()
                            w.WriteStartObject("serverInfo")
                            w.WriteString("name", "dart-sonde-a2ui-mcp")
                            w.WriteString("version", "0.1.0")
                            w.WriteEndObject()
                            w.WriteEndObject())

                    return pushLines, Some reply

                | "resources/list" ->
                    let docs = WorkspaceCoordinator.listMarkdownDocuments fullRoot
                    let reply =
                        buildResultEnvelope idOpt (fun w ->
                            w.WriteStartObject()
                            w.WriteStartArray("resources")

                            w.WriteStartObject()
                            w.WriteString("uri", "dart://workspace/_context")
                            w.WriteString("name", "Live Human & A2UI Studio Context")
                            w.WriteString("mimeType", "application/json")
                            w.WriteEndObject()

                            for (rel, _) in docs do
                                w.WriteStartObject()
                                w.WriteString("uri", $"dart://workspace/{rel}")
                                w.WriteString("name", rel)
                                w.WriteString("mimeType", "text/markdown")
                                w.WriteEndObject()

                            w.WriteEndArray()
                            w.WriteEndObject())

                    return pushLines, Some reply

                | "resources/read" ->
                    let uri = tryGetStringArg paramsOpt "uri" |> Option.defaultValue ""
                    if uri = "dart://workspace/_context" then
                        let! ctx = WorkspaceCoordinator.getWorkspaceContextDualPathAsync fullRoot
                        let ctxJson = IpcTransport.serializeResponse ctx
                        let reply =
                            buildResultEnvelope idOpt (fun w ->
                                w.WriteStartObject()
                                w.WriteStartArray("contents")
                                w.WriteStartObject()
                                w.WriteString("uri", uri)
                                w.WriteString("mimeType", "application/json")
                                w.WriteString("text", ctxJson)
                                w.WriteEndObject()
                                w.WriteEndArray()
                                w.WriteEndObject())

                        return pushLines, Some reply
                    elif uri.StartsWith("dart://workspace/", StringComparison.Ordinal) then
                        let rel = uri.Substring("dart://workspace/".Length)
                        let fullPath = Path.GetFullPath(Path.Combine(fullRoot, rel))
                        if not (fullPath.StartsWith(fullRoot, StringComparison.Ordinal)) || not (File.Exists fullPath) then
                            return pushLines, Some(buildErrorEnvelope idOpt -32602 $"Workspace resource '{rel}' not found.")
                        else
                            let! content = File.ReadAllTextAsync(fullPath)
                            let reply =
                                buildResultEnvelope idOpt (fun w ->
                                    w.WriteStartObject()
                                    w.WriteStartArray("contents")
                                    w.WriteStartObject()
                                    w.WriteString("uri", uri)
                                    w.WriteString("mimeType", "text/markdown")
                                    w.WriteString("text", content)
                                    w.WriteEndObject()
                                    w.WriteEndArray()
                                    w.WriteEndObject())

                            return pushLines, Some reply
                    else
                        return pushLines, Some(buildErrorEnvelope idOpt -32602 $"Unsupported resource URI '{uri}'.")

                | "tools/list" ->
                    let reply =
                        buildResultEnvelope idOpt (fun w ->
                            w.WriteStartObject()
                            w.WriteStartArray("tools")

                            writeToolSchema
                                w
                                "dart_list_workspace"
                                "List collections, requests, sonde.md files, SHA-256 digests, and desktop window state (open, minimized, closed)."
                                []
                                []

                            writeToolSchema
                                w
                                "dart_upsert_document"
                                "Create or update a collections/*.md request/transaction or sonde/sonde.md trace across open, minimized, or closed app states."
                                [ "path"; "content" ]
                                [ "path", "string", "Workspace-relative path (e.g. collections/orders.md or sonde/sonde.md)."
                                  "content", "string", "Full UTF-8 Markdown content."
                                  "expectedDigest", "string", "Optional sha256:<64-hex> compare-and-swap precondition."
                                  "clientName", "string", "Optional terminal TUI agent identifier." ]

                            writeToolSchema
                                w
                                "dart_apply_template"
                                "Instantiate a starter request/transaction or sonde.md template into the workspace."
                                [ "templateId" ]
                                [ "templateId", "string", "Template ID: rest-idempotent-post | sonde-cross-layer-trace | graphql-query-check."
                                  "path", "string", "Optional target relative path." ]

                            writeToolSchema
                                w
                                "dart_check_workspace"
                                "Run static dart/v1 and sonde/v3 grammar and read-only boundary checks."
                                []
                                []

                            writeToolSchema
                                w
                                "dart_get_human_context"
                                "Read bidirectional UI-to-Agent state: active document, human edits, sealed SONDE_BUNDLE_SHA256 digests, and clicked A2UI actions."
                                []
                                []

                            writeToolSchema
                                w
                                "dart_verify_sonde"
                                "Execute isolated read-only SQLite verification on an operator-sealed sonde/ bundle and emit A2UI v1.0 surface JSON."
                                []
                                [ "bundleDir", "string", "Relative Sonde bundle directory (defaults to 'sonde')." ]

                            writeToolSchema
                                w
                                "dart_run_transaction"
                                "Execute a collections/*.md API request/transaction with redacted receipts and A2UI v1.0 output."
                                [ "path" ]
                                [ "path", "string", "Workspace-relative dart/v1 Markdown path under collections/." ]

                            w.WriteEndArray()
                            w.WriteEndObject())

                    return pushLines, Some reply

                | "tools/call" ->
                    let toolName = tryGetStringArg paramsOpt "name" |> Option.defaultValue ""
                    let argsOpt =
                        match paramsOpt with
                        | Some p ->
                            let mutable a = Unchecked.defaultof<JsonElement>
                            if p.TryGetProperty("arguments", &a) then Some a else None
                        | None -> None

                    match toolName with
                    | "dart_list_workspace" ->
                        let docs = WorkspaceCoordinator.listMarkdownDocuments fullRoot
                        let! ctx = WorkspaceCoordinator.getWorkspaceContextDualPathAsync fullRoot
                        use ms = new MemoryStream()
                        use w = new Utf8JsonWriter(ms)
                        w.WriteStartObject()
                        w.WriteString("windowState", ctx.WindowState)
                        w.WriteString("activeDocument", ctx.ActiveDocument)
                        w.WriteStartArray("documents")
                        for (rel, d) in docs do
                            w.WriteStartObject()
                            w.WriteString("path", rel)
                            w.WriteString("digest", DocumentDigest.value d)
                            w.WriteEndObject()
                        w.WriteEndArray()
                        w.WriteEndObject()
                        w.Flush()
                        return pushLines, Some(buildToolResult idOpt false (Encoding.UTF8.GetString(ms.ToArray())))

                    | "dart_upsert_document" ->
                        let relPath = tryGetStringArg argsOpt "path" |> Option.defaultValue ""
                        let content = tryGetStringArg argsOpt "content" |> Option.defaultValue ""
                        let expectedOpt = tryGetStringArg argsOpt "expectedDigest"
                        let clientName = tryGetStringArg argsOpt "clientName" |> Option.defaultValue "terminal-tui"

                        if String.IsNullOrWhiteSpace relPath then
                            return pushLines, Some(buildToolResult idOpt true "{\"error\":\"path is required\"}")
                        else
                            let! res =
                                WorkspaceCoordinator.upsertDocumentDualPathAsync
                                    fullRoot
                                    relPath
                                    content
                                    expectedOpt
                                    (AgentMcp clientName)

                            match res with
                            | Error err ->
                                let clean = SondeBridge.scrubText [] err
                                return pushLines, Some(buildToolResult idOpt true $"{{\"error\":\"{clean}\"}}")
                            | Ok receipt ->
                                use ms = new MemoryStream()
                                use w = new Utf8JsonWriter(ms)
                                w.WriteStartObject()
                                w.WriteString("transport", receipt.TransportPath)
                                w.WriteString("appliedMode", receipt.AppliedMode)
                                w.WriteString("path", receipt.RelativePath)
                                w.WriteString("digest", DocumentDigest.value receipt.Digest)
                                w.WriteString("windowVisibility", receipt.WindowVisibility)
                                w.WriteEndObject()
                                w.Flush()
                                return pushLines, Some(buildToolResult idOpt false (Encoding.UTF8.GetString(ms.ToArray())))

                    | "dart_apply_template" ->
                        let tplId = tryGetStringArg argsOpt "templateId" |> Option.defaultValue ""
                        match StarterTemplates.tryFind tplId with
                        | None ->
                            return pushLines, Some(buildToolResult idOpt true $"{{\"error\":\"Unknown templateId '{tplId}'\"}}")
                        | Some tpl ->
                            let outPath = tryGetStringArg argsOpt "path" |> Option.defaultValue tpl.SuggestedRelativePath
                            let! res =
                                WorkspaceCoordinator.upsertDocumentDualPathAsync
                                    fullRoot
                                    outPath
                                    tpl.Content
                                    None
                                    (AgentMcp "terminal-tui")

                            match res with
                            | Error err ->
                                return pushLines, Some(buildToolResult idOpt true $"{{\"error\":\"{SondeBridge.scrubText [] err}\"}}")
                            | Ok receipt ->
                                return
                                    pushLines,
                                    Some(
                                        buildToolResult
                                            idOpt
                                            false
                                            $"{{\"path\":\"{receipt.RelativePath}\",\"digest\":\"{DocumentDigest.value receipt.Digest}\",\"appliedMode\":\"{receipt.AppliedMode}\"}}"
                                    )

                    | "dart_check_workspace" ->
                        let isErr, jsonPayload = checkWorkspaceJson fullRoot
                        return pushLines, Some(buildToolResult idOpt isErr jsonPayload)

                    | "dart_get_human_context" ->
                        let! ctx = WorkspaceCoordinator.getWorkspaceContextDualPathAsync fullRoot
                        let! events = journal.ListRecentAgentFeedbackAsync(5)
                        use ms = new MemoryStream()
                        use w = new Utf8JsonWriter(ms)
                        w.WriteStartObject()
                        w.WriteString("windowState", ctx.WindowState)
                        w.WriteString("activeDocument", ctx.ActiveDocument)
                        w.WriteString("activeDigest", ctx.Digest)
                        w.WriteString("lastA2UiAction", ctx.LastA2UiAction)
                        w.WriteNumber("minimizedBadges", ctx.MinimizedBadges)
                        w.WriteString("sealedBundlesJson", ctx.SealedBundlesJson)
                        w.WriteStartArray("recentHumanFeedbackEvents")
                        for ev in events do
                            w.WriteStartObject()
                            w.WriteNumber("eventId", ev.EventId)
                            w.WriteString("kind", ev.EventKind)
                            w.WriteString("path", ev.RelativePath)
                            w.WriteString("createdAtUtc", ev.CreatedAtUtc)
                            w.WriteEndObject()
                        w.WriteEndArray()
                        w.WriteEndObject()
                        w.Flush()
                        return pushLines, Some(buildToolResult idOpt false (Encoding.UTF8.GetString(ms.ToArray())))

                    | "dart_verify_sonde" ->
                        let bundleDir = tryGetStringArg argsOpt "bundleDir" |> Option.defaultValue "sonde"
                        let vars = parseVarsMap argsOpt
                        let! seals = journal.LoadAllBundleSealsAsync()
                        let normBundle = bundleDir.Replace('\\', '/').Trim('/')
                        let sealOpt = Map.tryFind normBundle seals
                        let! report = SondeBridge.verifySealedSqliteBundleAsync fullRoot normBundle sealOpt vars
                        let surface =
                            A2UiSurface.buildSondeCockpitSurface
                                $"Sonde Verification · {normBundle}"
                                report.Verdict
                                report.BundleDigest
                                report.IsOperatorSealed
                                report.LineageSummary
                                report.DriftSummary

                        use ms = new MemoryStream()
                        use w = new Utf8JsonWriter(ms)
                        w.WriteStartObject()
                        w.WriteString("bundleDir", report.BundleDir)
                        w.WriteString("bundleDigest", DocumentDigest.value report.BundleDigest)
                        w.WriteBoolean("isOperatorSealed", report.IsOperatorSealed)
                        w.WriteString("verdict", AssayVerdict.label report.Verdict)
                        w.WriteNumber("exitCode", AssayVerdict.exitCode report.Verdict)
                        w.WriteString("lineageSummary", report.LineageSummary)
                        w.WriteString("driftSummary", report.DriftSummary)
                        w.WriteString("a2uiJson", A2UiSurface.toJson surface)
                        w.WriteEndObject()
                        w.Flush()
                        let isErr = report.Verdict <> Pass
                        return pushLines, Some(buildToolResult idOpt isErr (Encoding.UTF8.GetString(ms.ToArray())))

                    | "dart_run_transaction" ->
                        let relPath = tryGetStringArg argsOpt "path" |> Option.defaultValue ""
                        let vars = parseVarsMap argsOpt
                        let fullPath = Path.Combine(fullRoot, relPath.Replace('/', Path.DirectorySeparatorChar))
                        if not (File.Exists fullPath) then
                            return pushLines, Some(buildToolResult idOpt true $"{{\"error\":\"Document '{relPath}' not found.\"}}")
                        else
                            let! rawMd = File.ReadAllTextAsync(fullPath)
                            match MarkdownFormat.parseDocument relPath rawMd with
                            | Error diags ->
                                let msg = diags |> List.map _.Message |> String.concat "; "
                                return pushLines, Some(buildToolResult idOpt true $"{{\"error\":\"{SondeBridge.scrubText [] msg}\"}}")
                            | Ok parsed ->
                                let! execRes = HttpTransactionRunner.executeAsync httpClient LocalSandbox vars parsed CancellationToken.None
                                match execRes with
                                | Error diags ->
                                    let msg = diags |> List.map _.Message |> String.concat "; "
                                    return pushLines, Some(buildToolResult idOpt true $"{{\"error\":\"{SondeBridge.scrubText [] msg}\"}}")
                                | Ok receipt ->
                                    let surface = A2UiSurface.buildTransactionReceiptSurface receipt
                                    use ms = new MemoryStream()
                                    use w = new Utf8JsonWriter(ms)
                                    w.WriteStartObject()
                                    w.WriteString("verdict", AssayVerdict.label receipt.Verdict)
                                    w.WriteNumber("exitCode", AssayVerdict.exitCode receipt.Verdict)
                                    w.WriteString("documentDigest", DocumentDigest.value receipt.DocumentDigest)
                                    w.WriteString("a2uiJson", A2UiSurface.toJson surface)
                                    w.WriteEndObject()
                                    w.Flush()
                                    return pushLines, Some(buildToolResult idOpt (receipt.Verdict <> Pass) (Encoding.UTF8.GetString(ms.ToArray())))

                    | unknownTool ->
                        return pushLines, Some(buildErrorEnvelope idOpt -32601 $"Unknown MCP tool '{unknownTool}'.")

                | otherMethod ->
                    if idOpt.IsNone then
                        return pushLines, None
                    else
                        return pushLines, Some(buildErrorEnvelope idOpt -32601 $"Unsupported JSON-RPC method '{otherMethod}'.")
            with ex ->
                return pushLines, Some(buildErrorEnvelope None -32700 ex.Message)
        }

    let runStdioLoopAsync (workspaceRoot: string) (ct: CancellationToken) : Task<int> =
        task {
            use httpClient = new HttpClient()
            let lastSeenRef = ref 0L
            use reader = new StreamReader(Console.OpenStandardInput(), Encoding.UTF8)
            use writer = new StreamWriter(Console.OpenStandardOutput(), UTF8Encoding(false))
            writer.AutoFlush <- true

            let mutable eof = false
            while not eof && not ct.IsCancellationRequested do
                let! line = reader.ReadLineAsync(ct)
                if isNull line then
                    eof <- true
                elif not (String.IsNullOrWhiteSpace line) then
                    let! notifications, replyOpt = handleRequestLineAsync workspaceRoot httpClient lastSeenRef line
                    for note in notifications do
                        do! writer.WriteLineAsync(note)
                    match replyOpt with
                    | Some reply -> do! writer.WriteLineAsync(reply)
                    | None -> ()

            return 0
        }
