namespace Dart.Core

open System
open System.Security.Cryptography
open System.Text

/// Canonical SHA-256 content digest (`sha256:<64-lowercase-hex>`).
[<Struct>]
type DocumentDigest = private DocumentDigest of string

[<RequireQualifiedAccess>]
module DocumentDigest =
    let private isLowerHex (ch: char) =
        (ch >= '0' && ch <= '9') || (ch >= 'a' && ch <= 'f')

    let parse (raw: string) : Result<DocumentDigest, string> =
        if String.IsNullOrEmpty raw then
            Error "DocumentDigest cannot be empty."
        elif raw.Length <> 71 || not (raw.StartsWith("sha256:", StringComparison.Ordinal)) then
            Error "DocumentDigest must have format sha256:<64-lowercase-hex>."
        elif raw.Substring(7) |> Seq.forall isLowerHex then
            Ok(DocumentDigest raw)
        else
            Error "DocumentDigest hex characters must be lowercase 0-9 or a-f."

    let computeUtf8 (content: string) : DocumentDigest =
        let normalized = if isNull content then "" else content
        let bytes = Encoding.UTF8.GetBytes(normalized)
        let hash = SHA256.HashData(bytes)
        DocumentDigest("sha256:" + Convert.ToHexStringLower(hash))

    let value (DocumentDigest raw) : string = raw

    let shortHex12 (DocumentDigest raw) : string = raw.Substring(7, 12)

/// Deterministic 12-hex workspace identity used for local Unix socket / Named Pipe routing.
[<Struct>]
type WorkspaceId = private WorkspaceId of string

[<RequireQualifiedAccess>]
module WorkspaceId =
    let fromCanonicalPath (canonicalWorkspacePath: string) : Result<WorkspaceId, string> =
        if String.IsNullOrWhiteSpace canonicalWorkspacePath then
            Error "Workspace path cannot be empty."
        else
            let trimmed = canonicalWorkspacePath.Trim().TrimEnd('/', '\\')
            let digest = DocumentDigest.computeUtf8 trimmed
            Ok(WorkspaceId(DocumentDigest.shortHex12 digest))

    let value (WorkspaceId raw) : string = raw

/// CanonFlow 4-state verdict join-semilattice: ToolFailure (3) > Fail (1) > Inconclusive (2) > Pass (0).
type AssayVerdict =
    | Pass
    | Inconclusive
    | Fail
    | ToolFailure

[<RequireQualifiedAccess>]
module AssayVerdict =
    let precedence =
        function
        | ToolFailure -> 4
        | Fail -> 3
        | Inconclusive -> 2
        | Pass -> 1

    let combine (left: AssayVerdict) (right: AssayVerdict) : AssayVerdict =
        if precedence left >= precedence right then left else right

    let combineMany (verdicts: AssayVerdict list) : AssayVerdict =
        match verdicts with
        | [] -> Inconclusive
        | head :: tail -> List.fold combine head tail

    let exitCode =
        function
        | Pass -> 0
        | Fail -> 1
        | Inconclusive -> 2
        | ToolFailure -> 3

    let label =
        function
        | Pass -> "PASS"
        | Fail -> "FAIL"
        | Inconclusive -> "INCONCLUSIVE"
        | ToolFailure -> "TOOL_FAILURE"

/// Actor provenance for workspace mutations across GUI, CLI, MCP, and file watcher.
type ActorOrigin =
    | HumanGui
    | AgentMcp of clientName: string
    | AgentCli
    | FilesystemWatcher

[<RequireQualifiedAccess>]
module ActorOrigin =
    let badge =
        function
        | HumanGui -> "HUMAN_GUI"
        | AgentMcp client ->
            if String.IsNullOrWhiteSpace client then "AGENT_MCP"
            else "AGENT_MCP:" + client.Trim()
        | AgentCli -> "AGENT_CLI"
        | FilesystemWatcher -> "FS_WATCHER"

/// Environment safety tier enforcing write-protection on read-only targets.
type EnvironmentTier =
    | LocalSandbox
    | Staging
    | ProductionReadOnly

[<RequireQualifiedAccess>]
module EnvironmentTier =
    let allowsMutatingHttp =
        function
        | LocalSandbox
        | Staging -> true
        | ProductionReadOnly -> false

type HttpVerb =
    | Get
    | Head
    | Post
    | Put
    | Patch
    | Delete
    | Options

[<RequireQualifiedAccess>]
module HttpVerb =
    let parse (raw: string) : Result<HttpVerb, string> =
        if String.IsNullOrWhiteSpace raw then
            Error "HTTP verb cannot be empty."
        else
            match raw.Trim().ToUpperInvariant() with
            | "GET" -> Ok Get
            | "HEAD" -> Ok Head
            | "POST" -> Ok Post
            | "PUT" -> Ok Put
            | "PATCH" -> Ok Patch
            | "DELETE" -> Ok Delete
            | "OPTIONS" -> Ok Options
            | other -> Error $"Unsupported HTTP verb '{other}'."

    let toString =
        function
        | Get -> "GET"
        | Head -> "HEAD"
        | Post -> "POST"
        | Put -> "PUT"
        | Patch -> "PATCH"
        | Delete -> "DELETE"
        | Options -> "OPTIONS"

    let isMutating =
        function
        | Get
        | Head
        | Options -> false
        | Post
        | Put
        | Patch
        | Delete -> true

type CaptureSelector =
    | StatusSelector
    | HeaderSelector of headerName: string
    | JsonPathSelector of jsonPath: string

type ValueKind =
    | TextValue
    | IntValue
    | DecimalValue
    | BoolValue

type CaptureRule =
    { Name: string
      Selector: CaptureSelector
      Kind: ValueKind }

type CompareOp =
    | Eq
    | Neq
    | Gt
    | Gte
    | Lt
    | Lte

type AssertExpected =
    | LiteralText of string
    | LiteralInt of int64
    | LiteralDecimal of decimal
    | LiteralBool of bool
    | TemplateRef of placeholder: string
    | ShapeToken of token: string

type AssertRule =
    | AssertExists of CaptureSelector
    | AssertCompare of CaptureSelector * ValueKind * CompareOp * AssertExpected

type StepOptions =
    { TimeoutMs: int
      MaxBytes: int }

[<RequireQualifiedAccess>]
module StepOptions =
    let defaults =
        { TimeoutMs = 5000
          MaxBytes = 524288 }

type TransactionStep =
    { StepId: string
      Line: int
      Params: string list
      Verb: HttpVerb
      UrlTemplate: string
      Headers: (string * string) list
      BodyTemplate: string option
      Options: StepOptions
      Captures: CaptureRule list
      Asserts: AssertRule list }

type DartDocumentKind =
    | DartRequest
    | DartTransaction
    | SondeTrace

type DartDocument =
    { RelativePath: string
      Kind: DartDocumentKind
      Grammar: string
      Title: string
      Inputs: string list
      VerifySondePath: string option
      Steps: TransactionStep list
      RawMarkdown: string }

type DocumentDiagnostic =
    { RelativePath: string
      Line: int
      Message: string
      IsBlocking: bool }

type SyntaxTokenKind =
    | FrontmatterDelimiter
    | FrontmatterProperty
    | MarkdownHeading
    | FenceHeader
    | SectionMarker
    | HttpRequestLine
    | SqlStatementLine
    | AssertionOrCaptureLine
    | TemplateLine
    | PlainMarkdownLine

type HighlightedLine =
    { LineNumber: int
      Kind: SyntaxTokenKind
      Text: string
      Placeholders: string list }

type StepExecutionReceipt =
    { StepId: string
      Verb: string
      RedactedUrl: string
      StatusCode: int
      ElapsedMs: int64
      ResponseBytes: int
      ResponseHeaders: string
      RedactedBodyPreview: string
      CapturedValues: Map<string, string>
      AssertionFailures: string list
      Verdict: AssayVerdict }

type TransactionRunReceipt =
    { DocumentPath: string
      DocumentDigest: DocumentDigest
      Environment: EnvironmentTier
      Verdict: AssayVerdict
      Steps: StepExecutionReceipt list
      FinalCaptures: Map<string, string>
      LinkedSondePath: string option }

/// Operator-approved human seal for `SONDE_BUNDLE_SHA256`.
type SealedBundleApproval =
    { BundleRelativeDir: string
      BundleDigest: DocumentDigest
      ApprovedBy: string
      ApprovedAtIso: string }
