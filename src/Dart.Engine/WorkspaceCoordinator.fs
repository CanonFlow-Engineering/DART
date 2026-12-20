namespace Dart.Engine

open System
open System.IO
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Dart.Core

[<RequireQualifiedAccess>]
module AtomicFile =
    /// Writes UTF-8 bytes to a sibling temporary file, flushes to OS buffers, and atomically renames over targetPath.
    let writeCheckedAsync overwrite (targetPath: string) (content: string) : Task<DocumentDigest> =
        task {
            let parentDir = Path.GetDirectoryName(targetPath) |> Option.ofObj |> Option.defaultValue "."
            Directory.CreateDirectory(parentDir) |> ignore
            let tempPath = Path.Combine(parentDir, $".{Path.GetFileName(targetPath)}.{Guid.NewGuid():N}.tmp")
            let bytes = UTF8Encoding(false).GetBytes(content)

            do!
                task {
                    use fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, useAsync = true)
                    do! fs.WriteAsync(bytes.AsMemory(0, bytes.Length))
                    fs.Flush(flushToDisk = true)
                }

            try File.Move(tempPath, targetPath, overwrite = overwrite)
            finally
                if File.Exists tempPath then File.Delete tempPath
            return DocumentDigest.computeUtf8 content
        }

    let writeUtf8AtomicAsync targetPath content = writeCheckedAsync true targetPath content

/// One owner spans an open window's lifetime or one closed-editor transaction.
/// A socket timeout by itself is never proof that the workspace is closed.
[<RequireQualifiedAccess>]
module private WorkspaceOwnership =
    let tryAcquire root =
        let dir = Directory.CreateDirectory(Path.Combine(root, ".dart", "state"))
        try Some(new FileStream(Path.Combine(dir.FullName, "writer.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        with :? IOException -> None

    let allowed root (path: string) (source: string) =
        let parts = path.Split('/')
        let mutable current = root
        let physical =
            parts |> Array.forall (fun part ->
                current <- Path.Combine(current, part)
                part <> "" && not (part.StartsWith(".", StringComparison.Ordinal)) &&
                isNull (FileInfo(current).LinkTarget) && isNull (DirectoryInfo(current).LinkTarget))
        physical && parts.Length > 1 && (parts[0] = "collections" || parts[0] = "sonde") &&
        path.EndsWith(".md", StringComparison.OrdinalIgnoreCase) &&
        (match MarkdownFormat.parseDocument "collections/check.md" source with
         | Ok doc -> (doc.Kind = SondeTrace) = (parts[0] = "sonde")
         | Error _ -> true)

type WorkspaceMutationReceipt =
    { TransportPath: string
      AppliedMode: string
      RelativePath: string
      Digest: DocumentDigest
      WindowVisibility: string
      A2UiSurfaceJson: string }

/// Live host running inside an Open or Minimized DART desktop instance.
/// Serializes human edits, Named Pipe / Unix Socket agent calls, and `sha256`-deduped `FileSystemWatcher` events.
type StudioRuntimeHost private
    (
        workspaceRoot: string,
        journal: JournalStore,
        endpoint: IpcEndpoint,
        initialModel: StudioModel,
        ownership: FileStream
    ) as this =

    let gate = new SemaphoreSlim(1, 1)
    let mutable currentModel = initialModel
    let modelChangedEvent = Event<StudioModel>()
    let agentResourceUpdatedEvent = Event<string * string>()

    let serializeSeals (seals: Map<string, SealedBundleApproval>) =
        use ms = new MemoryStream()
        use w = new Utf8JsonWriter(ms)
        w.WriteStartObject()
        for KeyValue(k, v) in seals do
            w.WriteString(k, DocumentDigest.value v.BundleDigest)
        w.WriteEndObject()
        w.Flush()
        Encoding.UTF8.GetString(ms.ToArray())

    let visToString =
        function
        | WindowOpen -> "open"
        | WindowMinimized -> "minimized"
        | WindowClosed -> "closed"

    // Reuse the journal's typed draft store. Reserved keys cannot name workspace documents.
    let proposalKey path = ".pending/" + path

    let executeEffectsAsync (beforeModel: StudioModel) (effects: StudioEffect list) : Task<unit> =
        task {
            for eff in effects do
                match eff with
                | PersistDocumentToDisk(relPath, content, actor) ->
                    let fullPath = Path.Combine(workspaceRoot, relPath.Replace('/', Path.DirectorySeparatorChar))
                    let prevDigest =
                        beforeModel.Tabs
                        |> Map.tryFind relPath
                        |> Option.map _.SavedDigest
                        |> Option.defaultValue (DocumentDigest.computeUtf8 "")

                    let disk = if File.Exists fullPath then Some(File.ReadAllText fullPath) else None
                    let expected = beforeModel.Tabs |> Map.tryFind relPath |> Option.map _.SavedText
                    let incoming = beforeModel.Tabs |> Map.tryFind relPath |> Option.bind _.PendingProposal
                    let isIncoming = incoming |> Option.exists (fun proposal -> disk = Some proposal.AgentProposedText)
                    if actor = FilesystemWatcher && disk <> Some content then
                        invalidOp "A newer disk edit superseded this update."
                    if disk <> expected && not isIncoming && actor <> FilesystemWatcher then
                        invalidOp "The saved file changed. Review the other edit before writing."
                    let! newDigest =
                        if actor = FilesystemWatcher then Task.FromResult(DocumentDigest.computeUtf8 content)
                        else AtomicFile.writeCheckedAsync disk.IsSome fullPath content
                    if incoming.IsSome then do! journal.DeleteDraftAsync(proposalKey relPath)
                    do! journal.DeleteDraftAsync(relPath)
                    let! _ =
                        journal.AppendJournalAsync(
                            relPath,
                            actor,
                            "persist_document",
                            prevDigest,
                            newDigest,
                            $"Saved {relPath} while window was {visToString currentModel.WindowVisibility}"
                        )
                    ()

                | SaveDraftBuffer(relPath, bufferText) ->
                    do! journal.SaveDraftAsync(relPath, bufferText)

                | NotifyTerminalAgentResourceUpdated(relPath, actionName) ->
                    let payload =
                        $"{{\"path\":\"{relPath}\",\"action\":\"{actionName}\",\"window\":\"{visToString currentModel.WindowVisibility}\"}}"
                    let! _ = journal.AppendAgentFeedbackAsync(actionName, relPath, payload)
                    agentResourceUpdatedEvent.Trigger(relPath, actionName)
        }

    let dispatchCheckedAsync expectedDigest (msg: StudioMsg) : Task<StudioModel> =
        task {
            do! gate.WaitAsync()
            try
                let before = currentModel
                match msg with
                | ExternalDocumentUpserted(path, _, _) ->
                    let saved = before.Tabs |> Map.tryFind path |> Option.map _.SavedDigest |> Option.defaultValue (DocumentDigest.computeUtf8 "")
                    if expectedDigest |> Option.exists ((<>) (DocumentDigest.value saved)) then
                        invalidOp "Saved revision changed while the update was queued."
                    if before.Tabs |> Map.tryFind path |> Option.exists _.PendingProposal.IsSome then
                        invalidOp "Resolve the current proposal before sending another."
                | HumanSavedActiveTab ->
                    if before.ActiveTabPath |> Option.bind (fun p -> Map.tryFind p before.Tabs) |> Option.exists _.PendingProposal.IsSome then
                        invalidOp "Resolve the proposal before saving."
                | _ -> ()
                let nextModel, effects = StudioState.update msg before
                do! executeEffectsAsync before effects
                match msg with
                | ExternalDocumentUpserted(path, _, _) ->
                    match nextModel.Tabs[path].PendingProposal with
                    | Some proposal ->
                        let payload = JsonSerializer.Serialize [| ActorOrigin.badge proposal.Actor; DocumentDigest.value proposal.BaseDigest; proposal.AgentProposedText |]
                        do! journal.SaveDraftAsync(proposalKey path, payload)
                    | None -> ()
                | _ -> ()
                currentModel <- nextModel
                modelChangedEvent.Trigger(nextModel)
                return nextModel
            finally
                gate.Release() |> ignore
        }

    let dispatchLockedAsync msg = dispatchCheckedAsync None msg

    let buildIpcResponse (appliedMode: string) (digest: string) (ok: bool) (errMsg: string) (m: StudioModel) : IpcResponse =
        { Ok = ok
          AppliedMode = appliedMode
          Digest = digest
          WindowState = visToString m.WindowVisibility
          ActiveDocument = m.ActiveTabPath |> Option.defaultValue ""
          LastA2UiAction = m.LastA2UiAction |> Option.defaultValue ""
          MinimizedBadges = m.MinimizedAgentEditBadgeCount
          SealedBundlesJson = serializeSeals m.SealedBundles
          A2UiSurfaceJson = A2UiSurface.toJson m.ActiveA2Ui
          ErrorMessage = errMsg }

    let handleIpcCommandAsync (cmd: IpcCommand) : Task<IpcResponse> =
        task {
            match cmd with
            | IpcPing
            | IpcGetContext ->
                let m = currentModel
                let activeDigest =
                    m.ActiveTabPath
                    |> Option.bind (fun p -> Map.tryFind p m.Tabs)
                    |> Option.map (fun t -> DocumentDigest.value (DocumentDigest.computeUtf8 t.BufferText))
                    |> Option.defaultValue ""

                return buildIpcResponse "live_socket" activeDigest true "" m

            | IpcSetVisibility vis ->
                let! next = dispatchLockedAsync (SetWindowVisibility vis)
                return buildIpcResponse "visibility_updated" "" true "" next

            | IpcUpsertDocument(relPath, content, expectedOpt, actor) ->
                let norm = relPath.Replace('\\', '/').TrimStart('/')
                let currentSavedOpt =
                    currentModel.Tabs |> Map.tryFind norm |> Option.map (fun t -> DocumentDigest.value t.SavedDigest)

                match expectedOpt, currentSavedOpt with
                | _ when not (WorkspaceOwnership.allowed workspaceRoot norm content) ->
                    return buildIpcResponse "invalid_document" "" false "Choose a valid Markdown document in its own workspace folder." currentModel
                | Some exp, Some actual when exp <> actual ->
                    return
                        buildIpcResponse
                            "cas_conflict"
                            actual
                            false
                            $"CAS digest mismatch on '{norm}': expected {exp}, actual {actual}."
                            currentModel
                | _ ->
                    let wasDirtyBefore =
                        currentModel.Tabs |> Map.tryFind norm |> Option.exists _.IsDirty

                    let! next = dispatchCheckedAsync expectedOpt (ExternalDocumentUpserted(norm, content, actor))
                    let tabOpt = Map.tryFind norm next.Tabs
                    let mode =
                        match tabOpt with
                        | Some t when t.PendingProposal.IsSome -> "conflict_staged"
                        | Some t when wasDirtyBefore && t.IsDirty -> "auto_merged"
                        | _ -> "fast_forward"

                    let digest =
                        tabOpt
                        |> Option.map (fun t -> DocumentDigest.value (DocumentDigest.computeUtf8 t.BufferText))
                        |> Option.defaultValue (DocumentDigest.value (DocumentDigest.computeUtf8 content))

                    return buildIpcResponse mode digest true "" next

            | IpcSealSondeBundle(bundleDir, opName) ->
                let fullDir = Path.Combine(workspaceRoot, bundleDir)
                match SondeBridge.computeBundleDigest fullDir with
                | Error err -> return buildIpcResponse "seal_failed" "" false err currentModel
                | Ok digest ->
                    let nowIso = DateTimeOffset.UtcNow.ToString("O")
                    let approval =
                        { BundleRelativeDir = bundleDir.Replace('\\', '/').Trim('/')
                          BundleDigest = digest
                          ApprovedBy = opName
                          ApprovedAtIso = nowIso }
                    do! journal.UpsertBundleSealAsync(approval)
                    let! next = dispatchLockedAsync (SealSondeBundle(bundleDir, digest, opName, nowIso))
                    return buildIpcResponse "bundle_sealed" (DocumentDigest.value digest) true "" next

            | IpcResolveProposal(relPath, acceptAgent) ->
                let! next = dispatchLockedAsync (ResolveAgentProposal(relPath, acceptAgent))
                return buildIpcResponse "proposal_resolved" "" true "" next

            | IpcTriggerA2UiAction actionId ->
                let! next = dispatchLockedAsync (TriggerA2UiAction actionId)
                return buildIpcResponse "a2ui_action_triggered" "" true "" next
        }

    let ipcServer =
        IpcTransport.startServer endpoint (fun command -> task {
            try return! handleIpcCommandAsync command
            with :? InvalidOperationException as ex ->
                return buildIpcResponse "busy" "" false ex.Message currentModel
        })

    let watcher: IDisposable =
        let syncFromDiskIfChangedAsync (fullPath: string) =
            task {
                try
                    if
                        not (Path.GetFileName(fullPath).StartsWith(".", StringComparison.Ordinal))
                        && not (fullPath.Contains("/.dart/", StringComparison.Ordinal))
                        && File.Exists fullPath
                    then
                        let! diskText = File.ReadAllTextAsync(fullPath)
                        let rel = Path.GetRelativePath(workspaceRoot, fullPath).Replace('\\', '/')
                        let diskDigest = DocumentDigest.computeUtf8 diskText
                        let alreadyMatches =
                            currentModel.Tabs
                            |> Map.tryFind rel
                            |> Option.exists (fun t ->
                                t.SavedDigest = diskDigest
                                || DocumentDigest.computeUtf8 t.BufferText = diskDigest)

                        if not alreadyMatches then
                            let! _ = this.DispatchAsync(ExternalDocumentUpserted(rel, diskText, FilesystemWatcher))
                            ()
                with _ ->
                    ()
            }

        try
            let fsw = new FileSystemWatcher(workspaceRoot, "*.md")
            fsw.IncludeSubdirectories <- true
            fsw.NotifyFilter <- NotifyFilters.LastWrite ||| NotifyFilters.FileName

            let onChanged (fullPath: string) =
                let _ =
                    Task.Run(fun () ->
                        (task {
                            do! Task.Delay(60)
                            do! syncFromDiskIfChangedAsync fullPath
                        }) :> Task)
                ()

            fsw.Changed.Add(fun e -> onChanged e.FullPath)
            fsw.Created.Add(fun e -> onChanged e.FullPath)
            fsw.Renamed.Add(fun e -> onChanged e.FullPath)
            fsw.EnableRaisingEvents <- true
            fsw :> IDisposable
        with :? IOException ->
            // Ubuntu fs.inotify.max_user_instances (128) exhausted by other desktop processes:
            // degrade cleanly to a zero-inotify bounded mtime/sha256 scan loop (200 ms).
            let pollCts = new CancellationTokenSource()
            let mutable seenStamps = Map.empty<string, DateTime>

            let _pollLoop =
                Task.Run(fun () ->
                    (task {
                        while not pollCts.IsCancellationRequested do
                            try
                                do! Task.Delay(200, pollCts.Token)
                                if Directory.Exists workspaceRoot then
                                    for fullPath in Directory.EnumerateFiles(workspaceRoot, "*.md", SearchOption.AllDirectories) do
                                        let rel = Path.GetRelativePath(workspaceRoot, fullPath).Replace('\\', '/')
                                        if
                                            (rel.StartsWith("collections/", StringComparison.OrdinalIgnoreCase)
                                             || rel.StartsWith("sonde/", StringComparison.OrdinalIgnoreCase))
                                            && not (Path.GetFileName(fullPath).StartsWith(".", StringComparison.Ordinal))
                                        then
                                            let mtime = File.GetLastWriteTimeUtc(fullPath)
                                            match Map.tryFind rel seenStamps with
                                            | Some prev when prev = mtime -> ()
                                            | _ ->
                                                seenStamps <- Map.add rel mtime seenStamps
                                                do! syncFromDiskIfChangedAsync fullPath
                            with _ ->
                                ()
                    }) :> Task)

            { new IDisposable with
                member _.Dispose() =
                    pollCts.Cancel()
                    pollCts.Dispose() }

    static member StartAsync(workspaceRoot: string, initialVisibility: AppWindowVisibility) : Task<StudioRuntimeHost> =
        task {
            let fullRoot = Path.GetFullPath(workspaceRoot)
            Directory.CreateDirectory(Path.Combine(fullRoot, "collections")) |> ignore
            Directory.CreateDirectory(Path.Combine(fullRoot, "sonde")) |> ignore

            let ownership = WorkspaceOwnership.tryAcquire fullRoot |> Option.defaultWith (fun () -> invalidOp "This workspace already has a writer.")
            try
                let! journal = JournalStore.InitializeAsync(fullRoot)
                let! seals = journal.LoadAllBundleSealsAsync()
                let! drafts = journal.LoadAllDraftsAsync()

                let mdFiles =
                    Directory.EnumerateFiles(fullRoot, "*.md", SearchOption.AllDirectories)
                    |> Seq.filter (fun p ->
                        let rel = Path.GetRelativePath(fullRoot, p).Replace('\\', '/')
                        (rel.StartsWith("collections/", StringComparison.OrdinalIgnoreCase)
                         || rel.StartsWith("sonde/", StringComparison.OrdinalIgnoreCase))
                        && not (Path.GetFileName(p).StartsWith(".", StringComparison.Ordinal)))
                    |> Seq.sort
                    |> Seq.map (fun p ->
                        let rel = Path.GetRelativePath(fullRoot, p).Replace('\\', '/')
                        rel, File.ReadAllText(p))
                    |> Seq.toList

                let baseModel =
                    match StudioState.init fullRoot mdFiles initialVisibility with
                    | Ok m -> { m with SealedBundles = seals }
                    | Error err -> invalidOp err

                // Restore any crash-saved dirty human drafts on top of disk files.
                let hydratedModel =
                    drafts
                    |> List.filter (fun d -> not (d.RelativePath.StartsWith(".pending/", StringComparison.Ordinal)))
                    |> List.fold
                        (fun acc d ->
                            let next, _ = StudioState.update (HumanEditedBuffer(d.RelativePath, d.BufferText)) acc
                            next)
                        baseModel

                let endpoint = IpcTransport.resolveEndpoint hydratedModel.WorkspaceId
                let recovered =
                    drafts |> List.fold (fun (state: StudioModel) draft ->
                        if not (draft.RelativePath.StartsWith(".pending/", StringComparison.Ordinal)) then state
                        else
                            let path = draft.RelativePath.Substring(9)
                            match Map.tryFind path state.Tabs with
                            | None -> state
                            | Some tab ->
                                let values = JsonSerializer.Deserialize<string array>(draft.BufferText)
                                if isNull values || values.Length <> 3 then invalidOp "Incomplete stored proposal."
                                let actor =
                                    match values[0] with
                                    | "AGENT_CLI" -> AgentCli
                                    | "FS_WATCHER" -> FilesystemWatcher
                                    | "AGENT_MCP" -> AgentMcp ""
                                    | tag when tag.StartsWith("AGENT_MCP:", StringComparison.Ordinal) -> AgentMcp(tag.Substring(10))
                                    | _ -> invalidOp "Unknown proposal origin."
                                let proposal =
                                    { RelativePath = path; Actor = actor
                                      BaseDigest = DocumentDigest.parse values[1] |> Result.defaultWith invalidOp
                                      HumanDraftText = tab.BufferText; AgentProposedText = values[2]
                                      AgentDigest = DocumentDigest.computeUtf8 values[2]
                                      UnifiedDiffSummary = MergeAlgebra.summarizeDiff tab.BufferText values[2] }
                                { state with Tabs = Map.add path { tab with PendingProposal = Some proposal } state.Tabs
                                             ActiveA2Ui = A2UiSurface.buildAgentMergeSurface proposal }) hydratedModel
                return new StudioRuntimeHost(fullRoot, journal, endpoint, recovered, ownership)
            with ex ->
                ownership.Dispose()
                return raise ex
        }

    member _.WorkspaceRoot = workspaceRoot
    member _.Endpoint = endpoint
    member _.Journal = journal
    member _.CurrentModel = currentModel
    member _.ModelChanged = modelChangedEvent.Publish
    member _.AgentResourceUpdated = agentResourceUpdatedEvent.Publish

    member _.DispatchAsync(msg: StudioMsg) : Task<StudioModel> = dispatchLockedAsync msg

    member _.SealSondeBundleAsync(bundleDir: string, operatorName: string, ?expectedDigest: string) : Task<Result<StudioModel, string>> =
        task {
            let fullDir = Path.Combine(workspaceRoot, bundleDir)
            match SondeBridge.computeBundleDigest fullDir with
            | Error err -> return Error err
            | Ok digest when expectedDigest |> Option.exists ((<>) (DocumentDigest.value digest)) ->
                return Error "The bundle changed. Review the new digest before approving."
            | Ok digest ->
                let nowIso = DateTimeOffset.UtcNow.ToString("O")
                let approval =
                    { BundleRelativeDir = bundleDir.Replace('\\', '/').Trim('/')
                      BundleDigest = digest
                      ApprovedBy = operatorName
                      ApprovedAtIso = nowIso }
                do! journal.UpsertBundleSealAsync(approval)
                let! next = dispatchLockedAsync (SealSondeBundle(bundleDir, digest, operatorName, nowIso))
                return Ok next
        }

    interface IDisposable with
        member _.Dispose() =
            try watcher.Dispose() with _ -> ()
            try ipcServer.Dispose() with _ -> ()
            gate.Dispose()
            ownership.Dispose()

/// Dual-path client used by `dart` CLI and `dart mcp` from Terminal TUI AI Agents:
/// routes over Unix Domain Socket / Named Pipe when DART is Open or Minimized,
/// and falls back seamlessly to atomic `sha256` CAS disk + SQLite WAL journal when DART is Closed.
[<RequireQualifiedAccess>]
module WorkspaceCoordinator =
    let listMarkdownDocuments (workspaceRoot: string) : (string * DocumentDigest) list =
        let fullRoot = Path.GetFullPath(workspaceRoot)
        if not (Directory.Exists fullRoot) then
            []
        else
            Directory.EnumerateFiles(fullRoot, "*.md", SearchOption.AllDirectories)
            |> Seq.filter (fun p ->
                let rel = Path.GetRelativePath(fullRoot, p).Replace('\\', '/')
                (rel.StartsWith("collections/", StringComparison.OrdinalIgnoreCase)
                 || rel.StartsWith("sonde/", StringComparison.OrdinalIgnoreCase))
                && not (Path.GetFileName(p).StartsWith(".", StringComparison.Ordinal)))
            |> Seq.sort
            |> Seq.map (fun p ->
                let rel = Path.GetRelativePath(fullRoot, p).Replace('\\', '/')
                let content = File.ReadAllText(p)
                rel, DocumentDigest.computeUtf8 content)
            |> Seq.toList

    let upsertDocumentDualPathAsync
        (workspaceRoot: string)
        (relativePath: string)
        (content: string)
        (expectedDigestOpt: string option)
        (actor: ActorOrigin)
        : Task<Result<WorkspaceMutationReceipt, string>> =
        task {
            let fullRoot = Path.GetFullPath(workspaceRoot)
            let normRel = relativePath.Replace('\\', '/').TrimStart('/')

            match WorkspaceId.fromCanonicalPath fullRoot with
            | Error err -> return Error err
            | Ok _ when not (WorkspaceOwnership.allowed fullRoot normRel content) ->
                return Error "Use a confined Markdown path. Keep requests in collections and traces in sonde."
            | Ok wsId ->
                let endpoint = IpcTransport.resolveEndpoint wsId
                let! liveReplyOpt =
                    IpcTransport.trySendAsync
                        endpoint
                        (IpcUpsertDocument(normRel, content, expectedDigestOpt, actor))
                        200

                match liveReplyOpt with
                | Some reply ->
                    if not reply.Ok then
                        return Error reply.ErrorMessage
                    else
                        let digest =
                            DocumentDigest.parse reply.Digest
                            |> Result.defaultWith (fun _ -> DocumentDigest.computeUtf8 content)

                        return
                            Ok
                                { TransportPath = "live_ipc_socket"
                                  AppliedMode = reply.AppliedMode
                                  RelativePath = normRel
                                  Digest = digest
                                  WindowVisibility = reply.WindowState
                                  A2UiSurfaceJson = reply.A2UiSurfaceJson }

                | None ->
                    match WorkspaceOwnership.tryAcquire fullRoot with
                    | None -> return Error "Workspace busy. No closed-mode write. The live request might still finish. Check context before retrying."
                    | Some owner ->
                        use lease = owner
                        let fullTarget = Path.Combine(fullRoot, normRel.Replace('/', Path.DirectorySeparatorChar))
                        let existingDigest =
                            if File.Exists fullTarget then
                                DocumentDigest.computeUtf8 (File.ReadAllText(fullTarget))
                            else
                                DocumentDigest.computeUtf8 ""

                        match expectedDigestOpt with
                        | Some exp when exp <> DocumentDigest.value existingDigest ->
                            return
                                Error
                                    $"Closed-workspace CAS mismatch on '{normRel}': expected {exp}, actual {DocumentDigest.value existingDigest}."
                        | _ ->
                            let! newDigest = AtomicFile.writeUtf8AtomicAsync fullTarget content
                            let! journal = JournalStore.InitializeAsync(fullRoot)
                            let! _ =
                                journal.AppendJournalAsync(
                                    normRel,
                                    actor,
                                    "closed_atomic_upsert",
                                    existingDigest,
                                    newDigest,
                                    $"Agent updated {normRel} while DART desktop app was closed"
                                )

                            let checkVerdict =
                                match MarkdownFormat.parseDocument normRel content with
                                | Ok d when d.Kind = SondeTrace -> (SondeBridge.checkSondeV3Markdown normRel content).Verdict
                                | Ok _ -> Pass
                                | Error _ -> Fail

                            let surface =
                                A2UiSurface.buildSondeCockpitSurface
                                    $"Closed-App Workspace Update · {normRel}"
                                    checkVerdict
                                    newDigest
                                    false
                                    $"Persisted atomically while desktop app was closed ({ActorOrigin.badge actor})."
                                    "Changes recorded in .dart/state/dart.db WAL journal for next UI hydration."

                            return
                                Ok
                                    { TransportPath = "closed_atomic_disk_wal"
                                      AppliedMode = "atomic_write"
                                      RelativePath = normRel
                                      Digest = newDigest
                                      WindowVisibility = "closed"
                                      A2UiSurfaceJson = A2UiSurface.toJson surface }
        }

    let getWorkspaceContextDualPathAsync (workspaceRoot: string) : Task<IpcResponse> =
        task {
            let fullRoot = Path.GetFullPath(workspaceRoot)
            match WorkspaceId.fromCanonicalPath fullRoot with
            | Error err ->
                return
                    { Ok = false
                      AppliedMode = "invalid_workspace"
                      Digest = ""
                      WindowState = "closed"
                      ActiveDocument = ""
                      LastA2UiAction = ""
                      MinimizedBadges = 0
                      SealedBundlesJson = "{}"
                      A2UiSurfaceJson = "[]"
                      ErrorMessage = err }
            | Ok wsId ->
                let endpoint = IpcTransport.resolveEndpoint wsId
                let! liveOpt = IpcTransport.trySendAsync endpoint IpcGetContext 200
                match liveOpt with
                | Some live -> return live
                | None ->
                    let! journal = JournalStore.InitializeAsync(fullRoot)
                    let! seals = journal.LoadAllBundleSealsAsync()
                    let! recentEvents = journal.ListRecentAgentFeedbackAsync(1)
                    let docs = listMarkdownDocuments fullRoot
                    let firstDoc, firstDigest =
                        match docs with
                        | (p, d) :: _ -> p, DocumentDigest.value d
                        | [] -> "", ""

                    let lastAct =
                        recentEvents |> List.tryHead |> Option.map _.EventKind |> Option.defaultValue ""

                    use ms = new MemoryStream()
                    use w = new Utf8JsonWriter(ms)
                    w.WriteStartObject()
                    for KeyValue(k, v) in seals do
                        w.WriteString(k, DocumentDigest.value v.BundleDigest)
                    w.WriteEndObject()
                    w.Flush()
                    let sealsJson = Encoding.UTF8.GetString(ms.ToArray())

                    return
                        { Ok = true
                          AppliedMode = "closed_journal_snapshot"
                          Digest = firstDigest
                          WindowState = "closed"
                          ActiveDocument = firstDoc
                          LastA2UiAction = lastAct
                          MinimizedBadges = 0
                          SealedBundlesJson = sealsJson
                          A2UiSurfaceJson = "[]"
                          ErrorMessage = "" }
        }
