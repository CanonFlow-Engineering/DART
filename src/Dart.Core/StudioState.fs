namespace Dart.Core

open System

/// Desktop window lifecycle state supporting the open / minimized / closed co-editing contract.
type AppWindowVisibility =
    | WindowOpen
    | WindowMinimized
    | WindowClosed

/// All 8 required operational screen states from `ux-behavioral-contracts`.
type ScreenOperationalState =
    | FirstRunEmpty
    | LoadingBounded of operationName: string * timeoutMs: int
    | PartialOrStale of provenanceNote: string
    | UserFixableError of guidance: string
    | SystemRetryableError of faultSummary: string
    | OfflineLocalReady
    | AuthOrSealRequired of reason: string
    | ExtremePayloadTruncated of totalBytes: int * shownBytes: int

type EditorTabState =
    { RelativePath: string
      SavedText: string
      SavedDigest: DocumentDigest
      BufferText: string
      IsDirty: bool
      LastModifiedBy: ActorOrigin
      Diagnostics: DocumentDiagnostic list
      PendingProposal: MergeProposal option }

/// Snapshot pushed from DART UI back to connected terminal AI agents (`dart mcp` / `dart context`).
type HumanToAgentContext =
    { ActiveDocumentPath: string option
      ActiveDocumentDigest: DocumentDigest option
      WindowVisibility: AppWindowVisibility
      SealedSondeBundles: Map<string, SealedBundleApproval>
      LastA2UiActionTriggered: string option
      LastVerdict: AssayVerdict
      PendingAgentNotifications: int }

type StudioModel =
    { WorkspaceRoot: string
      WorkspaceId: WorkspaceId
      WindowVisibility: AppWindowVisibility
      Environment: EnvironmentTier
      OperationalState: ScreenOperationalState
      Tabs: Map<string, EditorTabState>
      ActiveTabPath: string option
      InputBindings: Map<string, string>
      SealedBundles: Map<string, SealedBundleApproval>
      // Local display only. Keep response bodies out of agent context and the journal.
      LastResponsePreview: (string * DocumentDigest * string) option
      ActiveA2Ui: A2UiSurfaceEnvelope
      LastA2UiAction: string option
      MinimizedAgentEditBadgeCount: int
      RevisionCounter: int64 }

type StudioEffect =
    | PersistDocumentToDisk of relativePath: string * content: string * actor: ActorOrigin
    | SaveDraftBuffer of relativePath: string * bufferText: string
    | NotifyTerminalAgentResourceUpdated of relativePath: string * actionName: string

type StudioMsg =
    | SetWindowVisibility of AppWindowVisibility
    | SelectTab of relativePath: string
    | HumanEditedBuffer of relativePath: string * newText: string
    | HumanSavedActiveTab
    | ApplyStarterTemplate of templateId: string * targetRelativePath: string
    | ExternalDocumentUpserted of relativePath: string * incomingText: string * actor: ActorOrigin
    | ResolveAgentProposal of relativePath: string * acceptAgentVersion: bool
    | SealSondeBundle of bundleDir: string * bundleDigest: DocumentDigest * operatorName: string * isoTimestamp: string
    | RecordTransactionReceipt of TransactionRunReceipt
    | RecordSondeVerification of title: string * verdict: AssayVerdict * bundleDir: string * bundleDigest: DocumentDigest * lineage: string * drift: string
    | TriggerA2UiAction of actionId: string
    | SetEnvironmentTier of EnvironmentTier

[<RequireQualifiedAccess>]
module StudioState =
    let private evaluateDiagnostics (relPath: string) (content: string) : DocumentDiagnostic list =
        match MarkdownFormat.parseDocument relPath content with
        | Ok _ -> []
        | Error diags -> diags

    let private buildTab (relPath: string) (savedText: string) (bufferText: string) (isDirty: bool) (actor: ActorOrigin) : EditorTabState =
        { RelativePath = relPath
          SavedText = savedText
          SavedDigest = DocumentDigest.computeUtf8 savedText
          BufferText = bufferText
          IsDirty = isDirty
          LastModifiedBy = actor
          Diagnostics = evaluateDiagnostics relPath bufferText
          PendingProposal = None }

    let init
        (workspaceRoot: string)
        (initialFiles: (string * string) list)
        (visibility: AppWindowVisibility)
        : Result<StudioModel, string> =
        match WorkspaceId.fromCanonicalPath workspaceRoot with
        | Error err -> Error err
        | Ok wsId ->
            let tabs =
                initialFiles
                |> List.fold
                    (fun acc (relPath, text) ->
                        let normPath = relPath.Replace('\\', '/').TrimStart('/')
                        Map.add normPath (buildTab normPath text text false HumanGui) acc)
                    Map.empty

            let firstTab = initialFiles |> List.tryHead |> Option.map (fun (p, _) -> p.Replace('\\', '/').TrimStart('/'))

            let opState =
                if tabs.IsEmpty then FirstRunEmpty else OfflineLocalReady

            let defaultSurface =
                match firstTab |> Option.bind (fun p -> Map.tryFind p tabs) with
                | None ->
                    A2UiSurface.buildSondeCockpitSurface
                        "DART + Sonde Studio · Starter Ready"
                        Inconclusive
                        (DocumentDigest.computeUtf8 "")
                        false
                        "No documents loaded yet. Choose a starter template or connect terminal AI agent via dart mcp."
                        "Waiting for first API transaction or sonde.md bundle."
                | Some tab ->
                    let verdict = if tab.Diagnostics.IsEmpty then Inconclusive else Fail
                    A2UiSurface.buildSondeCockpitSurface
                        $"Loaded · {tab.RelativePath}"
                        verdict
                        tab.SavedDigest
                        false
                        $"Static check diagnostics: {tab.Diagnostics.Length}"
                        "Ready for human editing or terminal AI agent co-editing."

            Ok
                { WorkspaceRoot = workspaceRoot
                  WorkspaceId = wsId
                  WindowVisibility = visibility
                  Environment = LocalSandbox
                  OperationalState = opState
                  Tabs = tabs
                  ActiveTabPath = firstTab
                  InputBindings = Map.empty
                  SealedBundles = Map.empty
                  LastResponsePreview = None
                  ActiveA2Ui = defaultSurface
                  LastA2UiAction = None
                  MinimizedAgentEditBadgeCount = 0
                  RevisionCounter = 0L }

    let responsePreview (model: StudioModel) =
        match model.LastResponsePreview, model.ActiveTabPath with
        | Some(path, digest, text), Some active when active = path && model.ActiveA2Ui.SurfaceId = "dart-tx-receipt" ->
            match Map.tryFind path model.Tabs with
            | Some tab when DocumentDigest.computeUtf8 (tab.BufferText.Replace("\r\n", "\n")) = digest -> text
            | _ -> ""
        | _ -> ""

    let projectAgentContext (model: StudioModel) : HumanToAgentContext =
        let activeTab = model.ActiveTabPath |> Option.bind (fun p -> Map.tryFind p model.Tabs)
        { ActiveDocumentPath = model.ActiveTabPath
          ActiveDocumentDigest = activeTab |> Option.map (fun t -> DocumentDigest.computeUtf8 t.BufferText)
          WindowVisibility = model.WindowVisibility
          SealedSondeBundles = model.SealedBundles
          LastA2UiActionTriggered = model.LastA2UiAction
          LastVerdict =
            match activeTab with
            | Some t when not t.Diagnostics.IsEmpty -> Fail
            | _ -> Inconclusive
          PendingAgentNotifications = model.MinimizedAgentEditBadgeCount }

    let update (msg: StudioMsg) (model: StudioModel) : StudioModel * StudioEffect list =
        let bump m =
            let surface =
                match msg with
                | SelectTab _ | HumanEditedBuffer _ | ApplyStarterTemplate _ | ExternalDocumentUpserted _
                    when m.ActiveA2Ui.SurfaceId <> "dart-agent-merge" ->
                    match m.ActiveTabPath |> Option.bind (fun path -> Map.tryFind path m.Tabs) with
                    | Some tab ->
                        A2UiSurface.buildSondeCockpitSurface $"Editing · {tab.RelativePath}" Inconclusive
                            (DocumentDigest.computeUtf8 tab.BufferText) false "No current execution result." "Review the active source before running."
                    | None -> m.ActiveA2Ui
                | _ -> m.ActiveA2Ui
            { m with RevisionCounter = m.RevisionCounter + 1L; ActiveA2Ui = surface }

        match msg with
        | SetWindowVisibility vis ->
            let clearedBadges =
                if vis = WindowOpen then 0 else model.MinimizedAgentEditBadgeCount

            bump
                { model with
                    WindowVisibility = vis
                    MinimizedAgentEditBadgeCount = clearedBadges },
            []

        | SetEnvironmentTier tier ->
            bump { model with Environment = tier }, []

        | SelectTab relPath ->
            let norm = relPath.Replace('\\', '/').TrimStart('/')
            if Map.containsKey norm model.Tabs then
                bump { model with ActiveTabPath = Some norm }, []
            else
                model, []

        | HumanEditedBuffer(relPath, newText) ->
            let norm = relPath.Replace('\\', '/').TrimStart('/')
            let existingSaved =
                model.Tabs
                |> Map.tryFind norm
                |> Option.map _.SavedText
                |> Option.defaultValue ""

            let isDirty = newText <> existingSaved
            let updatedTab =
                match Map.tryFind norm model.Tabs with
                | Some prev ->
                    { prev with
                        BufferText = newText
                        IsDirty = isDirty
                        LastModifiedBy = HumanGui
                        Diagnostics = evaluateDiagnostics norm newText }
                | None -> buildTab norm existingSaved newText isDirty HumanGui

            let nextState =
                match updatedTab.Diagnostics with
                | d :: _ -> UserFixableError d.Message
                | [] -> OfflineLocalReady

            bump
                { model with
                    Tabs = Map.add norm updatedTab model.Tabs
                    ActiveTabPath = Some norm
                    OperationalState = nextState },
            [ SaveDraftBuffer(norm, newText) ]

        | HumanSavedActiveTab ->
            match model.ActiveTabPath |> Option.bind (fun p -> Map.tryFind p model.Tabs) with
            | None -> model, []
            | Some tab ->
                let savedTab =
                    { tab with
                        SavedText = tab.BufferText
                        SavedDigest = DocumentDigest.computeUtf8 tab.BufferText
                        IsDirty = false
                        LastModifiedBy = HumanGui }

                bump
                    { model with
                        Tabs = Map.add tab.RelativePath savedTab model.Tabs },
                [ PersistDocumentToDisk(tab.RelativePath, tab.BufferText, HumanGui)
                  NotifyTerminalAgentResourceUpdated(tab.RelativePath, "human_saved_document") ]

        | ApplyStarterTemplate(templateId, targetRelPath) ->
            match StarterTemplates.tryFind templateId with
            | None ->
                bump { model with OperationalState = UserFixableError $"Unknown template '{templateId}'." }, []
            | Some tpl ->
                let norm =
                    if String.IsNullOrWhiteSpace targetRelPath then
                        tpl.SuggestedRelativePath
                    else
                        targetRelPath.Replace('\\', '/').TrimStart('/')

                let tab = buildTab norm tpl.Content tpl.Content false HumanGui
                bump
                    { model with
                        Tabs = Map.add norm tab model.Tabs
                        ActiveTabPath = Some norm
                        OperationalState = OfflineLocalReady },
                [ PersistDocumentToDisk(norm, tpl.Content, HumanGui)
                  NotifyTerminalAgentResourceUpdated(norm, $"applied_template:{tpl.Id}") ]

        | ExternalDocumentUpserted(relPath, incomingText, actor) ->
            let norm = relPath.Replace('\\', '/').TrimStart('/')
            let badgeIncrement =
                if model.WindowVisibility = WindowMinimized then 1 else 0

            match Map.tryFind norm model.Tabs with
            | None ->
                let freshTab = buildTab norm incomingText incomingText false actor
                let nextActive = model.ActiveTabPath |> Option.orElse (Some norm)
                bump
                    { model with
                        Tabs = Map.add norm freshTab model.Tabs
                        ActiveTabPath = nextActive
                        OperationalState = PartialOrStale $"Created by {ActorOrigin.badge actor}"
                        MinimizedAgentEditBadgeCount = model.MinimizedAgentEditBadgeCount + badgeIncrement },
                [ PersistDocumentToDisk(norm, incomingText, actor) ]

            | Some existing ->
                match
                    MergeAlgebra.reconcileExternalEdit
                        norm
                        existing.SavedText
                        existing.BufferText
                        existing.IsDirty
                        incomingText
                        actor
                with
                | NoOpIdentical _ -> model, []
                | FastForwardApplied(newText, newDigest, byActor) ->
                    let updated =
                        { existing with
                            SavedText = newText
                            SavedDigest = newDigest
                            BufferText = newText
                            IsDirty = false
                            LastModifiedBy = byActor
                            Diagnostics = evaluateDiagnostics norm newText
                            PendingProposal = None }

                    bump
                        { model with
                            Tabs = Map.add norm updated model.Tabs
                            OperationalState = PartialOrStale $"Live-updated by {ActorOrigin.badge byActor}"
                            MinimizedAgentEditBadgeCount = model.MinimizedAgentEditBadgeCount + badgeIncrement },
                    [ PersistDocumentToDisk(norm, newText, byActor) ]

                | AutoMergedThreeWay(mergedText, mergedDigest, byActor) ->
                    let updated =
                        { existing with
                            SavedText = incomingText
                            SavedDigest = DocumentDigest.computeUtf8 incomingText
                            BufferText = mergedText
                            IsDirty = mergedDigest <> DocumentDigest.computeUtf8 incomingText
                            LastModifiedBy = byActor
                            Diagnostics = evaluateDiagnostics norm mergedText
                            PendingProposal = None }

                    bump
                        { model with
                            Tabs = Map.add norm updated model.Tabs
                            OperationalState = PartialOrStale $"Auto-merged non-overlapping edit from {ActorOrigin.badge byActor}"
                            MinimizedAgentEditBadgeCount = model.MinimizedAgentEditBadgeCount + badgeIncrement },
                    [ PersistDocumentToDisk(norm, incomingText, byActor)
                      SaveDraftBuffer(norm, mergedText) ]

                | ConflictStagedForHuman proposal ->
                    let updated = { existing with PendingProposal = Some proposal }
                    let mergeSurface = A2UiSurface.buildAgentMergeSurface proposal
                    bump
                        { model with
                            Tabs = Map.add norm updated model.Tabs
                            ActiveA2Ui = mergeSurface
                            OperationalState = PartialOrStale "Agent edit staged; human draft preserved."
                            MinimizedAgentEditBadgeCount = model.MinimizedAgentEditBadgeCount + badgeIncrement },
                    [ SaveDraftBuffer(norm, existing.BufferText) ]

        | ResolveAgentProposal(relPath, acceptAgentVersion) ->
            let norm = relPath.Replace('\\', '/').TrimStart('/')
            match Map.tryFind norm model.Tabs with
            | Some tab when tab.PendingProposal.IsSome ->
                let proposal = tab.PendingProposal.Value
                let chosenText =
                    if acceptAgentVersion then proposal.AgentProposedText else tab.BufferText

                let chosenDigest = DocumentDigest.computeUtf8 chosenText
                let resolvedTab =
                    { tab with
                        SavedText = chosenText
                        SavedDigest = chosenDigest
                        BufferText = chosenText
                        IsDirty = false
                        PendingProposal = None
                        Diagnostics = evaluateDiagnostics norm chosenText }

                let actionTag =
                    if acceptAgentVersion then "accepted_agent_proposal" else "kept_human_draft"

                let cockpit =
                    A2UiSurface.buildSondeCockpitSurface
                        $"Resolved Co-Edit · {norm}"
                        (if resolvedTab.Diagnostics.IsEmpty then Inconclusive else Fail)
                        chosenDigest
                        false
                        $"Co-edit resolved ({actionTag})."
                        "Human and terminal AI agent workspace state synchronized."

                bump
                    { model with
                        Tabs = Map.add norm resolvedTab model.Tabs
                        ActiveA2Ui = cockpit
                        OperationalState = OfflineLocalReady },
                [ PersistDocumentToDisk(norm, chosenText, HumanGui)
                  NotifyTerminalAgentResourceUpdated(norm, actionTag) ]
            | _ -> model, []

        | SealSondeBundle(bundleDir, digest, operatorName, isoTimestamp) ->
            let normDir = bundleDir.Replace('\\', '/').Trim('/')
            let seal =
                { BundleRelativeDir = normDir
                  BundleDigest = digest
                  ApprovedBy = operatorName
                  ApprovedAtIso = isoTimestamp }

            let cockpit =
                A2UiSurface.buildSondeCockpitSurface
                    $"Approved · {normDir}"
                    Inconclusive
                    digest
                    true
                    $"Operator '{operatorName}' approved SONDE_BUNDLE_SHA256 at {isoTimestamp}."
                    "Approved for local verification. No queries ran."

            bump
                { model with
                    SealedBundles = Map.add normDir seal model.SealedBundles
                    ActiveA2Ui = cockpit
                    OperationalState = OfflineLocalReady },
            [ NotifyTerminalAgentResourceUpdated(normDir + "/sonde.md", "operator_sealed_sonde_bundle") ]

        | RecordTransactionReceipt receipt ->
            let surface = A2UiSurface.buildTransactionReceiptSurface receipt
            // Limit selectable UI inlines independently of the HTTP execution byte budget.
            let bodyPreview (text: string) =
                let limit = 4096
                if text.Length <= limit then text
                else
                    let count = if Char.IsHighSurrogate(text[limit - 1]) then limit - 1 else limit
                    text.Substring(0, count) + "\n… Response preview truncated."
            let previews =
                receipt.Steps
                |> List.choose (fun step ->
                    if String.IsNullOrWhiteSpace step.RedactedBodyPreview then None
                    else Some $"{step.StepId} · HTTP {step.StatusCode}\n{bodyPreview step.RedactedBodyPreview}")
                |> String.concat "\n\n"
            let opState =
                match receipt.Verdict with
                | Pass
                | Inconclusive -> OfflineLocalReady
                | Fail -> UserFixableError "One or more transaction assertions failed."
                | ToolFailure -> SystemRetryableError "HTTP transport or timeout failure; draft preserved."

            bump
                { model with
                    ActiveA2Ui = surface
                    LastResponsePreview = Some(receipt.DocumentPath, receipt.DocumentDigest, previews)
                    OperationalState = opState },
            [ NotifyTerminalAgentResourceUpdated(receipt.DocumentPath, "transaction_executed") ]

        | RecordSondeVerification(title, verdict, bundleDir, bundleDigest, lineage, drift) ->
            let normDir = bundleDir.Replace('\\', '/').Trim('/')
            let isSealed =
                model.SealedBundles
                |> Map.tryFind normDir
                |> Option.exists (fun s -> s.BundleDigest = bundleDigest)

            let surface =
                A2UiSurface.buildSondeCockpitSurface title verdict bundleDigest isSealed lineage drift

            let opState =
                if not isSealed then
                    AuthOrSealRequired "Human operator seal required for SONDE_BUNDLE_SHA256 execution."
                else
                    OfflineLocalReady

            bump
                { model with
                    ActiveA2Ui = surface
                    OperationalState = opState },
            []

        | TriggerA2UiAction actionId ->
            let activePath = model.ActiveTabPath |> Option.defaultValue "sonde/sonde.md"
            bump { model with LastA2UiAction = Some actionId },
            [ NotifyTerminalAgentResourceUpdated(activePath, $"a2ui_action:{actionId}") ]
