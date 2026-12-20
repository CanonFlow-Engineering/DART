namespace Dart.Core

open System
open System.Globalization
open System.Text.RegularExpressions

[<RequireQualifiedAccess>]
module MarkdownFormat =
    let private normalizeRelativePath (path: string) =
        (if isNull path then "" else path.Trim()).Replace('\\', '/').TrimStart('/')

    let isInsideSondeBundle (relativePath: string) : bool =
        let norm = normalizeRelativePath relativePath
        norm.StartsWith("sonde/", StringComparison.OrdinalIgnoreCase)
        || norm.Contains("/sonde/", StringComparison.OrdinalIgnoreCase)
        || String.Equals(norm, "sonde.md", StringComparison.OrdinalIgnoreCase)
        || norm.EndsWith("/sonde.md", StringComparison.OrdinalIgnoreCase)

    let private parseValueKind (raw: string) : Result<ValueKind, string> =
        match raw.Trim().ToLowerInvariant() with
        | "string"
        | "text" -> Ok TextValue
        | "int"
        | "integer" -> Ok IntValue
        | "decimal" -> Ok DecimalValue
        | "bool"
        | "boolean" -> Ok BoolValue
        | other -> Error $"Unsupported value type '{other}' (expected string, int, decimal, or bool)."

    let private parseSelector (raw: string) : Result<CaptureSelector, string> =
        let trimmed = raw.Trim()
        if String.Equals(trimmed, "status", StringComparison.OrdinalIgnoreCase) then
            Ok StatusSelector
        elif trimmed.StartsWith("jsonpath ", StringComparison.OrdinalIgnoreCase) then
            let rest = trimmed.Substring(9).Trim().Trim('"')
            if String.IsNullOrWhiteSpace rest then
                Error "jsonpath selector requires a non-empty path."
            else
                Ok(JsonPathSelector rest)
        elif trimmed.StartsWith("header ", StringComparison.OrdinalIgnoreCase) then
            let rest = trimmed.Substring(7).Trim().Trim('"')
            if String.IsNullOrWhiteSpace rest then
                Error "header selector requires a header name."
            else
                Ok(HeaderSelector rest)
        else
            Error $"Unsupported selector '{trimmed}' (expected status, jsonpath \"...\", or header \"...\")."

    let private captureLineRegex =
        Regex(
            @"^([A-Za-z_][A-Za-z0-9_]*)\s*:\s*(status|jsonpath\s+""[^""]+""|header\s+""[^""]+"")\s+as\s+(string|int|decimal|bool)\s*$",
            RegexOptions.CultureInvariant,
            TimeSpan.FromMilliseconds 200.
        )

    let private assertExistsRegex =
        Regex(
            @"^(status|jsonpath\s+""[^""]+""|header\s+""[^""]+"")\s+exists\s*$",
            RegexOptions.CultureInvariant,
            TimeSpan.FromMilliseconds 200.
        )

    let private assertCompareRegex =
        Regex(
            @"^(status|jsonpath\s+""[^""]+""|header\s+""[^""]+"")(?:\s+as\s+(string|int|decimal|bool))?\s*(==|!=|>=|<=|>|<)\s*(.+)$",
            RegexOptions.CultureInvariant,
            TimeSpan.FromMilliseconds 200.
        )

    let private parseCaptureLine (lineNo: int) (line: string) : Result<CaptureRule, DocumentDiagnostic> =
        let m = captureLineRegex.Match(line.Trim())
        if not m.Success then
            Error
                { RelativePath = ""
                  Line = lineNo
                  Message = $"Invalid [Captures] entry: '{line.Trim()}'."
                  IsBlocking = true }
        else
            match parseSelector m.Groups[2].Value, parseValueKind m.Groups[3].Value with
            | Ok selector, Ok kind ->
                Ok
                    { Name = m.Groups[1].Value
                      Selector = selector
                      Kind = kind }
            | Error msg, _
            | _, Error msg ->
                Error
                    { RelativePath = ""
                      Line = lineNo
                      Message = msg
                      IsBlocking = true }

    let private parseCompareOp (raw: string) =
        match raw with
        | "==" -> Ok Eq
        | "!=" -> Ok Neq
        | ">=" -> Ok Gte
        | "<=" -> Ok Lte
        | ">" -> Ok Gt
        | "<" -> Ok Lt
        | other -> Error $"Unsupported comparison operator '{other}'."

    let private parseExpected (kind: ValueKind) (raw: string) : Result<AssertExpected, string> =
        let trimmed = raw.Trim()
        if trimmed.StartsWith("{{", StringComparison.Ordinal) && trimmed.EndsWith("}}", StringComparison.Ordinal) then
            let inner = trimmed.Substring(2, trimmed.Length - 4).Trim()
            if String.IsNullOrWhiteSpace inner then
                Error "Empty template placeholder in assertion."
            else
                Ok(TemplateRef inner)
        elif trimmed.StartsWith("\"#", StringComparison.Ordinal) && trimmed.EndsWith("\"", StringComparison.Ordinal) then
            Ok(ShapeToken(trimmed.Trim('"')))
        elif trimmed.StartsWith("#", StringComparison.Ordinal) then
            Ok(ShapeToken trimmed)
        else
            match kind with
            | TextValue ->
                if trimmed.StartsWith("\"", StringComparison.Ordinal) && trimmed.EndsWith("\"", StringComparison.Ordinal) && trimmed.Length >= 2 then
                    Ok(LiteralText(trimmed.Substring(1, trimmed.Length - 2)))
                else
                    Ok(LiteralText trimmed)
            | IntValue ->
                match Int64.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture) with
                | true, n -> Ok(LiteralInt n)
                | false, _ -> Error $"Expected integer literal, got '{trimmed}'."
            | DecimalValue ->
                match Decimal.TryParse(trimmed, NumberStyles.Number, CultureInfo.InvariantCulture) with
                | true, d -> Ok(LiteralDecimal d)
                | false, _ -> Error $"Expected decimal literal, got '{trimmed}'."
            | BoolValue ->
                match trimmed.ToLowerInvariant() with
                | "true" -> Ok(LiteralBool true)
                | "false" -> Ok(LiteralBool false)
                | _ -> Error $"Expected bool literal (true/false), got '{trimmed}'."

    let private parseAssertLine (lineNo: int) (line: string) : Result<AssertRule, DocumentDiagnostic> =
        let trimmed = line.Trim()
        let existsMatch = assertExistsRegex.Match(trimmed)
        if existsMatch.Success then
            match parseSelector existsMatch.Groups[1].Value with
            | Ok selector -> Ok(AssertExists selector)
            | Error msg ->
                Error
                    { RelativePath = ""
                      Line = lineNo
                      Message = msg
                      IsBlocking = true }
        else
            let cmpMatch = assertCompareRegex.Match(trimmed)
            if not cmpMatch.Success then
                Error
                    { RelativePath = ""
                      Line = lineNo
                      Message = $"Invalid [Asserts] entry: '{trimmed}'."
                      IsBlocking = true }
            else
                let selectorRes = parseSelector cmpMatch.Groups[1].Value
                let explicitKind =
                    if cmpMatch.Groups[2].Success && not (String.IsNullOrWhiteSpace cmpMatch.Groups[2].Value) then
                        parseValueKind cmpMatch.Groups[2].Value
                    else
                        match selectorRes with
                        | Ok StatusSelector -> Ok IntValue
                        | _ -> Ok TextValue

                match selectorRes, explicitKind, parseCompareOp cmpMatch.Groups[3].Value with
                | Ok selector, Ok kind, Ok op ->
                    match parseExpected kind cmpMatch.Groups[4].Value with
                    | Ok expected -> Ok(AssertCompare(selector, kind, op, expected))
                    | Error msg ->
                        Error
                            { RelativePath = ""
                              Line = lineNo
                              Message = msg
                              IsBlocking = true }
                | Error msg, _, _
                | _, Error msg, _
                | _, _, Error msg ->
                    Error
                        { RelativePath = ""
                          Line = lineNo
                          Message = msg
                          IsBlocking = true }

    let private parseHttpFence
        (relPath: string)
        (fenceLineNo: int)
        (headerLine: string)
        (bodyLines: (int * string) list)
        : Result<TransactionStep, DocumentDiagnostic list> =
        let tokens =
            headerLine.Substring(3).Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries)
            |> Array.toList

        match tokens with
        | [] ->
            Error
                [ { RelativePath = relPath
                    Line = fenceLineNo
                    Message = "Empty code fence header."
                    IsBlocking = true } ]
        | _ :: attrs ->
            let mutable stepIdOpt = None
            let mutable stepParams = []
            let mutable attrErrors = []

            for attr in attrs do
                match attr.Split('=', 2) with
                | [| "step"; value |] when not (String.IsNullOrWhiteSpace value) -> stepIdOpt <- Some(value.Trim())
                | [| "params"; value |] when not (String.IsNullOrWhiteSpace value) ->
                    stepParams <-
                        value.Split(',', StringSplitOptions.RemoveEmptyEntries)
                        |> Array.map _.Trim()
                        |> Array.toList
                | _ ->
                    attrErrors <-
                        { RelativePath = relPath
                          Line = fenceLineNo
                          Message = $"Unsupported dart/v1 fence attribute '{attr}' (allowed: step, params)."
                          IsBlocking = true }
                        :: attrErrors

            match stepIdOpt, List.rev attrErrors with
            | _, e :: rest -> Error(e :: rest)
            | None, _ ->
                Error
                    [ { RelativePath = relPath
                        Line = fenceLineNo
                        Message = "Executable http fence in dart/v1 requires step=<id>."
                        IsBlocking = true } ]
            | Some stepId, [] ->
                let mutable section = "request"
                let requestLines = ResizeArray<int * string>()
                let optionLines = ResizeArray<int * string>()
                let captureLines = ResizeArray<int * string>()
                let assertLines = ResizeArray<int * string>()

                for (ln, txt) in bodyLines do
                    match txt.Trim() with
                    | "[Options]" -> section <- "options"
                    | "[Captures]" -> section <- "captures"
                    | "[Asserts]" -> section <- "asserts"
                    | _ ->
                        match section with
                        | "request" -> requestLines.Add(ln, txt)
                        | "options" ->
                            if not (String.IsNullOrWhiteSpace txt) then
                                optionLines.Add(ln, txt)
                        | "captures" ->
                            if not (String.IsNullOrWhiteSpace txt) then
                                captureLines.Add(ln, txt)
                        | _ ->
                            if not (String.IsNullOrWhiteSpace txt) then
                                assertLines.Add(ln, txt)

                let reqList = List.ofSeq requestLines
                match reqList with
                | [] ->
                    Error
                        [ { RelativePath = relPath
                            Line = fenceLineNo + 1
                            Message = $"Step '{stepId}' is missing an HTTP request line (e.g. GET {{{{api_base}}}}/items)."
                            IsBlocking = true } ]
                | (reqLineNo, reqLine) :: remainingReq ->
                    let parts = reqLine.Trim().Split(' ', 2, StringSplitOptions.RemoveEmptyEntries)
                    if parts.Length < 2 then
                        Error
                            [ { RelativePath = relPath
                                Line = reqLineNo
                                Message = $"Invalid HTTP request line '{reqLine}'. Expected '<VERB> <URL>'."
                                IsBlocking = true } ]
                    else
                        match HttpVerb.parse parts[0] with
                        | Error msg ->
                            Error
                                [ { RelativePath = relPath
                                    Line = reqLineNo
                                    Message = msg
                                    IsBlocking = true } ]
                        | Ok verb ->
                            let urlTemplate = parts[1].Trim()
                            let mutable inBody = false
                            let headers = ResizeArray<string * string>()
                            let payloadLines = ResizeArray<string>()
                            let errors = ResizeArray<DocumentDiagnostic>()

                            for (ln, lineText) in remainingReq do
                                if not inBody then
                                    if String.IsNullOrWhiteSpace lineText then
                                        inBody <- true
                                    else
                                        let idx = lineText.IndexOf(':')
                                        if idx <= 0 then
                                            errors.Add
                                                { RelativePath = relPath
                                                  Line = ln
                                                  Message = $"Malformed HTTP header '{lineText}'."
                                                  IsBlocking = true }
                                        else
                                            let hName = lineText.Substring(0, idx).Trim()
                                            let hVal = lineText.Substring(idx + 1).Trim()
                                            headers.Add(hName, hVal)
                                else
                                    payloadLines.Add(lineText)

                            let mutable options = StepOptions.defaults
                            for (ln, optLine) in optionLines do
                                let kv = optLine.Split(':', 2)
                                if kv.Length <> 2 then
                                    errors.Add
                                        { RelativePath = relPath
                                          Line = ln
                                          Message = $"Malformed [Options] entry '{optLine}'."
                                          IsBlocking = true }
                                else
                                    let k = kv[0].Trim().ToLowerInvariant()
                                    let v = kv[1].Trim()
                                    match k, Int32.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture) with
                                    | "timeout_ms", (true, ms) when ms > 0 && ms <= 120000 ->
                                        options <- { options with TimeoutMs = ms }
                                    | "max_bytes", (true, b) when b > 0 && b <= 10485760 ->
                                        options <- { options with MaxBytes = b }
                                    | _ ->
                                        errors.Add
                                            { RelativePath = relPath
                                              Line = ln
                                              Message = $"Invalid or out-of-range option '{optLine}'."
                                              IsBlocking = true }

                            let captures = ResizeArray<CaptureRule>()
                            for (ln, capLine) in captureLines do
                                match parseCaptureLine ln capLine with
                                | Ok c -> captures.Add(c)
                                | Error d -> errors.Add({ d with RelativePath = relPath })

                            let asserts = ResizeArray<AssertRule>()
                            for (ln, aLine) in assertLines do
                                match parseAssertLine ln aLine with
                                | Ok a -> asserts.Add(a)
                                | Error d -> errors.Add({ d with RelativePath = relPath })

                            if errors.Count > 0 then
                                Error(List.ofSeq errors)
                            else
                                let bodyOpt =
                                    if payloadLines.Count = 0 then
                                        None
                                    else
                                        let joined = String.concat "\n" payloadLines
                                        if String.IsNullOrWhiteSpace joined then None else Some joined

                                Ok
                                    { StepId = stepId
                                      Line = fenceLineNo
                                      Params = stepParams
                                      Verb = verb
                                      UrlTemplate = urlTemplate
                                      Headers = List.ofSeq headers
                                      BodyTemplate = bodyOpt
                                      Options = options
                                      Captures = List.ofSeq captures
                                      Asserts = List.ofSeq asserts }

    /// Parses a `dart/v1` or `sonde/v3` Markdown document and validates sibling-root boundary invariants.
    let parseDocument (relativePath: string) (rawMarkdown: string) : Result<DartDocument, DocumentDiagnostic list> =
        let rel = normalizeRelativePath relativePath
        let normalized = (if isNull rawMarkdown then "" else rawMarkdown).Replace("\r\n", "\n")
        let lines = normalized.Split('\n')

        if lines.Length < 4 || lines[0].Trim() <> "---" then
            Error
                [ { RelativePath = rel
                    Line = 1
                    Message = "Document must begin with YAML frontmatter ('---')."
                    IsBlocking = true } ]
        else
            let mutable idx = 1
            let mutable closedFrontmatter = false
            let props = ResizeArray<int * string * string>()
            let errors = ResizeArray<DocumentDiagnostic>()

            while idx < lines.Length && not closedFrontmatter do
                let current = lines[idx].Trim()
                if current = "---" then
                    closedFrontmatter <- true
                elif not (String.IsNullOrWhiteSpace current) && not (current.StartsWith('#')) then
                    let kv = current.Split(':', 2)
                    if kv.Length <> 2 then
                        errors.Add
                            { RelativePath = rel
                              Line = idx + 1
                              Message = $"Invalid frontmatter property '{current}'."
                              IsBlocking = true }
                    else
                        props.Add(idx + 1, kv[0].Trim(), kv[1].Trim())
                idx <- idx + 1

            if not closedFrontmatter then
                Error
                    [ { RelativePath = rel
                        Line = 1
                        Message = "Unclosed YAML frontmatter block."
                        IsBlocking = true } ]
            else
                let tryProp key =
                    props
                    |> Seq.tryFind (fun (_, k, _) -> String.Equals(k, key, StringComparison.Ordinal))
                    |> Option.map (fun (_, _, v) -> v)

                let docKindRes =
                    match tryProp "type" with
                    | Some "dart.request" -> Ok DartRequest
                    | Some "dart.transaction" -> Ok DartTransaction
                    | Some "sonde.trace" -> Ok SondeTrace
                    | Some other ->
                        Error
                            { RelativePath = rel
                              Line = 2
                              Message = $"Unsupported frontmatter type '{other}'."
                              IsBlocking = true }
                    | None ->
                        Error
                            { RelativePath = rel
                              Line = 2
                              Message = "Frontmatter requires 'type: dart.request | dart.transaction | sonde.trace'."
                              IsBlocking = true }

                match docKindRes with
                | Error diag -> Error(diag :: List.ofSeq errors)
                | Ok docKind ->
                    if isInsideSondeBundle rel && (docKind = DartRequest || docKind = DartTransaction) then
                        errors.Add
                            { RelativePath = rel
                              Line = 2
                              Message =
                                "Mutating dart.request / dart.transaction files must live in collections/, never inside a read-only sonde/ bundle."
                              IsBlocking = true }

                    let grammar =
                        tryProp "grammar"
                        |> Option.defaultValue (if docKind = SondeTrace then "sonde/v3" else "dart/v1")

                    let title = tryProp "title" |> Option.defaultValue rel

                    let inputs =
                        match tryProp "inputs" with
                        | None -> []
                        | Some rawInputs ->
                            let trimmed = rawInputs.Trim().TrimStart('[').TrimEnd(']')
                            if String.IsNullOrWhiteSpace trimmed then
                                []
                            else
                                trimmed.Split(',', StringSplitOptions.RemoveEmptyEntries)
                                |> Array.map _.Trim()
                                |> Array.toList

                    let verifyPath = tryProp "verify"

                    if docKind = SondeTrace then
                        if errors.Count > 0 then
                            Error(List.ofSeq errors)
                        else
                            Ok
                                { RelativePath = rel
                                  Kind = SondeTrace
                                  Grammar = grammar
                                  Title = title
                                  Inputs = inputs
                                  VerifySondePath = None
                                  Steps = []
                                  RawMarkdown = normalized }
                    else
                        let steps = ResizeArray<TransactionStep>()
                        let mutable lineIdx = idx

                        while lineIdx < lines.Length do
                            let line = lines[lineIdx]
                            if line.StartsWith("```http", StringComparison.Ordinal) && line.Contains("step=", StringComparison.Ordinal) then
                                let fenceStart = lineIdx + 1
                                let header = line
                                lineIdx <- lineIdx + 1
                                let body = ResizeArray<int * string>()
                                while lineIdx < lines.Length && lines[lineIdx].Trim() <> "```" do
                                    body.Add(lineIdx + 1, lines[lineIdx])
                                    lineIdx <- lineIdx + 1

                                if lineIdx >= lines.Length then
                                    errors.Add
                                        { RelativePath = rel
                                          Line = fenceStart
                                          Message = "Unclosed ```http fence."
                                          IsBlocking = true }
                                else
                                    match parseHttpFence rel fenceStart header (List.ofSeq body) with
                                    | Ok step -> steps.Add(step)
                                    | Error stepErrs ->
                                        for err in stepErrs do
                                            errors.Add(err)
                            lineIdx <- lineIdx + 1

                        if steps.Count = 0 then
                            errors.Add
                                { RelativePath = rel
                                  Line = 1
                                  Message = "A dart/v1 document requires at least one ```http step=<id> fence."
                                  IsBlocking = true }

                        if docKind = DartRequest && steps.Count > 1 then
                            errors.Add
                                { RelativePath = rel
                                  Line = steps[1].Line
                                  Message = "type: dart.request allows one step; use type: dart.transaction for multi-step chains."
                                  IsBlocking = true }

                        // Check step capture lineage and declared inputs.
                        let mutable availableBindings = Set.ofList inputs
                        let mutable seenStepIds = Set.empty

                        for step in steps do
                            if Set.contains step.StepId seenStepIds then
                                errors.Add
                                    { RelativePath = rel
                                      Line = step.Line
                                      Message = $"Duplicate step id '{step.StepId}'."
                                      IsBlocking = true }

                            seenStepIds <- Set.add step.StepId seenStepIds

                            let usedInStep =
                                [ yield! Templates.extractPlaceholders step.UrlTemplate
                                  for (_, hv) in step.Headers do
                                      yield! Templates.extractPlaceholders hv
                                  match step.BodyTemplate with
                                  | Some b -> yield! Templates.extractPlaceholders b
                                  | None -> ()
                                  for a in step.Asserts do
                                      match a with
                                      | AssertCompare(_, _, _, TemplateRef r) -> yield r
                                      | _ -> () ]
                                |> List.distinct

                            for placeholder in usedInStep do
                                if
                                    not (placeholder.StartsWith("secret.", StringComparison.Ordinal))
                                    && not (placeholder.StartsWith("env.", StringComparison.Ordinal))
                                    && not (Set.contains placeholder availableBindings)
                                then
                                    errors.Add
                                        { RelativePath = rel
                                          Line = step.Line
                                          Message =
                                            $"Unresolved placeholder '{{{{{placeholder}}}}}' in step '{step.StepId}' (declare in inputs or capture in an earlier step)."
                                          IsBlocking = true }

                            for cap in step.Captures do
                                availableBindings <- Set.add $"{step.StepId}.{cap.Name}" availableBindings

                        if errors.Count > 0 then
                            Error(List.ofSeq errors)
                        else
                            Ok
                                { RelativePath = rel
                                  Kind = docKind
                                  Grammar = grammar
                                  Title = title
                                  Inputs = inputs
                                  VerifySondePath = verifyPath
                                  Steps = List.ofSeq steps
                                  RawMarkdown = normalized }

    /// Checks whether a parsed document is permitted to execute under the selected environment tier.
    let checkEnvironmentPreflight (tier: EnvironmentTier) (doc: DartDocument) : Result<unit, DocumentDiagnostic list> =
        if EnvironmentTier.allowsMutatingHttp tier then
            Ok()
        else
            let mutatingSteps =
                doc.Steps
                |> List.filter (fun s -> HttpVerb.isMutating s.Verb)
                |> List.map (fun s ->
                    { RelativePath = doc.RelativePath
                      Line = s.Line
                      Message =
                        $"Step '{s.StepId}' uses mutating verb {HttpVerb.toString s.Verb}, which is blocked in ProductionReadOnly tier."
                      IsBlocking = true })

            if mutatingSteps.IsEmpty then Ok() else Error mutatingSteps

    /// Deterministic line-level syntax highlighter covering `dart/v1` and `sonde/v3` documents.
    let tokenizeMarkdown (rawMarkdown: string) : HighlightedLine list =
        let normalized = (if isNull rawMarkdown then "" else rawMarkdown).Replace("\r\n", "\n")
        let lines = normalized.Split('\n')
        let mutable inFrontmatter = false
        let mutable frontmatterDone = false
        let mutable inFence = false

        lines
        |> Array.mapi (fun i line ->
            let lineNo = i + 1
            let trimmed = line.Trim()
            let placeholders = Templates.extractPlaceholders line

            let kind =
                if i = 0 && trimmed = "---" then
                    inFrontmatter <- true
                    FrontmatterDelimiter
                elif inFrontmatter && trimmed = "---" then
                    inFrontmatter <- false
                    frontmatterDone <- true
                    FrontmatterDelimiter
                elif inFrontmatter && not frontmatterDone then
                    FrontmatterProperty
                elif trimmed.StartsWith("```", StringComparison.Ordinal) then
                    inFence <- not inFence
                    FenceHeader
                elif inFence && (trimmed = "[Options]" || trimmed = "[Captures]" || trimmed = "[Asserts]") then
                    SectionMarker
                elif
                    inFence
                    && (trimmed.StartsWith("GET ", StringComparison.Ordinal)
                        || trimmed.StartsWith("POST ", StringComparison.Ordinal)
                        || trimmed.StartsWith("PUT ", StringComparison.Ordinal)
                        || trimmed.StartsWith("PATCH ", StringComparison.Ordinal)
                        || trimmed.StartsWith("DELETE ", StringComparison.Ordinal)
                        || trimmed.StartsWith("HEAD ", StringComparison.Ordinal))
                then
                    HttpRequestLine
                elif
                    inFence
                    && (trimmed.StartsWith("SELECT ", StringComparison.OrdinalIgnoreCase)
                        || trimmed.StartsWith("WITH ", StringComparison.OrdinalIgnoreCase)
                        || trimmed.StartsWith("FROM ", StringComparison.OrdinalIgnoreCase)
                        || trimmed.StartsWith("WHERE ", StringComparison.OrdinalIgnoreCase))
                then
                    SqlStatementLine
                elif
                    inFence
                    && (trimmed.Contains("jsonpath ", StringComparison.Ordinal)
                        || trimmed.Contains("column ", StringComparison.Ordinal)
                        || trimmed.StartsWith("status ", StringComparison.Ordinal)
                        || trimmed.StartsWith("rows ", StringComparison.Ordinal))
                then
                    AssertionOrCaptureLine
                elif not placeholders.IsEmpty then
                    TemplateLine
                elif trimmed.StartsWith('#') then
                    MarkdownHeading
                else
                    PlainMarkdownLine

            { LineNumber = lineNo
              Kind = kind
              Text = line
              Placeholders = placeholders })
        |> Array.toList
