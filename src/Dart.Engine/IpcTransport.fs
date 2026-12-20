namespace Dart.Engine

open System
open System.IO
open System.IO.Pipes
open System.Net.Sockets
open System.Runtime.InteropServices
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Dart.Core

type IpcEndpoint =
    | UnixSocketEndpoint of socketFilePath: string
    | WindowsNamedPipeEndpoint of pipeName: string

type IpcCommand =
    | IpcPing
    | IpcUpsertDocument of relativePath: string * content: string * expectedDigest: string option * actor: ActorOrigin
    | IpcGetContext
    | IpcSetVisibility of AppWindowVisibility
    | IpcSealSondeBundle of bundleDir: string * operatorName: string
    | IpcResolveProposal of relativePath: string * acceptAgent: bool
    | IpcTriggerA2UiAction of actionId: string

type IpcResponse =
    { Ok: bool
      AppliedMode: string
      Digest: string
      WindowState: string
      ActiveDocument: string
      LastA2UiAction: string
      MinimizedBadges: int
      SealedBundlesJson: string
      A2UiSurfaceJson: string
      ErrorMessage: string }

[<RequireQualifiedAccess>]
module IpcTransport =
    let resolveEndpoint (workspaceId: WorkspaceId) : IpcEndpoint =
        let shortId = WorkspaceId.value workspaceId
        if RuntimeInformation.IsOSPlatform(OSPlatform.Windows) then
            WindowsNamedPipeEndpoint $"canonflow-dart-{shortId}"
        else
            let runtimeBase =
                let xdg = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR")
                if not (String.IsNullOrWhiteSpace xdg) && Directory.Exists xdg then
                    Path.Combine(xdg, "canonflow")
                else
                    let user = Environment.UserName
                    Path.Combine(Path.GetTempPath(), $"canonflow-{user}")

            UnixSocketEndpoint(Path.Combine(runtimeBase, $"dart-{shortId}.sock"))

    let describeEndpoint (endpoint: IpcEndpoint) : string =
        match endpoint with
        | UnixSocketEndpoint path -> $"unix://{path}"
        | WindowsNamedPipeEndpoint name -> $"pipe://\\\\.\\pipe\\{name}"

    let private ensureRestrictedUnixDirectory (dirPath: string) =
        if not (Directory.Exists dirPath) then
            Directory.CreateDirectory(dirPath) |> ignore

        if not (RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) then
            try
                File.SetUnixFileMode(
                    dirPath,
                    UnixFileMode.UserRead ||| UnixFileMode.UserWrite ||| UnixFileMode.UserExecute
                )
            with _ ->
                ()

    let private lockUnixSocketPermissions (socketPath: string) =
        if not (RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) && File.Exists socketPath then
            try
                File.SetUnixFileMode(socketPath, UnixFileMode.UserRead ||| UnixFileMode.UserWrite)
            with _ ->
                ()

    let serializeCommand (cmd: IpcCommand) : string =
        use ms = new MemoryStream()
        use w = new Utf8JsonWriter(ms)
        w.WriteStartObject()

        match cmd with
        | IpcPing -> w.WriteString("op", "ping")
        | IpcGetContext -> w.WriteString("op", "get_context")
        | IpcUpsertDocument(relPath, content, expectedOpt, actor) ->
            w.WriteString("op", "upsert_document")
            w.WriteString("relativePath", relPath)
            w.WriteString("content", content)
            match expectedOpt with
            | Some exp -> w.WriteString("expectedDigest", exp)
            | None -> w.WriteNull("expectedDigest")
            w.WriteString("actor", ActorOrigin.badge actor)
        | IpcSetVisibility vis ->
            w.WriteString("op", "set_visibility")
            let vStr =
                match vis with
                | WindowOpen -> "open"
                | WindowMinimized -> "minimized"
                | WindowClosed -> "closed"
            w.WriteString("visibility", vStr)
        | IpcSealSondeBundle(bundleDir, opName) ->
            w.WriteString("op", "seal_bundle")
            w.WriteString("bundleDir", bundleDir)
            w.WriteString("operatorName", opName)
        | IpcResolveProposal(relPath, acceptAgent) ->
            w.WriteString("op", "resolve_proposal")
            w.WriteString("relativePath", relPath)
            w.WriteBoolean("acceptAgent", acceptAgent)
        | IpcTriggerA2UiAction actionId ->
            w.WriteString("op", "trigger_a2ui_action")
            w.WriteString("actionId", actionId)

        w.WriteEndObject()
        w.Flush()
        Encoding.UTF8.GetString(ms.ToArray())

    let deserializeCommand (jsonLine: string) : Result<IpcCommand, string> =
        try
            use doc = JsonDocument.Parse(jsonLine)
            let root = doc.RootElement
            let op = root.GetProperty("op").GetString() |> Option.ofObj |> Option.defaultValue ""

            let parseActor (raw: string) =
                if raw = "HUMAN_GUI" then HumanGui
                elif raw = "AGENT_CLI" then AgentCli
                elif raw = "FS_WATCHER" then FilesystemWatcher
                elif raw.StartsWith("AGENT_MCP:", StringComparison.Ordinal) then AgentMcp(raw.Substring(10))
                else AgentMcp "terminal-tui"

            match op with
            | "ping" -> Ok IpcPing
            | "get_context" -> Ok IpcGetContext
            | "upsert_document" ->
                let relPath = root.GetProperty("relativePath").GetString() |> Option.ofObj |> Option.defaultValue ""
                let content = root.GetProperty("content").GetString() |> Option.ofObj |> Option.defaultValue ""
                let expectedOpt =
                    let mutable prop = Unchecked.defaultof<JsonElement>
                    if root.TryGetProperty("expectedDigest", &prop) && prop.ValueKind = JsonValueKind.String then
                        prop.GetString() |> Option.ofObj
                    else
                        None
                let actorRaw = root.GetProperty("actor").GetString() |> Option.ofObj |> Option.defaultValue "AGENT_MCP"
                Ok(IpcUpsertDocument(relPath, content, expectedOpt, parseActor actorRaw))
            | "set_visibility" ->
                let v = root.GetProperty("visibility").GetString() |> Option.ofObj |> Option.defaultValue "open"
                let vis =
                    match v with
                    | "minimized" -> WindowMinimized
                    | "closed" -> WindowClosed
                    | _ -> WindowOpen
                Ok(IpcSetVisibility vis)
            | "seal_bundle" ->
                let dir = root.GetProperty("bundleDir").GetString() |> Option.ofObj |> Option.defaultValue "sonde"
                let opName = root.GetProperty("operatorName").GetString() |> Option.ofObj |> Option.defaultValue "operator"
                Ok(IpcSealSondeBundle(dir, opName))
            | "resolve_proposal" ->
                let rel = root.GetProperty("relativePath").GetString() |> Option.ofObj |> Option.defaultValue ""
                let acc = root.GetProperty("acceptAgent").GetBoolean()
                Ok(IpcResolveProposal(rel, acc))
            | "trigger_a2ui_action" ->
                let act = root.GetProperty("actionId").GetString() |> Option.ofObj |> Option.defaultValue ""
                Ok(IpcTriggerA2UiAction act)
            | other -> Error $"Unknown IPC command '{other}'."
        with ex ->
            Error ex.Message

    let serializeResponse (resp: IpcResponse) : string =
        use ms = new MemoryStream()
        use w = new Utf8JsonWriter(ms)
        w.WriteStartObject()
        w.WriteBoolean("ok", resp.Ok)
        w.WriteString("appliedMode", resp.AppliedMode)
        w.WriteString("digest", resp.Digest)
        w.WriteString("windowState", resp.WindowState)
        w.WriteString("activeDocument", resp.ActiveDocument)
        w.WriteString("lastA2UiAction", resp.LastA2UiAction)
        w.WriteNumber("minimizedBadges", resp.MinimizedBadges)
        w.WriteString("sealedBundlesJson", resp.SealedBundlesJson)
        w.WriteString("a2UiSurfaceJson", resp.A2UiSurfaceJson)
        w.WriteString("errorMessage", resp.ErrorMessage)
        w.WriteEndObject()
        w.Flush()
        Encoding.UTF8.GetString(ms.ToArray())

    let deserializeResponse (jsonLine: string) : Result<IpcResponse, string> =
        try
            use doc = JsonDocument.Parse(jsonLine)
            let r = doc.RootElement
            let str (name: string) =
                let mutable p = Unchecked.defaultof<JsonElement>
                if r.TryGetProperty(name, &p) && p.ValueKind = JsonValueKind.String then
                    p.GetString() |> Option.ofObj |> Option.defaultValue ""
                else
                    ""

            Ok
                { Ok = r.GetProperty("ok").GetBoolean()
                  AppliedMode = str "appliedMode"
                  Digest = str "digest"
                  WindowState = str "windowState"
                  ActiveDocument = str "activeDocument"
                  LastA2UiAction = str "lastA2UiAction"
                  MinimizedBadges = r.GetProperty("minimizedBadges").GetInt32()
                  SealedBundlesJson = str "sealedBundlesJson"
                  A2UiSurfaceJson = str "a2UiSurfaceJson"
                  ErrorMessage = str "errorMessage" }
        with ex ->
            Error ex.Message

    /// Attempts a fast local connection (`timeoutMs`) to a running DART app instance.
    /// Returns `None` when the desktop app is closed.
    let trySendAsync (endpoint: IpcEndpoint) (cmd: IpcCommand) (timeoutMs: int) : Task<IpcResponse option> =
        task {
            let payloadLine = serializeCommand cmd + "\n"
            use cts = new CancellationTokenSource(timeoutMs)

            match endpoint with
            | UnixSocketEndpoint socketPath ->
                if not (File.Exists socketPath) then
                    return None
                else
                    try
                        use sock = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified)
                        do! sock.ConnectAsync(UnixDomainSocketEndPoint(socketPath), cts.Token)
                        use netStream = new NetworkStream(sock, ownsSocket = false)
                        use writer = new StreamWriter(netStream, UTF8Encoding(false), 4096, leaveOpen = true)
                        use reader = new StreamReader(netStream, Encoding.UTF8, false, 4096, leaveOpen = true)
                        do! writer.WriteAsync(payloadLine)
                        do! writer.FlushAsync(cts.Token)
                        let! replyLine = reader.ReadLineAsync(cts.Token)
                        if String.IsNullOrWhiteSpace replyLine then
                            return None
                        else
                            match deserializeResponse replyLine with
                            | Ok r -> return Some r
                            | Error _ -> return None
                    with _ ->
                        return None

            | WindowsNamedPipeEndpoint pipeName ->
                try
                    use client =
                        new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous ||| PipeOptions.CurrentUserOnly)

                    do! client.ConnectAsync(timeoutMs, cts.Token)
                    use writer = new StreamWriter(client, UTF8Encoding(false), 4096, leaveOpen = true)
                    use reader = new StreamReader(client, Encoding.UTF8, false, 4096, leaveOpen = true)
                    do! writer.WriteAsync(payloadLine)
                    do! writer.FlushAsync(cts.Token)
                    let! replyLine = reader.ReadLineAsync(cts.Token)
                    if String.IsNullOrWhiteSpace replyLine then
                        return None
                    else
                        match deserializeResponse replyLine with
                        | Ok r -> return Some r
                        | Error _ -> return None
                with _ ->
                    return None
        }

    /// Starts the local Unix Domain Socket (`0700`/`0600`) or Windows `CurrentUserOnly` Named Pipe listener
    /// for an open or minimized DART application instance.
    let startServer
        (endpoint: IpcEndpoint)
        (handler: IpcCommand -> Task<IpcResponse>)
        : IDisposable =
        let cts = new CancellationTokenSource()

        let handleStreamAsync (stream: Stream) =
            task {
                use reader = new StreamReader(stream, Encoding.UTF8, false, 4096, leaveOpen = true)
                use writer = new StreamWriter(stream, UTF8Encoding(false), 4096, leaveOpen = true)
                let! line = reader.ReadLineAsync(cts.Token)
                if not (String.IsNullOrWhiteSpace line) then
                    let! response =
                        match deserializeCommand line with
                        | Ok cmd -> handler cmd
                        | Error err ->
                            Task.FromResult
                                { Ok = false
                                  AppliedMode = "decode_error"
                                  Digest = ""
                                  WindowState = ""
                                  ActiveDocument = ""
                                  LastA2UiAction = ""
                                  MinimizedBadges = 0
                                  SealedBundlesJson = "{}"
                                  A2UiSurfaceJson = "[]"
                                  ErrorMessage = err }

                    do! writer.WriteLineAsync(serializeResponse response)
                    do! writer.FlushAsync(cts.Token)
            }

        match endpoint with
        | UnixSocketEndpoint socketPath ->
            let dir = Path.GetDirectoryName(socketPath) |> Option.ofObj |> Option.defaultValue (Path.GetTempPath())
            ensureRestrictedUnixDirectory dir
            if File.Exists socketPath then
                try File.Delete socketPath with _ -> ()

            let listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified)
            listener.Bind(UnixDomainSocketEndPoint(socketPath))
            lockUnixSocketPermissions socketPath
            listener.Listen(16)

            let _acceptLoop =
                Task.Run(fun () ->
                    (task {
                        while not cts.IsCancellationRequested do
                            try
                                let! clientSock = listener.AcceptAsync(cts.Token)
                                let _ =
                                    Task.Run(fun () ->
                                        (task {
                                            use s = clientSock
                                            use ns = new NetworkStream(s, ownsSocket = false)
                                            try
                                                do! handleStreamAsync ns
                                            with _ ->
                                                ()
                                        }) :> Task)
                                ()
                            with _ ->
                                ()
                    }) :> Task)

            { new IDisposable with
                member _.Dispose() =
                    cts.Cancel()
                    try listener.Dispose() with _ -> ()
                    if File.Exists socketPath then
                        try File.Delete socketPath with _ -> ()
                    cts.Dispose() }

        | WindowsNamedPipeEndpoint pipeName ->
            let _pipeLoop =
                Task.Run(fun () ->
                    (task {
                        while not cts.IsCancellationRequested do
                            try
                                use server =
                                    new NamedPipeServerStream(
                                        pipeName,
                                        PipeDirection.InOut,
                                        NamedPipeServerStream.MaxAllowedServerInstances,
                                        PipeTransmissionMode.Byte,
                                        PipeOptions.Asynchronous ||| PipeOptions.CurrentUserOnly
                                    )

                                do! server.WaitForConnectionAsync(cts.Token)
                                do! handleStreamAsync server
                            with _ ->
                                ()
                    }) :> Task)

            { new IDisposable with
                member _.Dispose() =
                    cts.Cancel()
                    cts.Dispose() }
