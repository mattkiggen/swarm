# swarm

Cross-platform **.NET 11 Native AOT** CLI tool that manages a SQLite-backed (WAL) task queue for parallel AI coding agents, plus an interactive ANSI terminal dashboard (`--ui`).

- **True single-file binary:** SQLite `3.55.0` ([`src/Swarm/native/sqlite3.c`](src/Swarm/native/sqlite3.c)) is compiled and statically linked directly into the Native AOT executable via `<DirectPInvoke Include="e_sqlite3" />` and `<NativeLibrary>` — zero sidecar `libe_sqlite3.dylib`/`.so`/`.dll` files.
- **DAG scheduling, roles & priority:** Define task keys and `dependsOn` edges (with transactional cycle detection), route work by `role`, and claim highest-`priority` unblocked tasks first.
- **Resilience & observability:** Append-only event log (`swarm_events`), dead-PID detection (`reap --dead-pids`, `claim --reap-timeout`), blocking waits (`claim --wait`, `wait`), and dynamic `add`/`retry`/`cancel`.
- **Zero reflection JSON** via `System.Text.Json` source generation (`SwarmJsonContext`).
- **WAL-safe concurrency** with `BEGIN IMMEDIATE` / `COMMIT` transactions and `SQLITE_BUSY` retries.
- **Agent-friendly output:** valid JSON to `stdout` (exit `0`) and JSON errors to `stderr` (non-zero exit).

## Build & Publish (Native AOT)

Requires the .NET 11 SDK and platform native C compiler/linker toolchain (`clang` on macOS, `cc`/`clang` + `ar` on Linux, MSVC C++ Build Tools on Windows).

```bash
# Publish for the current platform (Release, Native AOT, single file)
dotnet publish -c Release
```

Or specify a runtime identifier explicitly:

```bash
dotnet publish src/Swarm/Swarm.csproj -c Release -r osx-arm64
dotnet publish src/Swarm/Swarm.csproj -c Release -r linux-x64
dotnet publish src/Swarm/Swarm.csproj -c Release -r win-x64
```

Output executable:

```text
src/Swarm/bin/Release/net11.0/<rid>/publish/swarm
```

`swarm` is completely standalone — copy just the single executable onto your `PATH` (no `libe_sqlite3` sidecar needed).

## How Static SQLite Linking Works

Rather than referencing the full `Microsoft.Data.Sqlite` metapackage (which pulls in dynamic `e_sqlite3` libraries for desktop OSes), [Swarm.csproj](src/Swarm/Swarm.csproj) references:

- `Microsoft.Data.Sqlite.Core` (`11.0.1`)
- `SQLitePCLRaw.core` (`3.0.5`)
- `SQLitePCLRaw.config.e_sqlite3` (`3.0.5`)

An incremental MSBuild target (`BuildStaticSqlite`) compiles the official SQLite `3.55.0` amalgamation (`src/Swarm/native/sqlite3.c`) and small platform/optional stubs (`src/Swarm/native/sqlite3_stubs.c`) into a static archive inside `obj/native/<Configuration>/<RID>/`, then links it directly into `swarm` via `<DirectPInvoke Include="e_sqlite3" />`.

## Commands

All commands default to `--db .swarm/state.db` and create parent directories automatically. `--db <path>` may be passed before or after the subcommand.

| Command | Description |
| --- | --- |
| `swarm init [--db <path>] [--no-skill] [--force]` | Initialize the database, WAL mode, schema/indexes, and install `.agents/skills/swarm/SKILL.md`. |
| `swarm seed [--file <path>] [--db <path>]` | Read a JSON array of tasks (`title`, `payload`, `maxAttempts`, `key`, `role`, `priority`, `dependsOn`) from `--file` or `stdin` and insert atomically. |
| `swarm add --title <text> [--payload <json>] [--key <key>] [--role <role>] [--priority <int>] [--max-attempts <int>] [--depends-on <k1,k2>] [--db <path>]` | Add a single task with optional DAG dependencies, role, and priority. |
| `swarm claim --worker <id> [--pid <pid>] [--role <role>] [--count <n>] [--reap-timeout <seconds>] [--dead-pids] [--wait <seconds>] [--db <path>]` | Atomically claim the highest-priority unblocked pending task(s) matching `--role` (optionally reaping stale/dead-PID tasks first and waiting for work), or return `{"task":null}`. |
| `swarm heartbeat --worker <id> --task <id> [--db <path>]` | Update `heartbeat_at` on the claimed task and `last_heartbeat` on the worker. |
| `swarm done --worker <id> --task <id> --summary <text> [--db <path>]` | Mark a task claimed by `--worker` as `done` with a result summary. |
| `swarm fail --worker <id> --task <id> --error <text> [--db <path>]` | Requeue to `pending` if `attempts < max_attempts`, otherwise mark `failed`. |
| `swarm reap [--timeout <seconds>] [--dead-pids] [--db <path>]` | Reclaim stale `claimed` tasks older than `--timeout` (default `120`s), and optionally reclaim tasks whose worker PID is no longer running. |
| `swarm retry --task <id> [--max-attempts <int>] [--db <path>]` | Requeue a `failed` or `cancelled` task back to `pending` with `attempts = 0`. |
| `swarm cancel --task <id> [--reason <text>] [--db <path>]` | Mark a `pending` or `claimed` task as `cancelled`. |
| `swarm show --task <id> [--db <path>]` | Show a task record together with its chronological event log. |
| `swarm log [--task <id>] [--limit <n>] [--db <path>]` | Show recent events (newest first) across all tasks or for one task. |
| `swarm wait [--timeout <seconds>] [--interval <ms>] [--db <path>]` | Block read-only (`PRAGMA data_version` polling, default `50`ms) until the queue is settled. |
| `swarm batch [--db <path>]` | Run an NDJSON command session over one persistent SQLite connection (zero process-spawn overhead). |
| `swarm status [--db <path>] [--ui]` | Print JSON queue status, or open the interactive ANSI dashboard with `--ui`. |
| `swarm --ui [--db <path>]` | Shorthand for `swarm status --ui [--db <path>]`. |

### DAG + Roles Example

```bash
# 1. Initialize the queue
swarm init

# 2. Seed builders and a downstream verifier (cycles roll back with "code":"cyclic_dependency")
cat <<'EOF' | swarm seed
[
  { "key": "auth-mw", "role": "builder", "priority": 10, "title": "Implement auth middleware", "payload": { "area": "api" }, "maxAttempts": 3 },
  { "key": "auth-tests", "role": "builder", "priority": 5, "title": "Add integration tests", "payload": { "area": "tests" }, "maxAttempts": 2 },
  { "key": "verify-auth", "role": "verifier", "priority": 10, "dependsOn": ["auth-mw", "auth-tests"], "title": "Verify auth changes", "payload": { "verify": "dotnet test" } }
]
EOF

# 3. Add a follow-up task dynamically
swarm add --title "Update API docs" --key api-docs --role builder --priority 1 --depends-on auth-mw --payload '{"file":"README.md"}'

# 4. Builders claim by role (highest priority first); verifier waits until dependencies unlock
# Note: omit --pid in one-shot shell calls; pass --pid only from a long-lived persistent worker process.
swarm claim --worker builder-1 --role builder --reap-timeout 120
swarm claim --worker verifier-1 --role verifier --wait 60

# 5. Heartbeat, complete, or fail
swarm heartbeat --worker builder-1 --task 1
swarm done --worker builder-1 --task 1 --summary "Added JWT middleware"
swarm fail --worker builder-2 --task 2 --error "Fixture timeout"

# 6. Recover and inspect
swarm reap --timeout 120 --dead-pids
swarm retry --task 2 --max-attempts 3
swarm cancel --task 4 --reason "Superseded"
swarm show --task 1
swarm log --limit 20
swarm wait --timeout 300 --interval 50
swarm status

# 7. High-throughput persistent NDJSON session (zero spawn overhead)
printf '%s\n' \
  '{"cmd":"add","title":"Fast task 1"}' \
  '{"cmd":"claim","worker":"fast-1"}' \
  '{"cmd":"status"}' | swarm batch
```

### Error Format

Errors return a non-zero exit code and write JSON to `stderr`:

```json
{"error":"Task 1 is not currently claimed by worker 'agent-2'.","code":"not_claimed"}
```

## Event Log & Resilience

- **Append-only audit trail (`swarm_events`):** Every `created`, `claimed`, `reaped`, `done`, `requeued`, `failed`, `retried`, and `cancelled` transition is recorded transactionally. Inspect with `swarm show --task <id>` (chronological) or `swarm log [--task <id>] [--limit <n>]` (newest first).
- **Dead-PID detection:** Pass `--pid <pid>` only from a persistent long-lived worker process (not ephemeral `$$` subshells). `swarm status` exposes `workers[].pidAlive`; `swarm reap --dead-pids` (returning `"checkedDeadPids": true`) and `swarm claim --reap-timeout <seconds> --dead-pids` reclaim tasks owned by exited processes immediately instead of waiting for heartbeat expiration. Idle workers whose PID exited cleanly show as `exited` rather than `DEAD PID`.
- **DAG integrity & visibility:** Dependencies resolve batch keys, existing DB keys, or numeric IDs inside one transaction; self-references are rejected with `"code":"invalid_dependency"` and multi-node cycles with `"code":"cyclic_dependency"`. `status.counts` includes `pending`, `claimed`, `done`, `failed`, `cancelled`, `blocked`, and `total`, and each task record exposes `key`, `role`, `priority`, `dependsOn`, and `isBlocked`.
- **Dynamic recovery:** `retry` resets `failed`/`cancelled` tasks (optionally raising `maxAttempts`), and `cancel` cleanly stops `pending`/`claimed` tasks with an optional reason.

## Interactive Dashboard (`--ui`)

Launch with `swarm --ui` or `swarm status --ui`. The dashboard adapts responsively to terminal resizes (`SIGWINCH`) across wide, medium, narrow, and short layouts, and features ordered-Bayer ANSI dithering (TrueColor RGB with 16-color and `NO_COLOR` fallbacks) across the header shimmer, gradient progress bar, queue composition ribbon, and section dividers.

| Key | Action |
| --- | --- |
| `j` / `k` or `↑` / `↓` | Move selection in list view / scroll in detail view |
| `Enter` / `Space` | Open or close task detail view (full payload, summary, error, events) |
| `Esc` / `Backspace` | Return from detail view to list view |
| `0` / `a` | Filter: all tasks |
| `1` | Filter: `pending` |
| `2` | Filter: `claimed` |
| `3` | Filter: `done` |
| `4` | Filter: `failed` |
| `5` | Filter: `cancelled` |
| `d` | Toggle ordered-Bayer ANSI dithering on/off |
| `r` | Trigger `reap` (with dead-PID check) and refresh |
| `q` / `Ctrl+C` | Quit and restore terminal state |

## Agent Skill

The agent skill at [`.agents/skills/swarm/SKILL.md`](.agents/skills/swarm/SKILL.md) is **embedded directly inside the `swarm` binary** and installed automatically when you run `swarm init` in a repository:

- `swarm init` creates `.agents/skills/swarm/SKILL.md` (`"skillAction": "created"`)
- Existing files are left untouched (`"skillAction": "exists"`)
- Pass `--force` to overwrite with the embedded version (`"skillAction": "updated"`)
- Pass `--no-skill` to skip installing the skill (`"skillAction": "skipped"`)

It teaches AI coding agents how to coordinate parallel DAG work via `swarm` (sizing/splitting disjoint tasks, seeding self-contained payloads with verifier gates, atomic role/priority claim loop, heartbeating, recovery, event inspection, and monitoring).

To install it globally in Antigravity instead:

```bash
just install-skill
# or: cp -r .agents/skills/swarm ~/.gemini/config/skills/swarm
```

## SQLite Schema & Concurrency

The schema maintains four tables: `swarm_tasks` (including `task_key`, `role`, `priority`, and `cancelled` status), `swarm_task_deps` (DAG edges), `swarm_events` (append-only event log), and `swarm_workers` (heartbeat and PID tracking).

Every read-write connection applies:

```sql
PRAGMA journal_mode = WAL;
PRAGMA busy_timeout = 5000;
PRAGMA synchronous = NORMAL;
PRAGMA foreign_keys = ON;
```

Read-only connections (`status`, `show`, `log`, `wait`, and `--ui`) use `Mode=ReadOnly` with `PRAGMA busy_timeout = 5000;` and `PRAGMA foreign_keys = ON;` so they safely read WAL databases without blocking active writers.
