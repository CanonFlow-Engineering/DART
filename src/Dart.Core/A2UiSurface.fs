namespace Dart.Core

open System
open System.IO
open System.Text
open System.Text.Json

type A2UiComponentKind =
    | CardComponent of childId: string
    | ColumnComponent of childrenIds: string list
    | RowComponent of childrenIds: string list
    | TextComponent of dataPath: string
    | StatusPillComponent of dataPath: string
    | CodeBlockComponent of dataPath: string
    | PrimaryButtonComponent of labelPath: string * accessibleLabel: string * actionId: string

type A2UiComponentSpec =
    { Id: string
      Kind: A2UiComponentKind }

type A2UiSurfaceEnvelope =
    { SurfaceId: string
      CatalogId: string
      RootId: string
      Components: A2UiComponentSpec list
      DataModel: Map<string, string> }

[<RequireQualifiedAccess>]
module A2UiSurface =
    [<Literal>]
    let DartSondeCatalogId = "urn:canonflow:a2ui:dart-sonde:1"

    /// Validates A2UI v1.0 invariants required by UXAssay:
    /// rooted acyclic DAG, zero dangling child references, valid `/key` bindings,
    /// accessible label on interactive buttons, and at most one primary CTA.
    let validate (envelope: A2UiSurfaceEnvelope) : Result<unit, string list> =
        let errors = ResizeArray<string>()

        if String.IsNullOrWhiteSpace envelope.SurfaceId then
            errors.Add("A2UI surfaceId cannot be empty.")

        if envelope.CatalogId <> DartSondeCatalogId then
            errors.Add($"Unexpected A2UI catalogId '{envelope.CatalogId}'.")

        let byId =
            envelope.Components
            |> List.fold
                (fun acc c ->
                    if Map.containsKey c.Id acc then
                        errors.Add($"Duplicate A2UI component id '{c.Id}'.")
                    Map.add c.Id c acc)
                Map.empty

        if not (Map.containsKey envelope.RootId byId) then
            errors.Add($"Root component '{envelope.RootId}' is missing from updateComponents.")

        let mutable primaryButtonCount = 0

        let checkPath (compId: string) (path: string) =
            if not (path.StartsWith("/", StringComparison.Ordinal)) || path.Length < 2 then
                errors.Add($"Component '{compId}' has invalid @path '{path}'.")
            else
                let key = path.Substring(1)
                if not (Map.containsKey key envelope.DataModel) then
                    errors.Add($"Component '{compId}' binds to missing updateDataModel key '{key}'.")

        for comp in envelope.Components do
            match comp.Kind with
            | CardComponent childId ->
                if not (Map.containsKey childId byId) then
                    errors.Add($"Card '{comp.Id}' references missing child '{childId}'.")
            | ColumnComponent children
            | RowComponent children ->
                if children.IsEmpty then
                    errors.Add($"Container '{comp.Id}' must declare at least one child.")
                for ch in children do
                    if not (Map.containsKey ch byId) then
                        errors.Add($"Container '{comp.Id}' references missing child '{ch}'.")
            | TextComponent path
            | StatusPillComponent path
            | CodeBlockComponent path -> checkPath comp.Id path
            | PrimaryButtonComponent(labelPath, accessibleLabel, actionId) ->
                primaryButtonCount <- primaryButtonCount + 1
                checkPath comp.Id labelPath
                if String.IsNullOrWhiteSpace accessibleLabel then
                    errors.Add($"Button '{comp.Id}' requires a non-empty accessibleLabel.")
                if String.IsNullOrWhiteSpace actionId then
                    errors.Add($"Button '{comp.Id}' requires a non-empty actionId.")

        if primaryButtonCount > 1 then
            errors.Add($"A2UI cognitive budget exceeded: found {primaryButtonCount} primary CTAs (max 1).")

        // Acyclic reachability check from rootId.
        let rec visit (visiting: Set<string>) (visited: Set<string>) (nodeId: string) : Set<string> =
            if Set.contains nodeId visiting then
                errors.Add($"Cycle detected in A2UI component hierarchy at '{nodeId}'.")
                visited
            elif Set.contains nodeId visited then
                visited
            else
                match Map.tryFind nodeId byId with
                | None -> visited
                | Some comp ->
                    let nextVisiting = Set.add nodeId visiting
                    let children =
                        match comp.Kind with
                        | CardComponent c -> [ c ]
                        | ColumnComponent cs
                        | RowComponent cs -> cs
                        | _ -> []

                    let afterChildren =
                        children |> List.fold (visit nextVisiting) (Set.add nodeId visited)

                    afterChildren

        if Map.containsKey envelope.RootId byId then
            let reachable = visit Set.empty Set.empty envelope.RootId
            for comp in envelope.Components do
                if not (Set.contains comp.Id reachable) then
                    errors.Add($"Orphan A2UI component '{comp.Id}' is unreachable from root '{envelope.RootId}'.")

        if errors.Count = 0 then Ok() else Error(List.ofSeq errors)

    /// Serializes the envelope into canonical A2UI v1.0 JSON message stream format.
    let toJson (envelope: A2UiSurfaceEnvelope) : string =
        use ms = new MemoryStream()
        use writer = new Utf8JsonWriter(ms, JsonWriterOptions(Indented = true))
        writer.WriteStartArray()

        // 1. createSurface
        writer.WriteStartObject()
        writer.WriteString("version", "1.0")
        writer.WriteStartObject("createSurface")
        writer.WriteString("surfaceId", envelope.SurfaceId)
        writer.WriteString("catalogId", envelope.CatalogId)
        writer.WriteString("rootId", envelope.RootId)
        writer.WriteEndObject()
        writer.WriteEndObject()

        // 2. updateComponents
        writer.WriteStartObject()
        writer.WriteString("version", "1.0")
        writer.WriteStartObject("updateComponents")
        writer.WriteString("surfaceId", envelope.SurfaceId)
        writer.WriteStartArray("components")

        for comp in envelope.Components do
            writer.WriteStartObject()
            writer.WriteString("id", comp.Id)

            match comp.Kind with
            | CardComponent childId ->
                writer.WriteString("component", "Card")
                writer.WriteString("child", childId)
            | ColumnComponent children ->
                writer.WriteString("component", "Column")
                writer.WriteStartArray("children")
                for c in children do
                    writer.WriteStringValue(c)
                writer.WriteEndArray()
            | RowComponent children ->
                writer.WriteString("component", "Row")
                writer.WriteStartArray("children")
                for c in children do
                    writer.WriteStringValue(c)
                writer.WriteEndArray()
            | TextComponent path ->
                writer.WriteString("component", "Text")
                writer.WriteStartObject("text")
                writer.WriteString("@path", path)
                writer.WriteEndObject()
            | StatusPillComponent path ->
                writer.WriteString("component", "StatusPill")
                writer.WriteStartObject("text")
                writer.WriteString("@path", path)
                writer.WriteEndObject()
            | CodeBlockComponent path ->
                writer.WriteString("component", "CodeBlock")
                writer.WriteStartObject("text")
                writer.WriteString("@path", path)
                writer.WriteEndObject()
            | PrimaryButtonComponent(labelPath, accessibleLabel, actionId) ->
                writer.WriteString("actionId", actionId)
                writer.WriteString("component", "Button")
                writer.WriteString("variant", "primary")
                writer.WriteString("accessibleLabel", accessibleLabel)
                writer.WriteStartObject("label")
                writer.WriteString("@path", labelPath)
                writer.WriteEndObject()

            writer.WriteEndObject()

        writer.WriteEndArray()
        writer.WriteEndObject()
        writer.WriteEndObject()

        // 3. updateDataModel
        writer.WriteStartObject()
        writer.WriteString("version", "1.0")
        writer.WriteStartObject("updateDataModel")
        writer.WriteString("surfaceId", envelope.SurfaceId)
        writer.WriteString("path", "/")
        writer.WriteStartObject("value")

        for KeyValue(k, v) in envelope.DataModel do
            writer.WriteString(k, v)

        writer.WriteEndObject()
        writer.WriteEndObject()
        writer.WriteEndObject()

        writer.WriteEndArray()
        writer.Flush()
        Encoding.UTF8.GetString(ms.ToArray())

    let buildSondeCockpitSurface
        (title: string)
        (verdict: AssayVerdict)
        (bundleDigest: DocumentDigest)
        (isSealed: bool)
        (lineageSummary: string)
        (driftSummary: string)
        : A2UiSurfaceEnvelope =
        let sealTag = if isSealed then "SEALED_BY_OPERATOR" else "UNSEALED_DRAFT"
        let ctaLabel =
            if isSealed then "Mark receipt for terminal review"
            else "Approve & Seal SONDE_BUNDLE_SHA256"

        let actionId = if isSealed then "send_context_to_agent" else "seal_sonde_bundle"

        let accessible =
            if isSealed then
                "Record the receipt marker in the local terminal context"
            else
                "Approve and seal Sonde bundle SHA-256 digest for read-only verification"

        { SurfaceId = "dart-sonde-cockpit"
          CatalogId = DartSondeCatalogId
          RootId = "root"
          Components =
            [ { Id = "root"; Kind = CardComponent "stack" }
              { Id = "stack"
                Kind = ColumnComponent [ "headerRow"; "digestLine"; "lineageSummary"; "driftSummary"; "primaryCta" ] }
              { Id = "headerRow"; Kind = RowComponent [ "titleText"; "verdictPill" ] }
              { Id = "titleText"; Kind = TextComponent "/title" }
              { Id = "verdictPill"; Kind = StatusPillComponent "/verdictBadge" }
              { Id = "digestLine"; Kind = CodeBlockComponent "/bundleDigest" }
              { Id = "lineageSummary"; Kind = TextComponent "/lineageSummary" }
              { Id = "driftSummary"; Kind = TextComponent "/driftSummary" }
              { Id = "primaryCta"
                Kind = PrimaryButtonComponent("/primaryActionLabel", accessible, actionId) } ]
          DataModel =
            Map.ofList
                [ "title", title
                  "verdictBadge", $"{AssayVerdict.label verdict} · {sealTag}"
                  "bundleDigest", DocumentDigest.value bundleDigest
                  "lineageSummary", lineageSummary
                  "driftSummary", driftSummary
                  "primaryActionLabel", ctaLabel ] }

    let buildTransactionReceiptSurface (receipt: TransactionRunReceipt) : A2UiSurfaceEnvelope =
        let stepSummary =
            receipt.Steps
            |> List.map (fun s -> $"{s.StepId}: {s.Verb} -> HTTP {s.StatusCode} ({s.ElapsedMs} ms)")
            |> String.concat " | "

        let linked = receipt.LinkedSondePath.IsSome
        let failureOrCapture =
            let failures = receipt.Steps |> List.collect _.AssertionFailures
            if not failures.IsEmpty then
                "Assertion mismatch: " + String.concat "; " failures
            elif receipt.FinalCaptures.IsEmpty then
                "No captures declared."
            else
                let caps =
                    receipt.FinalCaptures
                    |> Seq.map (fun kv ->
                        let shown = if Templates.isSecretKey kv.Key then Templates.RedactedSecretMarker else kv.Value
                        $"{kv.Key}={shown}")
                    |> String.concat ", "

                "Captured: " + caps

        { SurfaceId = "dart-tx-receipt"
          CatalogId = DartSondeCatalogId
          RootId = "root"
          Components =
            [ { Id = "root"; Kind = CardComponent "stack" }
              { Id = "stack"
                Kind = ColumnComponent [ "headerRow"; "digestLine"; "stepLine"; "captureLine"; if linked then "primaryCta" ] }
              { Id = "headerRow"; Kind = RowComponent [ "titleText"; "verdictPill" ] }
              { Id = "titleText"; Kind = TextComponent "/title" }
              { Id = "verdictPill"; Kind = StatusPillComponent "/verdictBadge" }
              { Id = "digestLine"; Kind = CodeBlockComponent "/docDigest" }
              { Id = "stepLine"; Kind = TextComponent "/stepSummary" }
              { Id = "captureLine"; Kind = TextComponent "/captureSummary" }
              if linked then
                { Id = "primaryCta"
                  Kind = PrimaryButtonComponent("/ctaLabel", "Open the linked trace without running it", "verify_linked_sonde") } ]
          DataModel =
            Map.ofList
                [ "title", $"Transaction Receipt · {receipt.DocumentPath}"
                  "verdictBadge", $"{AssayVerdict.label receipt.Verdict} · TX_OBSERVED"
                  "docDigest", DocumentDigest.value receipt.DocumentDigest
                  "stepSummary", stepSummary
                  "captureSummary", failureOrCapture
                  "ctaLabel", "Open linked trace" ] }

    let buildAgentMergeSurface (proposal: MergeProposal) : A2UiSurfaceEnvelope =
        { SurfaceId = "dart-agent-merge"
          CatalogId = DartSondeCatalogId
          RootId = "root"
          Components =
            [ { Id = "root"; Kind = CardComponent "stack" }
              { Id = "stack"
                Kind = ColumnComponent [ "headerRow"; "summaryText"; "diffPreview"; "mergeCta" ] }
              { Id = "headerRow"; Kind = RowComponent [ "titleText"; "actorPill" ] }
              { Id = "titleText"; Kind = TextComponent "/title" }
              { Id = "actorPill"; Kind = StatusPillComponent "/actorBadge" }
              { Id = "summaryText"; Kind = TextComponent "/summary" }
              { Id = "diffPreview"; Kind = CodeBlockComponent "/diffPreview" }
              { Id = "mergeCta"
                Kind =
                  PrimaryButtonComponent(
                      "/ctaLabel",
                      "Accept terminal AI agent proposal into active editor tab",
                      "accept_agent_proposal"
                  ) } ]
          DataModel =
            Map.ofList
                [ "title", $"Terminal AI Agent Co-Edit · {proposal.RelativePath}"
                  "actorBadge", $"{ActorOrigin.badge proposal.Actor} · DRAFT_PRESERVED"
                  "summary", "Your unsaved editor keystrokes were preserved while the terminal AI agent proposed an update."
                  "diffPreview", proposal.UnifiedDiffSummary
                  "ctaLabel", "Accept Agent Proposal" ] }
