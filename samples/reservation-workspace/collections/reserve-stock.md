---
type: dart.transaction
grammar: dart/v1
title: Reserve stock and verify cross-layer Sonde trace
inputs: [api_base, sku, units]
verify: ../sonde/sonde.md
---
# Reserve Stock Transaction

Dispatches an idempotent stock reservation against the local development API and captures `request_id` for read-only Sonde verification.

```http step=reserve_post params=api_base,sku,units
POST {{api_base}}/reservations
Content-Type: application/json
Idempotency-Key: reserve-{{sku}}-{{units}}

{"sku":"{{sku}}","units":{{units}}}
[Options]
timeout_ms: 5000
max_bytes: 65536
[Captures]
request_id: jsonpath "$.requestId" as string
amount_cents: jsonpath "$.amountCents" as int
[Asserts]
status == 201
jsonpath "$.requestId" exists
jsonpath "$.amountCents" as int >= 100
```

```http step=verify_get params=api_base
GET {{api_base}}/reservations/{{reserve_post.request_id}}
Accept: application/json
[Options]
timeout_ms: 5000
[Asserts]
status == 200
jsonpath "$.requestId" as string == {{reserve_post.request_id}}
jsonpath "$.amountCents" as int == {{reserve_post.amount_cents}}
```
