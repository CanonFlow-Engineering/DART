namespace Dart.Core

open System
open System.Text.RegularExpressions

/// Presentation hints only. These never authorize a probe, resolve a variable or rewrite source.
[<RequireQualifiedAccess>]
type SyntaxRole =
    | Heading
    | Marker
    | Key
    | Keyword
    | Literal
    | Number
    | Variable
    | Comment
    | Added
    | Removed

[<Struct>]
type SyntaxSpan =
    { Start: int
      Length: int
      Role: SyntaxRole }

[<RequireQualifiedAccess>]
module Syntax =
    type private Mode = Markdown | Frontmatter | Fence of char * int | Snippet

    // Non-backtracking patterns also handle partial strings during typing.
    let private pattern expression =
        Regex(expression, RegexOptions.NonBacktracking ||| RegexOptions.CultureInvariant)

    let private variable = pattern @"\{\{\s*[\w.-]+\s*\}\}|:'[\w.-]+'"
    let private inlineCode = pattern @"`[^`\r\n]+`|\{\{\s*[\w.-]+\s*\}\}"
    let private tokens =
        pattern
            """--[ \t].*|//[ \t].*|#[ \t].*|"(?:\\.|[^"\\])*"?|'(?:''|[^'])*'?|`[^`]*`?|https?://[^\s"']+|[\p{L}_$][\w.$-]*|-?\d+(?:\.\d+)?(?:[eE][+-]?\d+)?|==|!=|>=|<=|->|[<>:=]"""

    let private lineBreaks = [| '\r'; '\n' |]
    let private separators = [| ' '; '\t' |]

    let private words =
        set [ "GET"; "HEAD"; "POST"; "PUT"; "DELETE"; "PATCH"; "OPTIONS"; "HTTP"
              "SELECT"; "DISTINCT"; "FROM"; "WHERE"; "JOIN"; "ON"; "WITH"; "AS"; "INNER"; "OUTER"
              "LEFT"; "RIGHT"; "FULL"; "AND"; "OR"; "NOT"; "IN"; "LIKE"; "IS"; "BY"; "ORDER"; "GROUP"
              "ASC"; "DESC"; "LIMIT"; "OFFSET"; "BETWEEN"; "HAVING"; "UNION"; "ALL"; "COUNT"; "SUM"
              "CASE"; "WHEN"; "THEN"; "ELSE"; "END"; "INSERT"; "UPDATE"; "INTO"; "VALUES"; "SET"
              "COLUMN"; "STATUS"; "ROWS"; "META"; "JSONPATH"; "EXISTS"; "ABSENT"; "ISNULL"; "DEADLINE"
              "STRING"; "INT"; "DECIMAL"; "BOOL"; "INSTANT"; "REQUIRE"; "QUERY"; "FRAGMENT"; "MUTATION"
              "DESCRIBE"; "TAIL"; "MAPPING"; "SEARCH"; "PTTL"; "HGET"; "RPC"; "CALL"; "GRPC"; "TOOL" ]

    let private roleOf (s: string) (m: Match) =
        let next = m.Index + m.Length
        let key =
            next < s.Length
            && (s[next] = ':' || (s[next] = '=' && (next + 1 = s.Length || s[next + 1] <> '=')))
        let word = m.Value
        match word[0] with
        | '#' | '/' -> Some SyntaxRole.Comment
        | '-' when word.StartsWith("--", StringComparison.Ordinal) -> Some SyntaxRole.Comment
        | '=' | '!' | '<' | '>' | ':' -> Some SyntaxRole.Marker
        | _ when key -> Some SyntaxRole.Key
        | '"' | '\'' | '`' -> Some SyntaxRole.Literal
        | _ when Char.IsDigit word[0] || word[0] = '-' -> Some SyntaxRole.Number
        | _ when word.Contains("://", StringComparison.Ordinal) -> Some SyntaxRole.Literal
        | _ ->
            match word.ToUpperInvariant() with
            | "TRUE" | "FALSE" | "NULL" -> Some SyntaxRole.Number
            | upper when words.Contains upper -> Some SyntaxRole.Keyword
            | _ -> None

    let private codeRuns emit offset (s: string) =
        for m in tokens.Matches s do
            match roleOf s m with
            | Some role -> emit (offset + m.Index) m.Length role
            | None -> ()

    let private lineRuns emit mode lineNumber offset (line: string) =
        let text = line.TrimStart()
        let start = offset + line.Length - text.Length
        let begins (prefix: string) = text.StartsWith(prefix, StringComparison.Ordinal)
        let fill role = emit start text.Length role
        let isMarker = begins "```" || begins "~~~"
        let delimiter = text.TrimEnd() = "---"
        match mode with
        | Markdown when lineNumber = 0 && delimiter -> fill SyntaxRole.Marker; Frontmatter
        | Frontmatter when delimiter -> fill SyntaxRole.Marker; Markdown
        | Frontmatter ->
            let colon = text.IndexOf(':')
            if begins "#" then fill SyntaxRole.Comment
            elif colon > 0 then
                emit start colon SyntaxRole.Key
                emit (start + colon) 1 SyntaxRole.Marker
                emit (start + colon + 1) (text.Length - colon - 1) SyntaxRole.Literal
            mode
        | Markdown when begins "#" -> fill SyntaxRole.Heading; mode
        | Markdown when isMarker ->
            let count = text.Length - text.TrimStart(text[0]).Length
            let stop = text.IndexOfAny(separators, count)
            let labelEnd = if stop < 0 then text.Length else stop
            emit start labelEnd SyntaxRole.Marker
            codeRuns emit (start + labelEnd) (text.Substring labelEnd)
            Fence(text[0], count)
        | Markdown ->
            for m in inlineCode.Matches text do
                let role = if m.Value[0] = '{' then SyntaxRole.Variable else SyntaxRole.Literal
                emit (start + m.Index) m.Length role
            mode
        | Fence(marker, count) when text.TrimEnd().Length >= count && text.TrimEnd().TrimStart(marker) = "" ->
            fill SyntaxRole.Marker
            Markdown
        | Snippet when begins "@@" -> fill SyntaxRole.Marker; mode
        | _ when begins "[Options]" || begins "[Captures]" || begins "[Asserts]" || begins "[Coverage]" ->
            fill SyntaxRole.Marker
            mode
        | _ ->
            let skip =
                if mode = Snippet && (begins "+ " || begins "- ") then
                    emit start 1 (if text[0] = '+' then SyntaxRole.Added else SyntaxRole.Removed)
                    2
                else 0
            codeRuns emit (start + skip) (text.Substring skip)
            mode

    /// Spans are UTF-16 offsets into the unmodified string, including CRLF. Inline bindings
    /// take precedence over the surrounding string, URL, heading or quoted SQL parameter.
    let highlight (snippet: bool) (source: string) : SyntaxSpan array =
        let spans = ResizeArray<SyntaxSpan>()
        let append start length role =
            if length > 0 then spans.Add { Start = start; Length = length; Role = role }
        let mutable mode = if snippet then Snippet else Markdown
        let mutable offset = 0
        let mutable lineNo = 0
        while offset < source.Length do
            let stop = source.IndexOfAny(lineBreaks, offset)
            let finish = if stop < 0 then source.Length else stop
            let line = source.Substring(offset, finish - offset)
            // Merge ordered, disjoint syntax runs and bindings, including standalone bindings.
            let mutable binding = variable.Match line
            let emit start length role =
                let lastEnd =
                    if spans.Count = 0 then 0
                    else
                        let last = spans[spans.Count - 1]
                        last.Start + last.Length
                let mutable pos = max start lastEnd
                while binding.Success && offset + binding.Index < start + length do
                    let first = offset + binding.Index
                    append pos (first - pos) role
                    append first binding.Length SyntaxRole.Variable
                    pos <- first + binding.Length
                    binding <- binding.NextMatch()
                append pos (start + length - pos) role
            mode <- lineRuns emit mode lineNo offset line
            emit finish 0 SyntaxRole.Literal
            offset <- finish + 1
            if offset < source.Length && source[finish] = '\r' && source[offset] = '\n' then offset <- offset + 1
            lineNo <- lineNo + 1
        spans.ToArray()
