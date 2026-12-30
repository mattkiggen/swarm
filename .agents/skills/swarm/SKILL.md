---
name: swarm
description: >-
  Coordinate parallel AI coding agents over a shared SQLite WAL task queue using the `swarm` CLI.
  Use this skill when work splits into independent pieces that can run in parallel or form a DAG
  with verifier gates — initializing, seeding/adding tasks, claiming atomically by role and
  priority, heartbeating leases, completing/failing/retrying/cancelling, inspecting events, reaping
  stalled or dead-PID workers, and monitoring with `swarm status` or `swarm --ui`.
---

# You Are the Swarm Coordinator

`swarm` is a single-file Native AOT CLI with SQLite statically linked inside it. Non-UI commands write valid JSON to `stdout` (exit `0`) and `{"error":"...","code":"..."}` to `stderr` (non-zero exit) on failure.

## Core Operating Principles

### Do not do the work
Technical work goes to the swarm. A coordinator writing code is a coordinator not watching the swarm, and an unwatched swarm quietly stalls. Reading is not doing: inspect `swarm status`, `show`, and `log`, judge outcomes, and decide what happens next.

- Investigations, research, builds/tests, syncs, uploads, and review fixes go to queued tasks and workers. Quick read-only lookups to answer the user are fine.
- Keep your own turns short so you stay free to respond to the user.
- When the user asks for something new mid-swarm, use `swarm add` or `swarm seed` instead of doing it inline.

### Size the swarm and split without collisions
- Count genuinely independent pieces first; prefer a **lean swarm** over a crowded one.
- Design ownership before anyone starts: one worker per file, per target, or per question. Avoid two workers editing the same file (or isolate them in separate worktrees/branches).

### Include verifiers
- Pair builders with **one verifier for every two to four builders** (checking diffs, running builds/tests, validating edge cases).
- Wire verifier tasks directly in the DAG using `key`, `role: "verifier"`, and `dependsOn` so they unlock automatically when builders finish.
- When verification finds an issue, add a targeted fix task instead of fixing it inline.

### Name workers for their job
Pass descriptive `--worker` IDs (e.g., `auth-builder`, `api-tests`, `verifier-1`) so `swarm status` and `swarm --ui` show who owns what at a glance.

## Prerequisites

- Ensure `swarm` is on `PATH` (or invoke by full path). If not built yet: `just publish && just install`.
- Default DB is `.swarm/state.db` (overridable with `--db <path>`); parent directories are created automatically.

## Coordinator Workflow

1. **Initialize the queue:**
   ```bash
   swarm init --db .swarm/state.db
   ```
2. **Design self-contained, disjoint tasks.** Fresh workers start with zero conversation context, so each `payload` should state `owns`, `context`, `doneWhen`, and `verify`.
   - Required: `title`
   - Optional: `payload` (JSON object), `maxAttempts` (int, default `3`), `key` (unique string for dependencies), `role` (worker filter), `priority` (int, higher claimed first, default `0`), `dependsOn` (array of task keys or numeric IDs).
3. **Seed a DAG atomically** (from `--file` or `stdin`; cycles are rejected and rolled back with `"code":"cyclic_dependency"`):
   ```bash
   cat <<'EOF' | swarm seed --db .swarm/state.db
   [
     {
       "key": "auth-mw",
       "role": "builder",
       "priority": 10,
       "title": "Implement auth middleware",
       "payload": {
         "owns": ["src/Auth.cs"],
         "context": "Add bearer token validation using ITokenVerifier.",
         "doneWhen": "Missing/invalid tokens return 401; valid tokens populate User.",
         "verify": "dotnet build"
       },
       "maxAttempts": 3
     },
     {
       "key": "auth-tests",
       "role": "builder",
       "priority": 10,
       "title": "Add auth integration tests",
       "payload": {
         "owns": ["tests/AuthTests.cs"],
         "context": "Cover missing, expired, malformed, and valid bearer tokens.",
         "doneWhen": "All new tests pass without modifying production files.",
         "verify": "dotnet test --filter AuthTests"
       },
       "maxAttempts": 2
     },
     {
       "key": "verify-auth",
       "role": "verifier",
       "priority": 5,
       "dependsOn": ["auth-mw", "auth-tests"],
       "title": "Verify auth changes and run full suite",
       "payload": {
         "owns": [],
         "context": "Review diffs for auth-mw and auth-tests against doneWhen criteria.",
         "doneWhen": "Diffs are clean and full build/test suite passes.",
         "verify": "dotnet build && dotnet test"
       },
       "maxAttempts": 2
     }
   ]
   EOF
   ```
   - Add follow-up or fix tasks mid-run with `swarm add --title <text> [--payload <json>] [--key <key>] [--role <role>] [--priority <int>] [--max-attempts <int>] [--depends-on <k1,k2>]`.
4. **Spawn lean, job-named workers** matching independent tasks and roles. Builders claim with `--role builder`; verifiers claim with `--role verifier` (optionally `--wait <seconds>` to block until dependencies unlock).
5. **Monitor progress** without polling in a loop:
   - Wait until settled: `swarm wait --timeout 300 --interval 50 --db .swarm/state.db`
   - Snapshot JSON: `swarm status --db .swarm/state.db` (`counts` has `pending`, `claimed`, `done`, `failed`, `cancelled`, `blocked`, `total`; `workers[].pidAlive` reports live PIDs; tasks expose `key`, `role`, `priority`, `dependsOn`, `isBlocked`)
   - Inspect details/history: `swarm show --task <id>` (task + chronological events) and `swarm log [--task <id>] [--limit <n>]` (latest events)
   - Live ANSI dashboard: `swarm --ui --db .swarm/state.db` (polls `PRAGMA data_version` every 100ms)
6. **Recover stalled or failed work:**
   - Reap stale/crashed workers: `swarm reap --timeout 120 --dead-pids --db .swarm/state.db` (`checkedDeadPids: true`)
   - Auto-reap opportunistically on claim: `swarm claim --worker "$ID" --reap-timeout 120` (add `--dead-pids` only when workers pass persistent PIDs)
   - Requeue a failed/cancelled task: `swarm retry --task <id> [--max-attempts <int>]`
   - Stop a pending/claimed task: `swarm cancel --task <id> [--reason <text>]`
7. **Confirm clean completion:** verify `counts.pending == 0` and `counts.claimed == 0` (or `swarm wait` returned `"settled": true`). Inspect any `failed`/`cancelled`/`blocked` tasks via `swarm show --task <id>` before reporting back.

## Worker Loop

1. **Claim atomically** (optionally filtering by `--role`, claiming a batch with `--count <n>`, auto-reaping with `--reap-timeout`, and waiting with `--wait`):
   ```bash
   swarm claim --worker "$WORKER_ID" --role "$ROLE" --reap-timeout 120 --wait 30 --db .swarm/state.db
   ```
   - Omit `--pid` from one-shot shell tool calls (where `$$` is an ephemeral subshell PID that exits right after `claim` returns); pass `--pid <pid>` only from a long-lived persistent worker process.
   - For high-throughput orchestration (zero process-spawn overhead), stream NDJSON commands over a persistent SQLite connection with `swarm batch --db .swarm/state.db`.
   - If `"task": null`, nothing claimable remains — exit cleanly.
   - Otherwise read `task.id`, `task.title`, `task.key`, `task.role`, `task.priority`, `task.dependsOn`, and `task.payload`.
2. **Execute strictly within `payload.owns`:**
   - If blocked by an out-of-scope issue, fail the task with a clear error so the coordinator can split or add work.
   - Refresh your lease every ~30–60s on long tasks:
     ```bash
     swarm heartbeat --worker "$WORKER_ID" --task "$TASK_ID" --db .swarm/state.db
     ```
   - If `heartbeat` exits non-zero with `"code":"not_claimed"`, stop immediately and loop back to `claim`.
3. **Report outcome:**
   - Success (concise, verifiable `--summary` with files changed and checks run):
     ```bash
     swarm done --worker "$WORKER_ID" --task "$TASK_ID" --summary "$SUMMARY" --db .swarm/state.db
     ```
   - Failure (exact `--error`; auto-requeues while `attempts < maxAttempts`, else marks `failed`):
     ```bash
     swarm fail --worker "$WORKER_ID" --task "$TASK_ID" --error "$ERROR" --db .swarm/state.db
     ```
4. **Repeat** from step 1 until `claim` returns `{"task":null}`.

## Command Reference

| Command | Purpose |
| --- | --- |
| `swarm init [--db <path>] [--no-skill] [--force]` | Create DB (WAL), apply schema/indexes, install `SKILL.md`. |
| `swarm seed [--file <path>] [--db <path>]` | Insert a JSON task array atomically (with DAG validation). |
| `swarm add --title <text> [--payload <json>] [--key <key>] [--role <role>] [--priority <int>] [--max-attempts <int>] [--depends-on <k1,k2>] [--db <path>]` | Insert a single task with optional DAG deps, role, and priority. |
| `swarm claim --worker <id> [--pid <pid>] [--role <role>] [--count <n>] [--reap-timeout <seconds>] [--dead-pids] [--wait <seconds>] [--db <path>]` | Atomically claim highest-priority unblocked task(s) (or `{"task":null}`). |
| `swarm heartbeat --worker <id> --task <id> [--db <path>]` | Refresh task and worker heartbeat timestamps. |
| `swarm done --worker <id> --task <id> --summary <text> [--db <path>]` | Mark claimed task `done` (guarded by worker + status). |
| `swarm fail --worker <id> --task <id> --error <text> [--db <path>]` | Requeue if `attempts < maxAttempts`, else mark `failed`. |
| `swarm reap [--timeout <seconds>] [--dead-pids] [--db <path>]` | Reclaim stale tasks (default `120`s) and optionally dead worker PIDs. |
| `swarm retry --task <id> [--max-attempts <int>] [--db <path>]` | Requeue a `failed` or `cancelled` task to `pending`. |
| `swarm cancel --task <id> [--reason <text>] [--db <path>]` | Cancel a `pending` or `claimed` task. |
| `swarm show --task <id> [--db <path>]` | Show full task record and chronological event log. |
| `swarm log [--task <id>] [--limit <n>] [--db <path>]` | Show recent events across all tasks or one task. |
| `swarm wait [--timeout <seconds>] [--interval <ms>] [--db <path>]` | Block read-only until queue is settled (default `50`ms `data_version` poll). |
| `swarm batch [--db <path>]` | Stream NDJSON commands over a single persistent SQLite connection. |
| `swarm status [--db <path>] [--ui]` | Print JSON status snapshot, or open live dashboard. |
| `swarm --ui [--db <path>]` | Shorthand for `swarm status --ui [--db <path>]`. |

## Interactive `--ui` Controls

`j`/`k` or `↑`/`↓` move/scroll · `Enter`/`Space` open/close detail view (full payload, summary, error, events) · `Esc`/`Backspace` back to list · `0`/`a` all · `1` pending · `2` claimed · `3` done · `4` failed · `5` cancelled · `d` toggle ANSI dithering · `r` reap (with dead PID check) · `q`/`Ctrl+C` quit. Resizes responsively on `SIGWINCH`.

## Failure Recovery & Best Practices

- **Guard ownership:** `heartbeat`, `done`, and `fail` require `worker_id` + `status = 'claimed'`. Never ignore `not_claimed`.
- **PID tracking:** Pass `--pid <pid>` only from a persistent long-lived worker process — never pass `--pid "$$"` from a one-shot shell call, or the PID exits immediately after `claim`. `reap --dead-pids` (and `claim --reap-timeout <sec> --dead-pids`) reclaims tasks owned by dead PIDs; idle workers whose PID exited show as `exited` rather than `DEAD PID`.
- **Tune `maxAttempts`:** Use `1` for non-idempotent/destructive steps and `2`–`3` for retryable work; use `retry` to recover manually after fixing root causes.
- **Check `blocked` counts:** If `counts.blocked > 0` while `claimed == 0`, inspect failed/cancelled upstream dependencies with `show` or `log`.
- **Read-only monitoring:** `status`, `show`, `log`, `wait`, and `--ui` open SQLite in `Mode=ReadOnly` WAL mode and never block writers.
