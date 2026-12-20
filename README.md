# DART — Developer API Request & Transaction Studio for Sonde A2UI

**DART (`dart`)** is a local-only **Avalonia 12 (`.NET 11.0.100`)** API transaction workbench and **Sonde A2UI v1.0** human/agent co-editing studio for the Ubuntu pilot. Windows and macOS remain planned targets.

DART pairs developer-initiated API requests and multi-step transactions (`collections/**/*.md`) with read-only **Sonde** cross-layer reconciliation bundles (`sonde/sonde.md` + `sonde/sonde.toml`), keeping mutating API dispatch strictly separated from Sonde's read-only verification guardrails.

## Ubuntu Studio · local pilot

Open a disposable workspace with synthetic data. The explorer groups request collections and Sonde traces. Drag the dividers to resize the source, inspector and evidence panes. The full source, snippets, template previews, HTTP responses and comparisons use syntax colors in both themes. Highlighting is lexical. Native layout takes over during IME composition.

| Task | How |
| --- | --- |
| Navigate | Filter files with Ctrl+P, switch tabs, or select a stage in the inspector to jump to its line. |
| Edit | Use Ctrl+F to find and replace a selection, Ctrl+Space for placeholders and snippets, and Ctrl+S to save. Preview a starter before creating a file. An existing tab opens without replacement. |
| Make room | Toggle the explorer with Ctrl+B, the inspector with Ctrl+I and the bottom pane with Ctrl+J. |
| Run a request | Fill the declared inputs. Run the visible buffer with Ctrl+Enter. Inspect stage timing, status, bytes, captures, selected response headers and scrubbed body previews. Expand valid JSON to browse its fields. |
| Investigate | Open the linked trace with the numeric request ID. Review the saved digest and explicitly approve it. Verify separately. Select a mismatch to jump to its assertion. |
| Compare | Inspect your current text beside the saved file or the incoming proposal. Both resolution buttons save the selected version. Session history holds summaries from the last 12 runs. |

The shipped Markdown example requires an API endpoint and synthetic SQLite fixtures. It contains no running API. In the reservation fixture, `71007` identifies the outbox discrepancy of 2,399 versus 2,400 cents. Change the ID to `71001` to check a matching case. A successful HTTP transaction alone says nothing about the outbox.

### Pilot boundaries

- Approving a digest runs no queries. Source or input changes make earlier results stale. Input values remain local to the window. Treat receipts and captures as sensitive. The local scrubbed preview limit is 4,096 UTF-16 units per response. Redaction cannot identify every sensitive value.
- The Ubuntu pilot uses a restricted local SQLite profile. Use an unprivileged Linux process and frozen, non-writable `.sqlite` files in `sonde/` or the sibling `fixtures/`. Every declared target must pass metadata and connection checks before business queries. Unsupported assertions, missing inputs and incomplete targets block the plan. The local subset supports row and column equality. Use native Sonde for registered v3 plans and broader validation. Matching a definition digest alone cannot certify a bundle.
- The editor and cooperating CLI share a workspace writer lock. A timeout can leave a live request in flight. Check the current state before retrying. Pending proposals use reserved `.pending/` draft keys in the existing local journal. Do not open the same journal with an older build. Keep independent copies for concurrent edits made outside DART.
- This is a synthetic Ubuntu pilot. Production authorization, idle MCP push, unrestricted cross-store diagnostics, offline export, empirical accessibility, large-workspace latency and macOS or Windows qualification remain outside its verified scope.

## Architecture

The native Avalonia shell uses C# 15. F# 11 implements document processing, the HTTP transaction runner, the local trace adapter, CLI and MCP. Local changes use the SQLite WAL journal through SqlHydra.Query. IPC uses a local Unix socket or current-user named pipe. No cloud workspace is required.

## Build, Test & Verify (Ubuntu Pilot)

```bash
export PATH="/home/arun/.cache/fsassay-refresh/sdk-11.0.100:$PATH"
export DOTNET_ROOT="/home/arun/.cache/fsassay-refresh/sdk-11.0.100"

dotnet build Dart.CSharp.slnx -c Release
dotnet build Dart.FSharp.slnx -c Release

bash eng/run-ui-tests.sh
bash eng/run-fsharp-tests.sh
bash eng/verify-assays.sh
```

## CLI & MCP Quick Reference

```bash
# Inspect workspace collections, Sonde traces, and active human/agent context
dotnet src/Dart.Cli/bin/Release/net11.0/dart.dll list --workspace samples/reservation-workspace

# Check dart/v1 transactions and read-only sonde/v3 traces without executing writes
dotnet src/Dart.Cli/bin/Release/net11.0/dart.dll check --workspace samples/reservation-workspace

# Create or update a request or sonde.md (routes over local socket if GUI is open/minimized, or atomic CAS disk if closed)
dotnet src/Dart.Cli/bin/Release/net11.0/dart.dll template --id rest-idempotent-post --out collections/orders.md --workspace samples/reservation-workspace

# Start the bidirectional stdio MCP v2 server for terminal TUI AI agents
dotnet src/Dart.Cli/bin/Release/net11.0/dart.dll mcp --workspace samples/reservation-workspace
```

## License

DART is licensed under the [Apache License, Version 2.0](LICENSE).
