namespace Dart.Desktop

open System
open System.Collections.Immutable
open System.IO
open System.Net.Http
open System.Threading
open System.Threading.Tasks
open Avalonia
open Dart.Core
open Dart.Engine
open Dart.UI.Contracts
open Dart.UI.Avalonia

/// Bridges the F# `StudioRuntimeHost` (MVU store + SQLite WAL + Unix Socket / Named Pipe)
/// into the minimal functional C# Avalonia 12 UI layer.
type FSharpStudioBridge(host: StudioRuntimeHost, httpClient: HttpClient) =
    let mutable useDarkTheme = true
    let observers = ResizeArray<Action<StudioViewSnapshot>>()
    let gateObj = obj()

    let notifyObservers (snap: StudioViewSnapshot) =
        let current =
            lock gateObj (fun () -> observers.ToArray())
        for obs in current do
            obs.Invoke(snap)

    let toImmutableArray (items: 'a seq) : ImmutableArray<'a> =
        ImmutableArray.CreateRange(items)

    let highlight =
        HighlightSource(fun text palette snippet ->
            let accent = function
                | SyntaxRole.Heading -> palette.ActionHex
                | SyntaxRole.Marker -> palette.WarningHex
                | SyntaxRole.Key -> if palette = CanonFlowPalette.Dark then "#99F6E4" else "#0F766E"
                | SyntaxRole.Keyword -> palette.ActionHex
                | SyntaxRole.Literal | SyntaxRole.Added -> palette.SuccessHex
                | SyntaxRole.Number -> palette.WarningHex
                | SyntaxRole.Variable -> if palette = CanonFlowPalette.Dark then "#C4B5FD" else "#6D28D9"
                | SyntaxRole.Comment -> palette.TextSecondaryHex
                | SyntaxRole.Removed -> palette.DangerHex
            Syntax.highlight snippet text
            |> Seq.map (fun span -> SyntaxRun(span.Start, span.Length, accent span.Role))
            |> toImmutableArray)

    let projectSurface (env: A2UiSurfaceEnvelope) : A2UiSurfaceView =
        let json = A2UiSurface.toJson env
        match A2UiJsonDecoder.Decode(json) with
        | :? A2UiDecodeOutcome.Valid as valid -> valid.Surface
        | _ ->
            A2UiSurfaceView(
                env.SurfaceId,
                env.CatalogId,
                env.RootId,
                ImmutableArray<A2UiComponentNode>.Empty
            )

    let projectBanner (m: StudioModel) : OperationalBannerView =
        let epLabel = IpcTransport.describeEndpoint host.Endpoint
        match m.OperationalState with
        | FirstRunEmpty ->
            OperationalBannerView.FirstRunEmpty("Choose a starter template or send sonde.md from terminal AI agent.") :> OperationalBannerView
        | LoadingBounded(op, ms) ->
            OperationalBannerView.LoadingBounded(op, ms) :> OperationalBannerView
        | PartialOrStale note ->
            OperationalBannerView.PartialOrStale(note) :> OperationalBannerView
        | UserFixableError msg ->
            OperationalBannerView.UserFixableError(msg) :> OperationalBannerView
        | SystemRetryableError fault ->
            OperationalBannerView.SystemRetryableError(fault) :> OperationalBannerView
        | OfflineLocalReady ->
            OperationalBannerView.OfflineLocalReady(epLabel) :> OperationalBannerView
        | AuthOrSealRequired reason ->
            OperationalBannerView.AuthOrSealRequired(reason) :> OperationalBannerView
        | ExtremePayloadTruncated(total, shown) ->
            OperationalBannerView.ExtremePayloadTruncated(total, shown) :> OperationalBannerView

    let tracePath = "sonde/sonde.md"

    let reviewDigest (model: StudioModel) =
        try
            let stale =
                model.Tabs |> Map.exists (fun path tab ->
                    path.StartsWith("sonde/", StringComparison.Ordinal) &&
                    (tab.IsDirty || tab.PendingProposal.IsSome ||
                     File.ReadAllText(Path.Combine(model.WorkspaceRoot, path)) <> tab.SavedText))
            if stale then ""
            else
                SondeBridge.computeBundleDigest (Path.Combine(model.WorkspaceRoot, "sonde"))
                |> Result.map DocumentDigest.value |> Result.defaultValue ""
        with :? IOException | :? UnauthorizedAccessException -> ""

    let describe (model: StudioModel) (path: string) text =
        let fields names = names |> List.distinct |> List.map (fun name -> InputView(name, Templates.isSecretKey name)) |> toImmutableArray
        match MarkdownFormat.parseDocument path text with
        | Error errors -> DocumentPlan.Empty, errors
        | Ok doc when doc.Kind = SondeTrace ->
            let trace = SondeBridge.checkSondeV3Markdown path text
            let steps =
                trace.Outline |> Seq.map (fun (id, target, line, count) -> StageView(id, "Probe", target, line, count)) |> toImmutableArray
            let digest = if path = tracePath && trace.Diagnostics.IsEmpty then reviewDigest model else ""
            let approved =
                model.SealedBundles |> Map.tryFind "sonde"
                |> Option.exists (fun seal -> digest = DocumentDigest.value seal.BundleDigest)
            DocumentPlan(doc.Title, true, "", fields trace.Inputs, steps, digest, approved), trace.Diagnostics
        | Ok doc ->
            let linked =
                match doc.VerifySondePath with
                | Some relative when
                    Path.GetFullPath(Path.Combine(model.WorkspaceRoot, Path.GetDirectoryName(path), relative)) =
                    Path.Combine(model.WorkspaceRoot,tracePath) && model.Tabs.ContainsKey tracePath -> tracePath
                | _ -> ""
            let steps =
                doc.Steps |> Seq.map (fun step ->
                    StageView(step.StepId, HttpVerb.toString step.Verb, $"{step.Captures.Length} captures", step.Line, step.Asserts.Length))
                |> toImmutableArray
            DocumentPlan(doc.Title, false, linked, fields doc.Inputs, steps, "", false), []

    let activeFor path source =
        let model = host.CurrentModel
        match Map.tryFind path model.Tabs with
        | Some tab when model.ActiveTabPath = Some path && tab.BufferText = source && tab.PendingProposal.IsNone -> model
        | _ -> invalidOp "Document changed. Check the current tab and any pending edit."

    let performRun (request: RunRequest) =
        task {
            let m = activeFor request.Path request.Source
            let plan, errors = describe m request.Path request.Source
            if not errors.IsEmpty then invalidOp errors.Head.Message
            let values = request.Inputs |> Seq.map (fun kv -> kv.Key,kv.Value) |> Map.ofSeq
            for field in plan.Inputs do
                if values |> Map.tryFind field.Name |> Option.forall String.IsNullOrWhiteSpace then
                    invalidOp $"Enter {field.Name} in the inspector."
            let time () = DateTime.Now.ToString("HH:mm:ss")
            if plan.IsTrace then
                if request.Path <> tracePath || plan.BundleDigest = "" then invalidOp "Save the full trace before running sonde/sonde.md."
                if not plan.Approved then invalidOp "Review and approve this saved bundle before verification."
                let! report = SondeBridge.verifySealedSqliteBundleAsync host.WorkspaceRoot "sonde" (Map.tryFind "sonde" m.SealedBundles) values
                let digest = DocumentDigest.value report.BundleDigest
                let current = activeFor request.Path request.Source
                if digest <> plan.BundleDigest || (reviewDigest current) <> digest then invalidOp "Trace changed during verification. Run again."
                let! next = host.DispatchAsync(RecordSondeVerification("Sonde verification", report.Verdict,
                                                report.BundleDir, report.BundleDigest, report.LineageSummary, report.DriftSummary))
                let requestLabel =
                    values |> Map.tryFind "request_id"
                    |> Option.filter (fun id -> id.Length <= 32 && Seq.forall Char.IsAsciiDigit id)
                    |> Option.map (fun id -> $"Request {id}   ·   ") |> Option.defaultValue ""
                let results =
                    report.Observations |> Seq.map (fun (id, rows, line, failure) ->
                        let status = if failure = "" then "PASS" else "FAIL"
                        let detail = if failure <> "" then failure elif rows = 1 then "1 row observed" else $"{rows} rows observed"
                        StageResult(id, status, detail, "", line)) |> toImmutableArray
                return RunEvidence(request.Path, digest, time(), AssayVerdict.label report.Verdict, requestLabel + report.DriftSummary,
                                   "", report.LineageSummary, "", results, projectSurface next.ActiveA2Ui)
            else
                let doc = MarkdownFormat.parseDocument request.Path request.Source |> Result.defaultWith (fun _ -> invalidOp "Fix the source first.")
                let! result = HttpTransactionRunner.executeAsync httpClient m.Environment values doc CancellationToken.None
                let receipt = result |> Result.defaultWith (fun ds -> invalidOp ds.Head.Message)
                activeFor request.Path request.Source |> ignore
                let! next = host.DispatchAsync(RecordTransactionReceipt receipt)
                let results =
                    receipt.Steps |> Seq.map (fun step ->
                        let status = AssayVerdict.label step.Verdict
                        let detail =
                            if step.AssertionFailures.IsEmpty then $"HTTP {step.StatusCode}   ·   {step.ElapsedMs} ms   ·   {step.ResponseBytes} B"
                            else String.concat "  " step.AssertionFailures
                        StageResult(step.StepId, status, detail, step.ResponseHeaders, 0)) |> toImmutableArray
                let linkedId =
                    receipt.FinalCaptures |> Map.tryFind "request_id"
                    |> Option.filter (fun value -> value.Length <= 32 && Seq.forall Char.IsAsciiDigit value)
                    |> Option.defaultValue ""
                let summary = receipt.Steps |> Seq.map (fun step -> $"{step.Verb} {step.StatusCode}") |> String.concat "   →   "
                return RunEvidence(request.Path, DocumentDigest.value receipt.DocumentDigest, time(), AssayVerdict.label receipt.Verdict,
                                   summary, StudioState.responsePreview next, next.ActiveA2Ui.DataModel["captureSummary"],
                                   linkedId, results, projectSurface next.ActiveA2Ui)
        }

    let projectModel (m: StudioModel) : StudioViewSnapshot =
        let palette = CanonFlowPalette.ForDarkTheme(useDarkTheme)
        let tabs =
            m.Tabs
            |> Map.toSeq
            |> Seq.map (fun (_, t) ->
                let syncStatus =
                    if t.PendingProposal.IsSome then TabSyncStatus.AgentMergePending
                    elif t.IsDirty then TabSyncStatus.DirtyHumanDraft
                    else TabSyncStatus.CleanSaved

                WorkspaceTabItemView(
                    t.RelativePath,
                    syncStatus,
                    ActorOrigin.badge t.LastModifiedBy,
                    DocumentDigest.shortHex12 t.SavedDigest
                ))
            |> toImmutableArray

        let activePath = m.ActiveTabPath |> Option.defaultValue ""
        let activeTabOpt = m.ActiveTabPath |> Option.bind (fun p -> Map.tryFind p m.Tabs)
        let editorText = activeTabOpt |> Option.map _.BufferText |> Option.defaultValue ""

        let lines =
            editorText.Replace("\r\n", "\n").Split('\n')
            |> Array.mapi (fun idx rawLine -> SyntaxPaletteMapper.ClassifyLine(idx + 1, rawLine, palette))
            |> toImmutableArray

        let plan, errors =
            match activeTabOpt with
            | None -> DocumentPlan.Empty, []
            | Some _ -> describe m activePath editorText
        let diags = errors |> Seq.map (fun d -> $"Line {d.Line} · {d.Message}") |> toImmutableArray
        let incoming = activeTabOpt |> Option.bind _.PendingProposal |> Option.map _.AgentProposedText

        let templates =
            StarterTemplates.all
            |> List.map (fun tpl -> StarterTemplateItemView(tpl.Id, tpl.Title, tpl.SuggestedRelativePath, Source = tpl.Content))
            |> toImmutableArray

        StudioViewSnapshot(
            m.WorkspaceRoot,
            IpcTransport.describeEndpoint host.Endpoint,
            useDarkTheme,
            m.MinimizedAgentEditBadgeCount,
            projectBanner m,
            tabs,
            activePath,
            editorText,
            lines,
            diags,
            templates,
            projectSurface m.ActiveA2Ui,
            Plan = plan,
            Revision = m.RevisionCounter,
            BaseText = (activeTabOpt |> Option.map _.SavedText |> Option.defaultValue ""),
            HasProposal = incoming.IsSome,
            Proposal = (incoming |> Option.defaultValue ""),
            ResponsePreview = StudioState.responsePreview m
        )

    do
        host.ModelChanged.Add(fun updated ->
            notifyObservers (projectModel updated))

    interface IDartStudioBridge with
        member _.Highlighter = highlight
        member _.RunAsync(request) = performRun request

        member _.CurrentSnapshot = projectModel host.CurrentModel

        member _.SubscribeSnapshots(observer: Action<StudioViewSnapshot>) : IDisposable =
            lock gateObj (fun () -> observers.Add(observer))
            { new IDisposable with
                member _.Dispose() =
                    lock gateObj (fun () -> observers.Remove(observer) |> ignore) }

        member this.DispatchIntentAsync(intent: UiIntent) : Task =
            (task {
                match intent with
                | :? UiIntent.SelectDocument as sel ->
                    let! _ = host.DispatchAsync(SelectTab sel.RelativePath)
                    ()
                | :? UiIntent.EditActiveDocument as edit ->
                    if host.CurrentModel.ActiveTabPath = Some edit.Path then
                        let! _ = host.DispatchAsync(HumanEditedBuffer(edit.Path, edit.UpdatedText))
                        ()
                | :? UiIntent.SaveActiveDocument ->
                    let! _ = host.DispatchAsync(HumanSavedActiveTab)
                    ()
                | :? UiIntent.InstantiateTemplate as tpl ->
                    let! _ = host.DispatchAsync(ApplyStarterTemplate(tpl.TemplateId, ""))
                    ()
                | :? UiIntent.ConfirmApproval as approval ->
                    let current = host.CurrentModel
                    if current.ActiveTabPath <> Some tracePath || String.IsNullOrEmpty approval.Digest ||
                       reviewDigest current <> approval.Digest then invalidOp "The preview changed. Review it again."
                    let! result = host.SealSondeBundleAsync("sonde", Environment.UserName, expectedDigest = approval.Digest)
                    result |> Result.defaultWith invalidOp |> ignore
                | :? UiIntent.ResolveAgentConflict as res ->
                    let current = host.CurrentModel
                    let tab = current.Tabs[res.Path]
                    if current.ActiveTabPath <> Some res.Path || tab.BufferText <> res.Draft ||
                       (tab.PendingProposal |> Option.map _.AgentProposedText) <> Some res.Proposed then
                        invalidOp "Review the latest edit before resolving."
                    let! _ = host.DispatchAsync(ResolveAgentProposal(res.Path, res.AcceptAgentProposal))
                    ()
                | :? UiIntent.InvokeA2UiAction as act ->
                    let! _ = host.DispatchAsync(TriggerA2UiAction act.ActionId)
                    ()
                | :? UiIntent.ToggleTheme ->
                    useDarkTheme <- not useDarkTheme
                    notifyObservers (projectModel host.CurrentModel)
                | _ -> ()
            }) :> Task

        member _.NotifyWindowMinimizedAsync(isMinimized: bool) : Task =
            (task {
                let vis = if isMinimized then WindowMinimized else WindowOpen
                let! _ = host.DispatchAsync(SetWindowVisibility vis)
                ()
            }) :> Task

module Program =
    [<EntryPoint; STAThread>]
    let main (argv: string array) : int =
        let workspaceDir =
            if argv.Length > 0 && not (String.IsNullOrWhiteSpace argv[0]) then
                Path.GetFullPath(argv[0])
            else
                let sampleDir = Path.Combine(Directory.GetCurrentDirectory(), "samples", "reservation-workspace")
                if Directory.Exists sampleDir then sampleDir else Directory.GetCurrentDirectory()

        use httpClient = new HttpClient(new HttpClientHandler(AllowAutoRedirect = false))
        use host = (StudioRuntimeHost.StartAsync(workspaceDir, WindowOpen)).GetAwaiter().GetResult()
        let bridge = FSharpStudioBridge(host, httpClient) :> IDartStudioBridge

        AppBuilder
            .Configure(fun () -> new DartApp(bridge))
            .UsePlatformDetect()
            .WithInterFont()
            .StartWithClassicDesktopLifetime(argv)
