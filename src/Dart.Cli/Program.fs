namespace Dart.Cli

open System
open System.IO
open System.Net.Http
open System.Text.Json
open System.Threading
open Argu
open Dart.Core
open Dart.Engine

type ListArgs =
    | [<Mandatory; AltCommandLine("-w")>] Workspace of path: string

    interface IArgParserTemplate with
        member this.Usage =
            match this with
            | Workspace _ -> "Path to the DART workspace directory."

type CheckArgs =
    | [<Mandatory; AltCommandLine("-w")>] Workspace of path: string

    interface IArgParserTemplate with
        member this.Usage =
            match this with
            | Workspace _ -> "Path to the DART workspace directory."

type ContextArgs =
    | [<Mandatory; AltCommandLine("-w")>] Workspace of path: string

    interface IArgParserTemplate with
        member this.Usage =
            match this with
            | Workspace _ -> "Path to the DART workspace directory."

type UpsertArgs =
    | [<Mandatory; AltCommandLine("-w")>] Workspace of path: string
    | [<Mandatory; AltCommandLine("-p")>] Path of relativePath: string
    | [<Mandatory; AltCommandLine("-f")>] File of sourceFile: string
    | Expected_Digest of sha256: string

    interface IArgParserTemplate with
        member this.Usage =
            match this with
            | Workspace _ -> "Path to the DART workspace directory."
            | Path _ -> "Workspace-relative Markdown target (e.g. collections/orders.md or sonde/sonde.md)."
            | File _ -> "Input UTF-8 Markdown file to write."
            | Expected_Digest _ -> "Optional sha256:<64-hex> compare-and-swap precondition."

type TemplateArgs =
    | [<Mandatory; AltCommandLine("-w")>] Workspace of path: string
    | [<Mandatory>] Id of templateId: string
    | Out of relativePath: string

    interface IArgParserTemplate with
        member this.Usage =
            match this with
            | Workspace _ -> "Path to the DART workspace directory."
            | Id _ -> "Template ID (rest-idempotent-post | sonde-cross-layer-trace | graphql-query-check)."
            | Out _ -> "Optional workspace-relative output path."

type SealArgs =
    | [<Mandatory; AltCommandLine("-w")>] Workspace of path: string
    | Bundle of relativeDir: string
    | Operator of name: string

    interface IArgParserTemplate with
        member this.Usage =
            match this with
            | Workspace _ -> "Path to the DART workspace directory."
            | Bundle _ -> "Relative Sonde bundle directory (defaults to 'sonde')."
            | Operator _ -> "Operator identity recording approval."

type VerifySondeArgs =
    | [<Mandatory; AltCommandLine("-w")>] Workspace of path: string
    | Bundle of relativeDir: string
    | Vars_Json of json: string

    interface IArgParserTemplate with
        member this.Usage =
            match this with
            | Workspace _ -> "Path to the DART workspace directory."
            | Bundle _ -> "Relative Sonde bundle directory (defaults to 'sonde')."
            | Vars_Json _ -> "Public input bindings JSON object."

type RunArgs =
    | [<Mandatory; AltCommandLine("-w")>] Workspace of path: string
    | [<Mandatory>] Doc of relativePath: string
    | Vars_Json of json: string

    interface IArgParserTemplate with
        member this.Usage =
            match this with
            | Workspace _ -> "Path to the DART workspace directory."
            | Doc _ -> "Workspace-relative dart/v1 request or transaction file."
            | Vars_Json _ -> "Input bindings JSON object."

type McpArgs =
    | [<Mandatory; AltCommandLine("-w")>] Workspace of path: string

    interface IArgParserTemplate with
        member this.Usage =
            match this with
            | Workspace _ -> "Path to the DART workspace directory."

type CliCommand =
    | [<CliPrefix(CliPrefix.None)>] List of ParseResults<ListArgs>
    | [<CliPrefix(CliPrefix.None)>] Check of ParseResults<CheckArgs>
    | [<CliPrefix(CliPrefix.None)>] Context of ParseResults<ContextArgs>
    | [<CliPrefix(CliPrefix.None)>] Upsert of ParseResults<UpsertArgs>
    | [<CliPrefix(CliPrefix.None)>] Template of ParseResults<TemplateArgs>
    | [<CliPrefix(CliPrefix.None)>] Seal of ParseResults<SealArgs>
    | [<CliPrefix(CliPrefix.None); CustomCommandLine("verify-sonde")>] Verify_Sonde of ParseResults<VerifySondeArgs>
    | [<CliPrefix(CliPrefix.None)>] Run of ParseResults<RunArgs>
    | [<CliPrefix(CliPrefix.None)>] Mcp of ParseResults<McpArgs>

    interface IArgParserTemplate with
        member this.Usage =
            match this with
            | List _ -> "List collections, requests, sonde.md documents, and live desktop state."
            | Check _ -> "Validate dart/v1 and sonde/v3 grammar and read-only bundle separation."
            | Context _ -> "Inspect bidirectional human UI context, sealed bundles, and A2UI events."
            | Upsert _ -> "Create or update a document across open, minimized, or closed app states."
            | Template _ -> "Instantiate a built-in starter template into the workspace."
            | Seal _ -> "Record human operator approval for SONDE_BUNDLE_SHA256."
            | Verify_Sonde _ -> "Execute read-only verification on an operator-sealed Sonde SQLite bundle."
            | Run _ -> "Execute a dart/v1 API request or transaction chain."
            | Mcp _ -> "Start the bidirectional stdio MCP v2 server for terminal TUI AI agents."

module Program =
    let private parseJsonBindings (rawOpt: string option) : Result<Map<string, string>, string> =
        match rawOpt with
        | None -> Ok Map.empty
        | Some raw when String.IsNullOrWhiteSpace raw -> Ok Map.empty
        | Some raw ->
            try
                use doc = JsonDocument.Parse(raw)
                if doc.RootElement.ValueKind <> JsonValueKind.Object then
                    Error "--vars-json must be a JSON object."
                else
                    let m =
                        doc.RootElement.EnumerateObject()
                        |> Seq.map (fun p ->
                            let v =
                                match p.Value.ValueKind with
                                | JsonValueKind.String -> p.Value.GetString() |> Option.ofObj |> Option.defaultValue ""
                                | _ -> p.Value.GetRawText()
                            p.Name, v)
                        |> Map.ofSeq

                    Ok m
            with ex ->
                Error ex.Message

    [<EntryPoint>]
    let main (argv: string array) : int =
        let parser = ArgumentParser.Create<CliCommand>(programName = "dart")

        if argv.Length = 1 && (argv[0] = "--help" || argv[0] = "-h" || argv[0] = "help") then
            Console.WriteLine(parser.PrintUsage())
            0
        else
            try
                let parsed = parser.ParseCommandLine(inputs = argv, raiseOnUsage = true)

                match parsed.GetSubCommand() with
                | List sub ->
                    let ws = Path.GetFullPath(sub.GetResult ListArgs.Workspace)
                    let docs = WorkspaceCoordinator.listMarkdownDocuments ws
                    let ctx = (WorkspaceCoordinator.getWorkspaceContextDualPathAsync ws).GetAwaiter().GetResult()
                    Console.WriteLine($"workspace: {ws}")
                    Console.WriteLine($"windowState: {ctx.WindowState}")
                    for (rel, digest) in docs do
                        Console.WriteLine($"{DocumentDigest.value digest}  {rel}")
                    0

                | Check sub ->
                    let ws = Path.GetFullPath(sub.GetResult CheckArgs.Workspace)
                    let docs = WorkspaceCoordinator.listMarkdownDocuments ws
                    if docs.IsEmpty then
                        Console.Error.WriteLine("No collections/*.md or sonde/*.md documents found (Inconclusive).")
                        2
                    else
                        let mutable verdicts = []
                        for (rel, _) in docs do
                            let full = Path.Combine(ws, rel.Replace('/', Path.DirectorySeparatorChar))
                            let raw = File.ReadAllText(full)
                            match MarkdownFormat.parseDocument rel raw with
                            | Error diags ->
                                verdicts <- Fail :: verdicts
                                for d in diags do
                                    Console.Error.WriteLine($"{d.RelativePath}:{d.Line}: {d.Message}")
                            | Ok doc when doc.Kind = SondeTrace ->
                                let res = SondeBridge.checkSondeV3Markdown rel raw
                                verdicts <- res.Verdict :: verdicts
                                for d in res.Diagnostics do
                                    Console.Error.WriteLine(d.Message)
                                if res.Verdict = Pass then
                                    Console.WriteLine($"PASS  {rel} ({res.ProbeIds.Length} probes)")
                            | Ok doc ->
                                verdicts <- Pass :: verdicts
                                Console.WriteLine($"PASS  {rel} ({doc.Steps.Length} steps)")

                        let agg = AssayVerdict.combineMany verdicts
                        AssayVerdict.exitCode agg

                | Context sub ->
                    let ws = Path.GetFullPath(sub.GetResult ContextArgs.Workspace)
                    let ctx = (WorkspaceCoordinator.getWorkspaceContextDualPathAsync ws).GetAwaiter().GetResult()
                    Console.WriteLine(IpcTransport.serializeResponse ctx)
                    if ctx.Ok then 0 else 3

                | Upsert sub ->
                    let ws = Path.GetFullPath(sub.GetResult UpsertArgs.Workspace)
                    let rel = sub.GetResult UpsertArgs.Path
                    let src = sub.GetResult UpsertArgs.File
                    let expOpt = sub.TryGetResult UpsertArgs.Expected_Digest
                    if not (File.Exists src) then
                        Console.Error.WriteLine($"Input file '{src}' does not exist.")
                        64
                    else
                        let content = File.ReadAllText(src)
                        let res =
                            (WorkspaceCoordinator.upsertDocumentDualPathAsync ws rel content expOpt AgentCli)
                                .GetAwaiter()
                                .GetResult()

                        match res with
                        | Error err ->
                            Console.Error.WriteLine(SondeBridge.scrubText [] err)
                            1
                        | Ok receipt ->
                            Console.WriteLine(
                                $"{receipt.TransportPath} ({receipt.AppliedMode}) -> {receipt.RelativePath} [{DocumentDigest.value receipt.Digest}]"
                            )
                            0

                | Template sub ->
                    let ws = Path.GetFullPath(sub.GetResult TemplateArgs.Workspace)
                    let tplId = sub.GetResult TemplateArgs.Id
                    match StarterTemplates.tryFind tplId with
                    | None ->
                        Console.Error.WriteLine($"Unknown template '{tplId}'.")
                        64
                    | Some tpl ->
                        let outRel = sub.TryGetResult TemplateArgs.Out |> Option.defaultValue tpl.SuggestedRelativePath
                        let res =
                            (WorkspaceCoordinator.upsertDocumentDualPathAsync ws outRel tpl.Content None AgentCli)
                                .GetAwaiter()
                                .GetResult()

                        match res with
                        | Error err ->
                            Console.Error.WriteLine(SondeBridge.scrubText [] err)
                            1
                        | Ok receipt ->
                            Console.WriteLine($"Applied '{tpl.Id}' -> {receipt.RelativePath} ({DocumentDigest.value receipt.Digest})")
                            0

                | Seal sub ->
                    let ws = Path.GetFullPath(sub.GetResult SealArgs.Workspace)
                    let bundleDir = sub.TryGetResult SealArgs.Bundle |> Option.defaultValue "sonde"
                    let operatorName = sub.TryGetResult SealArgs.Operator |> Option.defaultValue Environment.UserName
                    let fullBundle = Path.Combine(ws, bundleDir)
                    match SondeBridge.computeBundleDigest fullBundle with
                    | Error err ->
                        Console.Error.WriteLine(err)
                        1
                    | Ok digest ->
                        let journal = (JournalStore.InitializeAsync ws).GetAwaiter().GetResult()
                        let approval =
                            { BundleRelativeDir = bundleDir.Replace('\\', '/').Trim('/')
                              BundleDigest = digest
                              ApprovedBy = operatorName
                              ApprovedAtIso = DateTimeOffset.UtcNow.ToString("O") }
                        (journal.UpsertBundleSealAsync approval).GetAwaiter().GetResult()

                        match WorkspaceId.fromCanonicalPath ws with
                        | Ok wsId ->
                            let ep = IpcTransport.resolveEndpoint wsId
                            let _ =
                                (IpcTransport.trySendAsync ep (IpcSealSondeBundle(bundleDir, operatorName)) 200)
                                    .GetAwaiter()
                                    .GetResult()
                            ()
                        | Error _ -> ()

                        Console.WriteLine($"Sealed {bundleDir} -> {DocumentDigest.value digest} (operator={operatorName})")
                        0

                | Verify_Sonde sub ->
                    let ws = Path.GetFullPath(sub.GetResult VerifySondeArgs.Workspace)
                    let bundleDir = sub.TryGetResult VerifySondeArgs.Bundle |> Option.defaultValue "sonde"
                    match parseJsonBindings (sub.TryGetResult VerifySondeArgs.Vars_Json) with
                    | Error err ->
                        Console.Error.WriteLine(err)
                        64
                    | Ok vars ->
                        let journal = (JournalStore.InitializeAsync ws).GetAwaiter().GetResult()
                        let seals = (journal.LoadAllBundleSealsAsync()).GetAwaiter().GetResult()
                        let normDir = bundleDir.Replace('\\', '/').Trim('/')
                        let report =
                            (SondeBridge.verifySealedSqliteBundleAsync ws normDir (Map.tryFind normDir seals) vars)
                                .GetAwaiter()
                                .GetResult()

                        Console.WriteLine($"Verdict: {AssayVerdict.label report.Verdict} | Digest: {DocumentDigest.value report.BundleDigest}")
                        Console.WriteLine(report.LineageSummary)
                        Console.WriteLine(report.DriftSummary)
                        AssayVerdict.exitCode report.Verdict

                | Run sub ->
                    let ws = Path.GetFullPath(sub.GetResult RunArgs.Workspace)
                    let docRel = sub.GetResult RunArgs.Doc
                    match parseJsonBindings (sub.TryGetResult RunArgs.Vars_Json) with
                    | Error err ->
                        Console.Error.WriteLine(err)
                        64
                    | Ok vars ->
                        let fullDoc = Path.Combine(ws, docRel.Replace('/', Path.DirectorySeparatorChar))
                        if not (File.Exists fullDoc) then
                            Console.Error.WriteLine($"Document '{docRel}' does not exist.")
                            64
                        else
                            let raw = File.ReadAllText(fullDoc)
                            match MarkdownFormat.parseDocument docRel raw with
                            | Error diags ->
                                for d in diags do
                                    Console.Error.WriteLine($"{d.RelativePath}:{d.Line}: {d.Message}")
                                1
                            | Ok doc ->
                                use client = new HttpClient()
                                let execRes =
                                    (HttpTransactionRunner.executeAsync client LocalSandbox vars doc CancellationToken.None)
                                        .GetAwaiter()
                                        .GetResult()

                                match execRes with
                                | Error diags ->
                                    for d in diags do
                                        Console.Error.WriteLine($"{d.RelativePath}:{d.Line}: {d.Message}")
                                    1
                                | Ok receipt ->
                                    Console.WriteLine($"Verdict: {AssayVerdict.label receipt.Verdict} | Digest: {DocumentDigest.value receipt.DocumentDigest}")
                                    for s in receipt.Steps do
                                        Console.WriteLine($"  [{s.StepId}] {s.Verb} {s.RedactedUrl} -> {s.StatusCode} ({s.ElapsedMs} ms)")
                                    AssayVerdict.exitCode receipt.Verdict

                | Mcp sub ->
                    let ws = Path.GetFullPath(sub.GetResult McpArgs.Workspace)
                    (McpServer.runStdioLoopAsync ws CancellationToken.None).GetAwaiter().GetResult()

            with
            | :? ArguParseException as ex ->
                if ex.ErrorCode = ErrorCode.HelpText then
                    Console.WriteLine(ex.Message)
                    0
                else
                    Console.Error.WriteLine(ex.Message)
                    64
            | ex ->
                Console.Error.WriteLine(SondeBridge.scrubText [] ex.Message)
                3
