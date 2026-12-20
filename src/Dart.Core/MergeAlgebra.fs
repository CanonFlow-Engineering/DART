namespace Dart.Core

open System

type MergeProposal =
    { RelativePath: string
      Actor: ActorOrigin
      BaseDigest: DocumentDigest
      HumanDraftText: string
      AgentProposedText: string
      AgentDigest: DocumentDigest
      UnifiedDiffSummary: string }

type MergeOutcome =
    | NoOpIdentical of digest: DocumentDigest
    | FastForwardApplied of newText: string * newDigest: DocumentDigest * actor: ActorOrigin
    | AutoMergedThreeWay of mergedText: string * mergedDigest: DocumentDigest * actor: ActorOrigin
    | ConflictStagedForHuman of MergeProposal

[<RequireQualifiedAccess>]
module MergeAlgebra =
    let private normalizeLf (text: string) =
        (if isNull text then "" else text).Replace("\r\n", "\n")

    let summarizeDiff (beforeText: string) (afterText: string) : string =
        let left = (normalizeLf beforeText).Split('\n')
        let right = (normalizeLf afterText).Split('\n')
        let leftSet = Set.ofArray left
        let rightSet = Set.ofArray right
        let removed = left |> Array.filter (fun l -> not (Set.contains l rightSet)) |> Array.truncate 4
        let added = right |> Array.filter (fun r -> not (Set.contains r leftSet)) |> Array.truncate 6

        let lines =
            [ yield "@@ Agent Co-Edit Patch Summary @@"
              for r in removed do
                  if not (String.IsNullOrWhiteSpace r) then
                      yield "- " + r
              for a in added do
                  if not (String.IsNullOrWhiteSpace a) then
                      yield "+ " + a ]

        String.concat "\n" lines

    /// Attempts a deterministic non-overlapping line-level 3-way merge when base, human, and agent have identical line counts
    /// or disjoint prefix/suffix edits; returns None on any overlapping hunk so human draft preservation is guaranteed.
    let private tryDisjointThreeWay (baseText: string) (humanText: string) (agentText: string) : string option =
        let baseLines = (normalizeLf baseText).Split('\n')
        let humanLines = (normalizeLf humanText).Split('\n')
        let agentLines = (normalizeLf agentText).Split('\n')

        if baseLines.Length = humanLines.Length && baseLines.Length = agentLines.Length then
            let merged = Array.zeroCreate<string> baseLines.Length
            let mutable conflict = false

            for i = 0 to baseLines.Length - 1 do
                let b = baseLines[i]
                let h = humanLines[i]
                let a = agentLines[i]

                if h = b && a = b then
                    merged[i] <- b
                elif h <> b && a = b then
                    merged[i] <- h
                elif h = b && a <> b then
                    merged[i] <- a
                elif h = a then
                    merged[i] <- h
                else
                    conflict <- true

            if conflict then None else Some(String.concat "\n" merged)
        elif
            humanText.StartsWith(baseText, StringComparison.Ordinal)
            && not (agentText.StartsWith(baseText, StringComparison.Ordinal))
            && agentLines.Length = baseLines.Length
        then
            // Human appended lines at the end while agent edited an existing non-overlapping line earlier.
            let appendedSuffix = humanText.Substring(baseText.Length)
            Some(agentText + appendedSuffix)
        elif
            agentText.StartsWith(baseText, StringComparison.Ordinal)
            && not (humanText.StartsWith(baseText, StringComparison.Ordinal))
            && humanLines.Length = baseLines.Length
        then
            // Agent appended a new step/probe at the end while human edited an existing line earlier.
            let appendedSuffix = agentText.Substring(baseText.Length)
            Some(humanText + appendedSuffix)
        else
            None

    /// Evaluates an incoming CLI / MCP / file-watcher edit against the current open/minimized editor buffer.
    let reconcileExternalEdit
        (relativePath: string)
        (baseSavedText: string)
        (currentEditorText: string)
        (isHumanDirty: bool)
        (incomingText: string)
        (actor: ActorOrigin)
        : MergeOutcome =
        let normBase = normalizeLf baseSavedText
        let normEditor = normalizeLf currentEditorText
        let normIncoming = normalizeLf incomingText

        let editorDigest = DocumentDigest.computeUtf8 normEditor
        let incomingDigest = DocumentDigest.computeUtf8 normIncoming

        if editorDigest = incomingDigest then
            NoOpIdentical incomingDigest
        elif not isHumanDirty || normEditor = normBase then
            FastForwardApplied(normIncoming, incomingDigest, actor)
        else
            match tryDisjointThreeWay normBase normEditor normIncoming with
            | Some merged ->
                let mergedDigest = DocumentDigest.computeUtf8 merged
                AutoMergedThreeWay(merged, mergedDigest, actor)
            | None ->
                ConflictStagedForHuman
                    { RelativePath = relativePath
                      Actor = actor
                      BaseDigest = DocumentDigest.computeUtf8 normBase
                      HumanDraftText = normEditor
                      AgentProposedText = normIncoming
                      AgentDigest = incomingDigest
                      UnifiedDiffSummary = summarizeDiff normEditor normIncoming }
