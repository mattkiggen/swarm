# swarm

Cross-platform **.NET 11 Native AOT** CLI tool that manages a SQLite-backed (WAL) task queue for parallel AI coding agents, plus a live ANSI terminal dashboard (`--ui`).

- **True single-file binary:** SQLite `3.55.0` ([`src/Swarm/native/sqlite3.c`](src/Swarm/native/sqlite3.c)) is compiled and statically linked directly into the Native AOT executable via `<DirectPInvoke Include="e_sqlite3" />` and `<NativeLibrary>` — zero sidecar `libe_sqlite3.dylib`/`.so`/`.dll` files.
- **Zero reflection JSON** via `System.Text.Json` source generation (`SwarmJsonContext`).
- **WAL-safe concurrency** with `BEGIN IMMEDIATE` / `COMMIT` transactions and `SQLITE_BUSY` retries.
- **Native AOT friendly** manual CLI parser and built-in ANSI escape dashboard (no heavy TUI dependencies).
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
| `swarm init [--db <path>] [--no-skill] [--force]` | Initialize the database, WAL mode, tables, index, and install `.agents/skills/swarm/SKILL.md` in the current directory. |
| `swarm seed [--file <path>] [--db <path>]` | Read a JSON array of tasks from `--file` or `stdin` and insert them in a single transaction. |
| `swarm claim --worker <id> [--pid <pid>] [--db <path>]` | Atomically claim the oldest pending task inside `BEGIN IMMEDIATE`, or return `{"task":null}`. |
| `swarm heartbeat --worker <id> --task <id> [--db <path>]` | Update `heartbeat_at` on the claimed task and `last_heartbeat` on the worker. |
| `swarm done --worker <id> --task <id> --summary <text> [--db <path>]` | Mark a task claimed by `--worker` as `done` with a result summary. |
| `swarm fail --worker <id> --task <id> --error <text> [--db <path>]` | Requeue to `pending` if `attempts < max_attempts`, otherwise mark `failed`. |
| `swarm reap [--timeout <seconds>] [--db <path>]` | Reclaim stale `claimed` tasks whose heartbeat is older than `--timeout` (default `120`s). |
| `swarm status [--db <path>] [--ui]` | Print JSON queue status, or open the live ANSI dashboard with `--ui`. |
| `swarm --ui [--db <path>]` | Shorthand for `swarm status --ui [--db <path>]`. |

### Examples

```bash
# 1. Initialize the queue
swarm init

# 2. Seed tasks from stdin (or --file tasks.json)
cat <<'EOF' | swarm seed
[
  { "title": "Implement auth middleware", "payload": { "area": "api" }, "maxAttempts": 3 },
  { "title": "Add integration tests", "payload": { "area": "tests" }, "maxAttempts": 2 }
]
EOF

# 3. Claim a task
swarm claim --worker agent-1 --pid $$
# {"task":{"id":1,"title":"Implement auth middleware","payload":{"area":"api"},"status":"claimed","workerId":"agent-1","attempts":1,"maxAttempts":3,...}}

# 4. Keep the lease alive during long work
swarm heartbeat --worker agent-1 --task 1

# 5. Complete or fail the task
swarm done --worker agent-1 --task 1 --summary "Added JWT middleware and unit tests"
swarm fail --worker agent-2 --task 2 --error "Timed out waiting for fixture"

# 6. Reap stalled workers and inspect status
swarm reap --timeout 120
swarm status

# 7. Watch live dashboard (press q or Ctrl+C to exit)
swarm --ui
```

### Error Format

Errors return a non-zero exit code and write JSON to `stderr`:

```json
{"error":"Task 1 is not currently claimed by worker 'agent-2'.","code":"not_claimed"}
```

## Agent Skill

The agent skill at [`.agents/skills/swarm/SKILL.md`](.agents/skills/swarm/SKILL.md) is **embedded directly inside the `swarm` binary** and installed automatically when you run `swarm init` in a repository:

- `swarm init` creates `.agents/skills/swarm/SKILL.md` (`"skillAction": "created"`)
- Existing files are left untouched (`"skillAction": "exists"`)
- Pass `--force` to overwrite with the embedded version (`"skillAction": "updated"`)
- Pass `--no-skill` to skip installing the skill (`"skillAction": "skipped"`)

It teaches AI coding agents how to coordinate parallel work via `swarm` (sizing/splitting disjoint tasks, seeding self-contained payloads, atomic claim loop, heartbeating, verification, completion/failure handling, reaping stalled workers, and monitoring progress).

To install it globally in Antigravity instead:

```bash
just install-skill
# or: cp -r .agents/skills/swarm ~/.gemini/config/skills/swarm
```

## SQLite Schema

Every read-write connection applies:

```sql
PRAGMA journal_mode = WAL;
PRAGMA busy_timeout = 5000;
PRAGMA synchronous = NORMAL;
PRAGMA foreign_keys = ON;
```

Read-only connections (`status` and `--ui`) use `Mode=ReadOnly` with `PRAGMA busy_timeout = 5000;` and `PRAGMA foreign_keys = ON;` so they safely read WAL databases without requiring write access.
