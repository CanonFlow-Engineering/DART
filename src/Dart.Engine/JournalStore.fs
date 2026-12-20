namespace Dart.Engine

open System
open System.Data.Common
open System.IO
open System.Threading.Tasks
open Microsoft.Data.Sqlite
open SqlHydra.Query
open Dart.Core

/// Typed `SqlHydra.Query` v4 schema mapping for `.dart/state/dart.db` (SQLite WAL).
module DartStateSchema =
    module main =
        [<CLIMutable>]
        type JournalEntry =
            { EntryId: int64
              RelativePath: string
              Actor: string
              Operation: string
              BeforeDigest: string
              AfterDigest: string
              Summary: string
              CreatedAtUtc: string }

        let JournalEntry = table<JournalEntry>

        [<CLIMutable>]
        type DraftBuffer =
            { RelativePath: string
              BufferText: string
              UpdatedAtUtc: string }

        let DraftBuffer = table<DraftBuffer>

        [<CLIMutable>]
        type SealedBundle =
            { BundleDir: string
              BundleDigest: string
              ApprovedBy: string
              ApprovedAtUtc: string }

        let SealedBundle = table<SealedBundle>

        [<CLIMutable>]
        type AgentFeedbackEvent =
            { EventId: int64
              EventKind: string
              RelativePath: string
              PayloadJson: string
              CreatedAtUtc: string }

        let AgentFeedbackEvent = table<AgentFeedbackEvent>

/// Local SQLite WAL persistence adapter using `SqlHydra.Query` (`SqliteEmitter`) for
/// workspace provenance journal, crash-resumable drafts, operator bundle seals, and UI-to-agent feedback events.
type JournalStore private (dbFilePath: string, connectionString: string) =
    let emitter = SqliteEmitter() :> ISqlEmitter

    let openContextAsync () : Task<QueryContext> =
        task {
            let conn = new SqliteConnection(connectionString)
            do! conn.OpenAsync()
            use pragma = conn.CreateCommand()
            pragma.CommandText <- "PRAGMA journal_mode = WAL; PRAGMA busy_timeout = 3000; PRAGMA foreign_keys = ON;"
            let! _ = pragma.ExecuteNonQueryAsync()
            return new QueryContext(conn :> DbConnection, emitter)
        }

    static member InitializeAsync(workspaceRoot: string) : Task<JournalStore> =
        task {
            let stateDir = Path.Combine(workspaceRoot, ".dart", "state")
            Directory.CreateDirectory(stateDir) |> ignore
            let dbPath = Path.Combine(stateDir, "dart.db")
            let csb =
                SqliteConnectionStringBuilder(
                    DataSource = dbPath,
                    Mode = SqliteOpenMode.ReadWriteCreate,
                    Pooling = true
                )

            use conn = new SqliteConnection(csb.ConnectionString)
            do! conn.OpenAsync()
            use cmd = conn.CreateCommand()
            cmd.CommandText <-
                """
                PRAGMA journal_mode = WAL;
                PRAGMA busy_timeout = 3000;

                CREATE TABLE IF NOT EXISTS JournalEntry (
                    EntryId INTEGER PRIMARY KEY AUTOINCREMENT,
                    RelativePath TEXT NOT NULL,
                    Actor TEXT NOT NULL,
                    Operation TEXT NOT NULL,
                    BeforeDigest TEXT NOT NULL,
                    AfterDigest TEXT NOT NULL,
                    Summary TEXT NOT NULL,
                    CreatedAtUtc TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS DraftBuffer (
                    RelativePath TEXT PRIMARY KEY,
                    BufferText TEXT NOT NULL,
                    UpdatedAtUtc TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS SealedBundle (
                    BundleDir TEXT PRIMARY KEY,
                    BundleDigest TEXT NOT NULL,
                    ApprovedBy TEXT NOT NULL,
                    ApprovedAtUtc TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS AgentFeedbackEvent (
                    EventId INTEGER PRIMARY KEY AUTOINCREMENT,
                    EventKind TEXT NOT NULL,
                    RelativePath TEXT NOT NULL,
                    PayloadJson TEXT NOT NULL,
                    CreatedAtUtc TEXT NOT NULL
                );
                """

            let! _ = cmd.ExecuteNonQueryAsync()
            return JournalStore(dbPath, csb.ConnectionString)
        }

    member _.DatabasePath = dbFilePath

    member _.AppendJournalAsync
        (relativePath: string, actor: ActorOrigin, operation: string, beforeDigest: DocumentDigest, afterDigest: DocumentDigest, summary: string)
        : Task<int64> =
        task {
            let cleanSummary = SondeBridge.scrubText [] summary
            let row: DartStateSchema.main.JournalEntry =
                { EntryId = 0L
                  RelativePath = relativePath.Replace('\\', '/').TrimStart('/')
                  Actor = ActorOrigin.badge actor
                  Operation = operation
                  BeforeDigest = DocumentDigest.value beforeDigest
                  AfterDigest = DocumentDigest.value afterDigest
                  Summary = cleanSummary
                  CreatedAtUtc = DateTimeOffset.UtcNow.ToString("O") }

            return!
                insertTask openContextAsync {
                    for e in DartStateSchema.main.JournalEntry do
                    entity row
                    getId e.EntryId
                }
        }

    member _.ListRecentJournalAsync(limitCount: int) : Task<DartStateSchema.main.JournalEntry list> =
        task {
            let! rows =
                selectTask openContextAsync {
                    for e in DartStateSchema.main.JournalEntry do
                    orderByDescending e.EntryId
                    take limitCount
                }

            return Seq.toList rows
        }

    member _.SaveDraftAsync(relativePath: string, bufferText: string) : Task<unit> =
        task {
            let norm = relativePath.Replace('\\', '/').TrimStart('/')
            let! _ =
                deleteTask openContextAsync {
                    for d in DartStateSchema.main.DraftBuffer do
                    where (d.RelativePath = norm)
                }

            let row: DartStateSchema.main.DraftBuffer =
                { RelativePath = norm
                  BufferText = bufferText
                  UpdatedAtUtc = DateTimeOffset.UtcNow.ToString("O") }

            let! _ =
                insertTask openContextAsync {
                    for d in DartStateSchema.main.DraftBuffer do
                    entity row
                }

            return ()
        }

    member _.DeleteDraftAsync(relativePath: string) : Task<unit> =
        task {
            let norm = relativePath.Replace('\\', '/').TrimStart('/')
            let! _ =
                deleteTask openContextAsync {
                    for d in DartStateSchema.main.DraftBuffer do
                    where (d.RelativePath = norm)
                }

            return ()
        }

    member _.LoadAllDraftsAsync() : Task<DartStateSchema.main.DraftBuffer list> =
        task {
            let! rows =
                selectTask openContextAsync {
                    for d in DartStateSchema.main.DraftBuffer do
                    select d
                }

            return Seq.toList rows
        }

    member _.UpsertBundleSealAsync(approval: SealedBundleApproval) : Task<unit> =
        task {
            let normDir = approval.BundleRelativeDir.Replace('\\', '/').Trim('/')
            let! _ =
                deleteTask openContextAsync {
                    for s in DartStateSchema.main.SealedBundle do
                    where (s.BundleDir = normDir)
                }

            let row: DartStateSchema.main.SealedBundle =
                { BundleDir = normDir
                  BundleDigest = DocumentDigest.value approval.BundleDigest
                  ApprovedBy = approval.ApprovedBy
                  ApprovedAtUtc = approval.ApprovedAtIso }

            let! _ =
                insertTask openContextAsync {
                    for s in DartStateSchema.main.SealedBundle do
                    entity row
                }

            return ()
        }

    member _.LoadAllBundleSealsAsync() : Task<Map<string, SealedBundleApproval>> =
        task {
            let! rows =
                selectTask openContextAsync {
                    for s in DartStateSchema.main.SealedBundle do
                    select s
                }

            return
                rows
                |> Seq.choose (fun r ->
                    match DocumentDigest.parse r.BundleDigest with
                    | Ok digest ->
                        Some(
                            r.BundleDir,
                            { BundleRelativeDir = r.BundleDir
                              BundleDigest = digest
                              ApprovedBy = r.ApprovedBy
                              ApprovedAtIso = r.ApprovedAtUtc }
                        )
                    | Error _ -> None)
                |> Map.ofSeq
        }

    member _.AppendAgentFeedbackAsync(eventKind: string, relativePath: string, payloadJson: string) : Task<int64> =
        task {
            let row: DartStateSchema.main.AgentFeedbackEvent =
                { EventId = 0L
                  EventKind = eventKind
                  RelativePath = relativePath.Replace('\\', '/').TrimStart('/')
                  PayloadJson = SondeBridge.scrubText [] payloadJson
                  CreatedAtUtc = DateTimeOffset.UtcNow.ToString("O") }

            return!
                insertTask openContextAsync {
                    for ev in DartStateSchema.main.AgentFeedbackEvent do
                    entity row
                    getId ev.EventId
                }
        }

    member _.ListRecentAgentFeedbackAsync(limitCount: int) : Task<DartStateSchema.main.AgentFeedbackEvent list> =
        task {
            let! rows =
                selectTask openContextAsync {
                    for ev in DartStateSchema.main.AgentFeedbackEvent do
                    orderByDescending ev.EventId
                    take limitCount
                }

            return Seq.toList rows
        }
