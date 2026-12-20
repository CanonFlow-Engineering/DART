namespace Dart.Core

open System
open System.Text
open System.Text.RegularExpressions

type StarterTemplate =
    { Id: string
      Title: string
      SuggestedRelativePath: string
      Kind: DartDocumentKind
      Description: string
      Content: string }

[<RequireQualifiedAccess>]
module Templates =
    let private placeholderRegex =
        Regex(@"\{\{([A-Za-z_][A-Za-z0-9_.-]*)\}\}", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds 200.)

    [<Literal>]
    let RedactedSecretMarker = "[REDACTED:SECRET]"

    let isSecretKey (key: string) : bool =
        if String.IsNullOrWhiteSpace key then
            false
        else
            let lower = key.Trim().ToLowerInvariant()
            lower.StartsWith("secret.", StringComparison.Ordinal)
            || lower.Contains("token", StringComparison.Ordinal)
            || lower.Contains("password", StringComparison.Ordinal)
            || lower.Contains("api_key", StringComparison.Ordinal)
            || lower.Contains("apikey", StringComparison.Ordinal)
            || lower.Contains("client_secret", StringComparison.Ordinal)

    let extractPlaceholders (text: string) : string list =
        if String.IsNullOrEmpty text then
            []
        else
            placeholderRegex.Matches(text)
            |> Seq.cast<Match>
            |> Seq.map (fun m -> m.Groups[1].Value)
            |> Seq.distinct
            |> Seq.toList

    /// Expands `{{key}}` tokens for live execution; fails closed if any placeholder is unbound.
    let expandStrict (bindings: Map<string, string>) (templateText: string) : Result<string, string list> =
        if String.IsNullOrEmpty templateText then
            Ok ""
        else
            let missing =
                extractPlaceholders templateText
                |> List.filter (fun key -> not (Map.containsKey key bindings))

            if not missing.IsEmpty then
                Error missing
            else
                let expanded =
                    placeholderRegex.Replace(
                        templateText,
                        MatchEvaluator(fun m ->
                            let key = m.Groups[1].Value
                            bindings |> Map.tryFind key |> Option.defaultValue "")
                    )

                Ok expanded

    /// Expands `{{key}}` tokens for UI preview, logs, receipts, and MCP context while scrubbing secret keys.
    let expandRedacted (bindings: Map<string, string>) (templateText: string) : string =
        if String.IsNullOrEmpty templateText then
            ""
        else
            placeholderRegex.Replace(
                templateText,
                MatchEvaluator(fun m ->
                    let key = m.Groups[1].Value
                    if isSecretKey key then
                        RedactedSecretMarker
                    else
                        match Map.tryFind key bindings with
                        | Some value -> value
                        | None -> m.Value)
            )

[<RequireQualifiedAccess>]
module StarterTemplates =
    let restIdempotentPost: StarterTemplate =
        { Id = "rest-idempotent-post"
          Title = "REST Idempotent POST + Read-After-Write"
          SuggestedRelativePath = "collections/create-order.md"
          Kind = DartTransaction
          Description = "Dispatches an idempotent POST and verifies the persisted resource via GET, linking to Sonde."
          Content =
            String.concat
                "\n"
                [ "---"
                  "type: dart.transaction"
                  "grammar: dart/v1"
                  "title: Create order and verify read-after-write"
                  "inputs: [api_base, sku, units]"
                  "verify: ../sonde/sonde.md"
                  "---"
                  "# Create Order Transaction"
                  ""
                  "```http step=create_order params=api_base,sku,units"
                  "POST {{api_base}}/orders"
                  "Content-Type: application/json"
                  "Idempotency-Key: order-{{sku}}-{{units}}"
                  ""
                  "{\"sku\":\"{{sku}}\",\"units\":{{units}}}"
                  "[Options]"
                  "timeout_ms: 5000"
                  "max_bytes: 65536"
                  "[Captures]"
                  "order_id: jsonpath \"$.orderId\" as string"
                  "total_cents: jsonpath \"$.totalCents\" as int"
                  "[Asserts]"
                  "status == 201"
                  "jsonpath \"$.orderId\" exists"
                  "```"
                  ""
                  "```http step=get_order params=api_base"
                  "GET {{api_base}}/orders/{{create_order.order_id}}"
                  "Accept: application/json"
                  "[Options]"
                  "timeout_ms: 5000"
                  "[Asserts]"
                  "status == 200"
                  "jsonpath \"$.orderId\" as string == {{create_order.order_id}}"
                  "jsonpath \"$.totalCents\" as int == {{create_order.total_cents}}"
                  "```"
                  "" ] }

    let sondeCrossLayerTrace: StarterTemplate =
        { Id = "sonde-cross-layer-trace"
          Title = "Sonde v3 SQL + Outbox Reconciliation Trace"
          SuggestedRelativePath = "sonde/sonde.md"
          Kind = SondeTrace
          Description = "Read-only OKF v3 Sonde trace reconciling SQL ledger commitment against outbox delivery."
          Content =
            String.concat
                "\n"
                [ "---"
                  "type: sonde.trace"
                  "grammar: sonde/v3"
                  "title: Reconcile committed ledger row with outbox event"
                  "inputs: [request_id]"
                  "---"
                  "# Cross-Layer Ledger to Outbox Verification"
                  ""
                  "```sql probe=ledger_row target=ledger params=request_id"
                  "SELECT REQUESTID, AMOUNT FROM RESERVATIONS WHERE REQUESTID=:'request_id'"
                  "[Captures]"
                  "cents: column \"AMOUNT\" as int"
                  "[Asserts]"
                  "rows == 1"
                  "column \"REQUESTID\" as string == {{request_id}}"
                  "```"
                  ""
                  "```sql probe=outbox_row target=dispatch params=request_id"
                  "SELECT REQUESTID, AMOUNT, SENT FROM OUTBOX WHERE REQUESTID=:'request_id'"
                  "[Asserts]"
                  "rows == 1"
                  "column \"AMOUNT\" as int == {{ledger_row.cents}}"
                  "column \"SENT\" as int == 1"
                  "```"
                  "" ] }

    let graphqlReadOnlyQuery: StarterTemplate =
        { Id = "graphql-query-check"
          Title = "GraphQL Query with JSONPath Shape Assertions"
          SuggestedRelativePath = "collections/graphql-catalog.md"
          Kind = DartRequest
          Description = "Executes a GraphQL query with secret-redacted Authorization header and typed assertions."
          Content =
            String.concat
                "\n"
                [ "---"
                  "type: dart.request"
                  "grammar: dart/v1"
                  "title: Query catalog stock via GraphQL"
                  "inputs: [api_base, sku]"
                  "---"
                  "# GraphQL Catalog Query"
                  ""
                  "```http step=catalog_gql params=api_base,sku"
                  "POST {{api_base}}/graphql"
                  "Content-Type: application/json"
                  ""
                  "{\"query\":\"query($sku:String!){ item(sku:$sku){ sku available } }\",\"variables\":{\"sku\":\"{{sku}}\"}}"
                  "[Options]"
                  "timeout_ms: 5000"
                  "[Captures]"
                  "available_units: jsonpath \"$.data.item.available\" as int"
                  "[Asserts]"
                  "status == 200"
                  "jsonpath \"$.data.item.sku\" as string == {{sku}}"
                  "```"
                  "" ] }

    let all: StarterTemplate list =
        [ restIdempotentPost
          sondeCrossLayerTrace
          graphqlReadOnlyQuery ]

    let tryFind (templateId: string) : StarterTemplate option =
        all
        |> List.tryFind (fun t -> String.Equals(t.Id, templateId, StringComparison.OrdinalIgnoreCase))
