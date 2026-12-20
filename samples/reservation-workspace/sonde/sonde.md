---
type: sonde.trace
grammar: sonde/v3
title: Trace a stock reservation from ledger to search index
inputs: [request_id]
---
# Where did the reservation amount change?

Read-only OKF v3 verification bundle linked to the DART reservation transaction.

```sql probe=reservation target=ledger params=request_id
SELECT REQUESTID, SKU, UNITS, PRICE, AMOUNT FROM RESERVATIONS WHERE REQUESTID=:'request_id'
[Captures]
cents: column "AMOUNT" as int
[Asserts]
rows == 1
column "REQUESTID" as string == {{request_id}}
```

```sql probe=outbox target=dispatch params=request_id
SELECT REQUESTID, EVENTID, AMOUNT, SENT FROM OUTBOX WHERE REQUESTID=:'request_id'
[Captures]
event: column "EVENTID" as string
[Asserts]
rows == 1
column "AMOUNT" as int == {{reservation.cents}}
column "SENT" as int == 1
```
