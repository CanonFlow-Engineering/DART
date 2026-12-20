namespace Dart.Engine

open System
open System.Diagnostics
open System.Globalization
open System.IO
open System.Net.Http
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Dart.Core

[<RequireQualifiedAccess>]
module HttpTransactionRunner =
    /// Evaluates simple deterministic JSONPath queries (`$.a.b`, `$.items[0].sku`) over a JsonElement.
    let trySelectJsonPath (jsonPath: string) (root: JsonElement) : string option =
        if String.IsNullOrWhiteSpace jsonPath || not (jsonPath.StartsWith("$", StringComparison.Ordinal)) then
            None
        else
            let trimmed = jsonPath.Substring(1).TrimStart('.')
            if String.IsNullOrEmpty trimmed then
                Some(root.GetRawText())
            else
                let segments = trimmed.Split('.', StringSplitOptions.RemoveEmptyEntries)
                let mutable currentOpt = Some root

                for seg in segments do
                    match currentOpt with
                    | None -> ()
                    | Some current ->
                        let bracketIdx = seg.IndexOf('[')
                        if bracketIdx < 0 then
                            if current.ValueKind = JsonValueKind.Object then
                                let mutable prop = Unchecked.defaultof<JsonElement>
                                if current.TryGetProperty(seg, &prop) then
                                    currentOpt <- Some prop
                                else
                                    currentOpt <- None
                            else
                                currentOpt <- None
                        else
                            let propName = seg.Substring(0, bracketIdx)
                            let closeIdx = seg.IndexOf(']', bracketIdx + 1)
                            let idxStr =
                                if closeIdx > bracketIdx + 1 then
                                    seg.Substring(bracketIdx + 1, closeIdx - bracketIdx - 1)
                                else
                                    ""

                            let arrElemOpt =
                                if String.IsNullOrEmpty propName then
                                    Some current
                                elif current.ValueKind = JsonValueKind.Object then
                                    let mutable p = Unchecked.defaultof<JsonElement>
                                    if current.TryGetProperty(propName, &p) then Some p else None
                                else
                                    None

                            match arrElemOpt, Int32.TryParse(idxStr, NumberStyles.Integer, CultureInfo.InvariantCulture) with
                            | Some arr, (true, arrIdx) when arr.ValueKind = JsonValueKind.Array && arrIdx >= 0 && arrIdx < arr.GetArrayLength() ->
                                currentOpt <- Some(arr[arrIdx])
                            | _ -> currentOpt <- None

                currentOpt
                |> Option.bind (fun el ->
                    match el.ValueKind with
                    | JsonValueKind.Null
                    | JsonValueKind.Undefined -> None
                    | JsonValueKind.String -> Some(el.GetString() |> Option.ofObj |> Option.defaultValue "")
                    | JsonValueKind.True -> Some "true"
                    | JsonValueKind.False -> Some "false"
                    | _ -> Some(el.GetRawText()))

    let private resolveSelector
        (statusCode: int)
        (headers: Map<string, string>)
        (jsonDocOpt: JsonDocument option)
        (selector: CaptureSelector)
        : string option =
        match selector with
        | StatusSelector -> Some(string statusCode)
        | HeaderSelector name ->
            headers
            |> Map.tryPick (fun k v ->
                if String.Equals(k, name, StringComparison.OrdinalIgnoreCase) then Some v else None)
        | JsonPathSelector path ->
            jsonDocOpt |> Option.bind (fun doc -> trySelectJsonPath path doc.RootElement)

    let private checkShapeToken (token: string) (actual: string) : bool =
        match token.ToLowerInvariant() with
        | "#notnull"
        | "#present"
        | "#string" -> not (String.IsNullOrEmpty actual)
        | "#uuid" ->
            let mutable g = Guid.Empty
            Guid.TryParse(actual, &g)
        | "#int" ->
            let mutable n = 0L
            Int64.TryParse(actual, NumberStyles.Integer, CultureInfo.InvariantCulture, &n)
        | "#decimal"
        | "#number" ->
            let mutable d = 0M
            Decimal.TryParse(actual, NumberStyles.Number, CultureInfo.InvariantCulture, &d)
        | "#bool" ->
            actual = "true" || actual = "false"
        | _ -> false

    let private evaluateAssertion
        (bindings: Map<string, string>)
        (statusCode: int)
        (headers: Map<string, string>)
        (jsonDocOpt: JsonDocument option)
        (rule: AssertRule)
        : string option =
        match rule with
        | AssertExists selector ->
            match resolveSelector statusCode headers jsonDocOpt selector with
            | Some _ -> None
            | None -> Some $"Expected {selector} to exist, but value was absent."
        | AssertCompare(selector, kind, op, expected) ->
            match resolveSelector statusCode headers jsonDocOpt selector with
            | None -> Some $"Selector {selector} was absent during comparison."
            | Some actualRaw ->
                match expected with
                | ShapeToken tok ->
                    if checkShapeToken tok actualRaw then None
                    else Some $"Value '{actualRaw}' failed shape assertion {tok}."
                | _ ->
                    let expectedRawRes =
                        match expected with
                        | LiteralText s -> Ok s
                        | LiteralInt i -> Ok(string i)
                        | LiteralDecimal d -> Ok(d.ToString(CultureInfo.InvariantCulture))
                        | LiteralBool b -> Ok(if b then "true" else "false")
                        | TemplateRef key ->
                            match Map.tryFind key bindings with
                            | Some v -> Ok v
                            | None -> Error $"Unbound placeholder '{{{{{key}}}}}' in assertion."
                        | ShapeToken t -> Ok t

                    match expectedRawRes with
                    | Error msg -> Some msg
                    | Ok expRaw ->
                        let compareResult =
                            match kind with
                            | IntValue ->
                                match
                                    Int64.TryParse(actualRaw, NumberStyles.Integer, CultureInfo.InvariantCulture),
                                    Int64.TryParse(expRaw, NumberStyles.Integer, CultureInfo.InvariantCulture)
                                with
                                | (true, a), (true, b) -> Ok(compare a b)
                                | _ -> Error $"Expected integer comparison, observed '{actualRaw}' vs '{expRaw}'."
                            | DecimalValue ->
                                match
                                    Decimal.TryParse(actualRaw, NumberStyles.Number, CultureInfo.InvariantCulture),
                                    Decimal.TryParse(expRaw, NumberStyles.Number, CultureInfo.InvariantCulture)
                                with
                                | (true, a), (true, b) -> Ok(compare a b)
                                | _ -> Error $"Expected decimal comparison, observed '{actualRaw}' vs '{expRaw}'."
                            | BoolValue
                            | TextValue -> Ok(String.CompareOrdinal(actualRaw, expRaw))

                        match compareResult with
                        | Error err -> Some err
                        | Ok cmp ->
                            let passed =
                                match op with
                                | Eq -> cmp = 0
                                | Neq -> cmp <> 0
                                | Gt -> cmp > 0
                                | Gte -> cmp >= 0
                                | Lt -> cmp < 0
                                | Lte -> cmp <= 0

                            if passed then
                                None
                            else
                                Some $"Assertion failed for {selector}: observed '{actualRaw}' vs expected '{expRaw}'."

    /// Executes a `DartDocument` transaction chain with strict timeout, max_bytes cap, secret scrubbing, and preflight checks.
    let executeAsync
        (httpClient: HttpClient)
        (environment: EnvironmentTier)
        (initialBindings: Map<string, string>)
        (doc: DartDocument)
        (outerCt: CancellationToken)
        : Task<Result<TransactionRunReceipt, DocumentDiagnostic list>> =
        task {
            match MarkdownFormat.checkEnvironmentPreflight environment doc with
            | Error diags -> return Error diags
            | Ok() ->
                let knownSecrets =
                    initialBindings
                    |> Seq.choose (fun kv ->
                        if Templates.isSecretKey kv.Key && not (String.IsNullOrWhiteSpace kv.Value) then
                            Some kv.Value
                        else
                            None)
                    |> Seq.toList

                let mutable bindings = initialBindings
                let stepReceipts = ResizeArray<StepExecutionReceipt>()
                let mutable aborted = false

                for step in doc.Steps do
                    if not aborted then
                        let redactedUrl =
                            Templates.expandRedacted bindings step.UrlTemplate
                            |> SondeBridge.scrubText knownSecrets

                        match Templates.expandStrict bindings step.UrlTemplate with
                        | Error missing ->
                            stepReceipts.Add
                                { StepId = step.StepId
                                  Verb = HttpVerb.toString step.Verb
                                  RedactedUrl = redactedUrl
                                  StatusCode = 0
                                  ElapsedMs = 0L
                                  ResponseBytes = 0
                                  ResponseHeaders = ""
                                  RedactedBodyPreview = ""
                                  CapturedValues = Map.empty
                                  AssertionFailures = [ "Missing input bindings: " + String.concat ", " missing ]
                                  Verdict = Inconclusive }

                            aborted <- true
                        | Ok liveUrl ->
                            use stepCts = CancellationTokenSource.CreateLinkedTokenSource(outerCt)
                            stepCts.CancelAfter(TimeSpan.FromMilliseconds(float step.Options.TimeoutMs))
                            let sw = Stopwatch.StartNew()

                            try
                                use req = new HttpRequestMessage(HttpMethod(HttpVerb.toString step.Verb), liveUrl)

                                let mutable contentTypeHeader = "application/json"
                                for (hName, hValTpl) in step.Headers do
                                    let expandedHeader =
                                        match Templates.expandStrict bindings hValTpl with
                                        | Ok v -> v
                                        | Error _ -> invalidOp "Missing header binding. Request stopped."

                                    if String.Equals(hName, "Content-Type", StringComparison.OrdinalIgnoreCase) then
                                        contentTypeHeader <- expandedHeader
                                    else
                                        req.Headers.TryAddWithoutValidation(hName, expandedHeader) |> ignore

                                match step.BodyTemplate with
                                | None -> ()
                                | Some bodyTpl ->
                                    let bodyPayload =
                                        match Templates.expandStrict bindings bodyTpl with
                                        | Ok b -> b
                                        | Error _ -> invalidOp "Missing body binding. Request stopped."

                                    req.Content <- new StringContent(bodyPayload, Encoding.UTF8, contentTypeHeader)

                                use! resp =
                                    httpClient.SendAsync(
                                        req,
                                        HttpCompletionOption.ResponseHeadersRead,
                                        stepCts.Token
                                    )

                                use! bodyStream = resp.Content.ReadAsStreamAsync(stepCts.Token)
                                let limit = step.Options.MaxBytes
                                let buffer = Array.zeroCreate<byte> (min (limit + 1) 65536)
                                use ms = new MemoryStream()
                                let mutable keepReading = true
                                let mutable exceededLimit = false

                                while keepReading do
                                    let! readCount = bodyStream.ReadAsync(buffer.AsMemory(0, buffer.Length), stepCts.Token)
                                    if readCount = 0 then
                                        keepReading <- false
                                    else
                                        if ms.Length + int64 readCount > int64 limit then
                                            let allowed = int (int64 limit - ms.Length)
                                            if allowed > 0 then
                                                ms.Write(buffer, 0, allowed)
                                            exceededLimit <- true
                                            keepReading <- false
                                        else
                                            ms.Write(buffer, 0, readCount)

                                sw.Stop()

                                if exceededLimit then
                                    stepReceipts.Add
                                        { StepId = step.StepId
                                          Verb = HttpVerb.toString step.Verb
                                          RedactedUrl = redactedUrl
                                          StatusCode = int resp.StatusCode
                                          ElapsedMs = sw.ElapsedMilliseconds
                                          ResponseBytes = int ms.Length
                                          ResponseHeaders = ""
                                          RedactedBodyPreview = "[TRUNCATED: exceeded step max_bytes budget]"
                                          CapturedValues = Map.empty
                                          AssertionFailures = [ $"Response exceeded max_bytes ({limit})." ]
                                          Verdict = ToolFailure }

                                    aborted <- true
                                else
                                    let rawBody = Encoding.UTF8.GetString(ms.ToArray())
                                    let cleanPreview = SondeBridge.scrubText knownSecrets rawBody

                                    let respHeaders =
                                        seq {
                                            for h in resp.Headers do
                                                yield h.Key, String.concat "," h.Value
                                            for h in resp.Content.Headers do
                                                yield h.Key, String.concat "," h.Value
                                        }
                                        |> Map.ofSeq

                                    let jsonDocOpt =
                                        if String.IsNullOrWhiteSpace rawBody then
                                            None
                                        else
                                            try
                                                Some(JsonDocument.Parse(rawBody))
                                            with _ ->
                                                None

                                    try
                                        let mutable stepCaptures = Map.empty<string, string>
                                        for cap in step.Captures do
                                            match resolveSelector (int resp.StatusCode) respHeaders jsonDocOpt cap.Selector with
                                            | Some capturedVal ->
                                                let qualifiedKey = $"{step.StepId}.{cap.Name}"
                                                stepCaptures <- Map.add cap.Name capturedVal stepCaptures
                                                bindings <- Map.add qualifiedKey capturedVal bindings
                                                if not (Map.containsKey cap.Name bindings) then
                                                    bindings <- Map.add cap.Name capturedVal bindings
                                            | None -> ()

                                        let failures =
                                            step.Asserts
                                            |> List.choose (evaluateAssertion bindings (int resp.StatusCode) respHeaders jsonDocOpt)

                                        let stepVerdict =
                                            if failures.IsEmpty then Pass else Fail

                                        if stepVerdict <> Pass then
                                            aborted <- true

                                        stepReceipts.Add
                                            { StepId = step.StepId
                                              Verb = HttpVerb.toString step.Verb
                                              RedactedUrl = redactedUrl
                                              StatusCode = int resp.StatusCode
                                              ElapsedMs = sw.ElapsedMilliseconds
                                              ResponseBytes = int ms.Length
                                              ResponseHeaders =
                                                respHeaders |> Map.toList
                                                |> List.choose (fun (key, value) ->
                                                    match key.ToLowerInvariant() with
                                                    | "content-type" | "content-length" | "date" | "content-encoding" ->
                                                        Some(SondeBridge.scrubText knownSecrets $"{key}: {value}")
                                                    | _ -> None)
                                                |> String.concat "\n"
                                              RedactedBodyPreview = cleanPreview
                                              CapturedValues = stepCaptures
                                              AssertionFailures = failures
                                              Verdict = stepVerdict }
                                    finally
                                        jsonDocOpt |> Option.iter (fun d -> d.Dispose())
                            with ex ->
                                sw.Stop()
                                stepReceipts.Add
                                    { StepId = step.StepId
                                      Verb = HttpVerb.toString step.Verb
                                      RedactedUrl = redactedUrl
                                      StatusCode = 0
                                      ElapsedMs = sw.ElapsedMilliseconds
                                      ResponseBytes = 0
                                      ResponseHeaders = ""
                                      RedactedBodyPreview = ""
                                      CapturedValues = Map.empty
                                      AssertionFailures = [ SondeBridge.scrubText knownSecrets ex.Message ]
                                      Verdict = ToolFailure }

                                aborted <- true

                let stepsList = List.ofSeq stepReceipts
                let aggregateVerdict =
                    stepsList |> List.map _.Verdict |> AssayVerdict.combineMany

                let finalCaptures =
                    stepsList
                    |> List.fold
                        (fun acc s ->
                            s.CapturedValues
                            |> Map.fold (fun m k v -> Map.add $"{s.StepId}.{k}" v (Map.add k v m)) acc)
                        Map.empty

                return
                    Ok
                        { DocumentPath = doc.RelativePath
                          DocumentDigest = DocumentDigest.computeUtf8 doc.RawMarkdown
                          Environment = environment
                          Verdict = aggregateVerdict
                          Steps = stepsList
                          FinalCaptures = finalCaptures
                          LinkedSondePath = doc.VerifySondePath }
        }
