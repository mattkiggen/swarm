---
name: swarm
description: >-
  Coordinate parallel AI coding agents over a shared SQLite WAL task queue using the `swarm` CLI.
  Use this skill when splitting work across multiple parallel agents, seeding or claiming queued tasks,
  sending heartbeats, reporting task completion or failure, reaping stalled workers, or monitoring queue progress with `swarm status` or `swarm --ui`.
---

# Swarm Task Queue Skill

`swarm` is a single-file Native AOT CLI with SQLite statically linked inside it. Every non-UI command writes valid JSON to `stdout` (exit `0`) on success and a JSON error object (`{"error":"...","code":"..."}`) to `stderr` (non-zero exit) on failure.

## Prerequisites

- Ensure `swarm` is on `PATH` (or invoke it by full path).
- If not yet built, publish the single-file Native AOT binary from this repository:
  ```bash
  dotnet publish src/Swarm/Swarm.csproj -c Release -r osx-arm64
  # Output: src/Swarm/bin/Release/net11.0/osx-arm64/publish/swarm
  ```
- Default database path is `.swarm/state.db` (overridable on any command with `--db <path>`). Parent directories are created automatically.

## Coordinator Workflow

1. **Initialize the queue:**
   ```bash
   swarm init --db .swarm/state.db
   ```
2. **Design disjoint tasks** so parallel agents do not edit the same files concurrently (or give each worker an isolated git worktree/branch). Each task object accepts `title` (required), `payload` (optional JSON object), and `maxAttempts` (optional int, default `3`).
3. **Seed all tasks in one atomic transaction** (from `--file` or `stdin`):
   ```bash
   cat <<'EOF' | swarm seed --db .swarm/state.db
   [
     { "title": "Implement auth middleware", "payload": { "files": ["src/Auth.cs"] }, "maxAttempts": 3 },
     { "title": "Add integration tests", "payload": { "files": ["tests/AuthTests.cs"] }, "maxAttempts": 2 }
   ]
   EOF
   ```
4. **Spawn N parallel worker agents**, passing each a unique `--worker <id>` (and the shared `--db` path).
5. **Monitor progress** without polling loops inside a single worker:
   - Machine-readable snapshot: `swarm status --db .swarm/state.db`
   - Optional live dashboard for the user: `swarm --ui --db .swarm/state.db` (exit with `q` or `Ctrl+C`)
6. **Reap stalled tasks** if a worker crashes or stops heartbeating:
   ```bash
   swarm reap --timeout 120 --db .swarm/state.db
   ```
7. **Verify completion**: run `swarm status --db .swarm/state.db` and confirm `counts.pending == 0` and `counts.claimed == 0`. Inspect any `counts.failed > 0` tasks via `recentTasks[].errorMessage`.

## Worker Loop

Run this loop inside each worker agent with a unique `WORKER_ID`:

1. **Claim atomically:**
   ```bash
   swarm claim --worker "$WORKER_ID" --pid "$$" --db .swarm/state.db
   ```
   - If the returned JSON has `"task": null`, the queue is empty — exit cleanly.
   - Otherwise record `task.id`, `task.title`, and `task.payload`.
2. **Execute the task** using `task.payload`.
   - For work taking longer than ~30–60 seconds, refresh your lease periodically:
     ```bash
     swarm heartbeat --worker "$WORKER_ID" --task "$TASK_ID" --db .swarm/state.db
     ```
   - If `heartbeat` exits non-zero with `"code":"not_claimed"`, another worker or `reap` has reclaimed the task — stop working on it and loop back to `claim`.
3. **Report outcome:**
   - On success:
     ```bash
     swarm done --worker "$WORKER_ID" --task "$TASK_ID" --summary "$SUMMARY" --db .swarm/state.db
     ```
   - On failure (automatically requeued to `pending` while `attempts < maxAttempts`, else permanently `failed`):
     ```bash
     swarm fail --worker "$WORKER_ID" --task "$TASK_ID" --error "$ERROR" --db .swarm/state.db
     ```
4. **Repeat** from step 1 until `claim` returns `{"task":null}`.

## Command Reference

| Command | Purpose |
| --- | --- |
| `swarm init [--db <path>]` | Create database, enable WAL mode, apply schema & index. |
| `swarm seed [--file <path>] [--db <path>]` | Insert a JSON array of tasks in a single transaction. |
| `swarm claim --worker <id> [--pid <pid>] [--db <path>]` | Atomically claim oldest `pending` task, or return `{"task":null}`. |
| `swarm heartbeat --worker <id> --task <id> [--db <path>]` | Refresh `heartbeat_at` (task) and `last_heartbeat` (worker). |
| `swarm done --worker <id> --task <id> --summary <text> [--db <path>]` | Mark a claimed task `done` (guarded by `worker_id` + `status`). |
| `swarm fail --worker <id> --task <id> --error <text> [--db <path>]` | Requeue if `attempts < max_attempts`, else mark `failed`. |
| `swarm reap [--timeout <seconds>] [--db <path>]` | Reclaim stale `claimed` tasks (default timeout `120`s). |
| `swarm status [--db <path>] [--ui]` | Print JSON status summary, or open the live ANSI dashboard. |
| `swarm --ui [--db <path>]` | Shorthand for `swarm status --ui [--db <path>]`. |

## Best Practices & Failure Recovery

- **Check exit codes before assuming ownership:** `heartbeat`, `done`, and `fail` are strictly guarded by `WHERE id = @task AND worker_id = @worker AND status = 'claimed'`. Never ignore a `not_claimed` error.
- **Avoid conflicting edits:** Partition tasks by disjoint files, modules, or git worktrees.
- **Tune `maxAttempts`:** Use `maxAttempts: 1` for non-idempotent or destructive steps and `2`–`3` for transient/flaky tasks.
- **Safe read-only monitoring:** `swarm status` and `swarm --ui` open SQLite in `Mode=ReadOnly` WAL mode, so monitoring never blocks active writers.
