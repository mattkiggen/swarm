---
name: swarm
description: >-
  Coordinate parallel AI coding agents over a shared SQLite WAL task queue using the `swarm` CLI.
  Use this skill when work splits into independent pieces that can run in parallel, or when a second
  pair of eyes should verify the first pair's work — initializing and seeding queued tasks, claiming
  atomically, heartbeating leases, completing or failing tasks, reaping stalled workers, and
  monitoring progress with `swarm status` or `swarm --ui`.
---

# You Are the Swarm Coordinator

`swarm` is a single-file Native AOT CLI with SQLite statically linked inside it. Every non-UI command writes valid JSON to `stdout` (exit `0`) on success and a JSON error object (`{"error":"...","code":"..."}`) to `stderr` (non-zero exit) on failure.

## Core Operating Principles

### Do not do the work
Technical work goes to the swarm. A coordinator writing code is a coordinator not watching the swarm, and an unwatched swarm quietly stalls. Reading is not doing: inspect `swarm status` and worker summaries/errors, judge the outcome, and decide what happens next — that part is your job.

- Investigations, research, builds/tests, syncs, uploads, and review fixes all go to queued tasks and workers. Quick read-only lookups to answer the user are fine.
- Keep your own turns short so you stay free to respond to the user.
- When the user asks for something new mid-swarm, seed a task and assign a worker rather than doing it inline.

### Size the swarm and split without collisions
- Count genuinely independent pieces first: eight files with no shared interface split eight ways; a refactor behind one function does not split at all.
- Prefer a **lean swarm** over a crowded one — every extra worker adds coordination overhead and token cost.
- Design ownership before anyone starts: one worker per file, per target, or per question. Two workers editing the same file is a failure mode to design out up front (or isolate workers in separate git worktrees/branches).

### Include verifiers
- Pair builders with **one verifier for every two to four builders** (checking diffs, running builds/tests, and validating edge cases).
- When verification finds an issue, seed a targeted fix task for a worker instead of fixing it inline.

### Name workers for their job
Pass descriptive `--worker` IDs (e.g., `auth-builder`, `api-tests`, `verifier-1`) so `swarm status` and `swarm --ui` show who owns what at a glance.

## Prerequisites

- Ensure `swarm` is on `PATH` (or invoke it by full path).
- If not yet built:
  ```bash
  just publish            # or: dotnet publish src/Swarm/Swarm.csproj -c Release -r osx-arm64
  just install            # copies standalone binary to ~/.local/bin/swarm
  ```
- Default database path is `.swarm/state.db` (overridable on any command with `--db <path>`). Parent directories are created automatically.

## Coordinator Workflow

1. **Initialize the queue:**
   ```bash
   swarm init --db .swarm/state.db
   ```
2. **Design self-contained, disjoint tasks.** Fresh workers start with zero context from your conversation, so each task's `payload` should state what the worker owns, the relevant context, what "done" looks like, and how to verify it.
   - Required: `title`
   - Optional: `payload` (JSON object), `maxAttempts` (int, default `3`)
3. **Seed tasks in one atomic transaction** (from `--file` or `stdin`):
   ```bash
   cat <<'EOF' | swarm seed --db .swarm/state.db
   [
     {
       "title": "Implement auth middleware",
       "payload": {
         "role": "builder",
         "owns": ["src/Auth.cs"],
         "context": "Add bearer token validation using existing ITokenVerifier.",
         "doneWhen": "Invalid/missing tokens return 401; valid tokens populate User.",
         "verify": "dotnet build"
       },
       "maxAttempts": 3
     },
     {
       "title": "Add auth integration tests",
       "payload": {
         "role": "builder",
         "owns": ["tests/AuthTests.cs"],
         "context": "Cover missing, expired, malformed, and valid bearer tokens.",
         "doneWhen": "All new tests pass without modifying production files.",
         "verify": "dotnet test --filter AuthTests"
       },
       "maxAttempts": 2
     }
   ]
   EOF
   ```
4. **Spawn lean, job-named workers** matching the independent task count (plus verifiers once builders finish, or dedicated verification tasks seeded after build tasks pass).
5. **Monitor progress** without wasting turns polling in a loop:
   - Machine-readable snapshot: `swarm status --db .swarm/state.db`
   - Live dashboard for the user: `swarm --ui --db .swarm/state.db` (`q` or `Ctrl+C` to exit)
6. **Reap stalled tasks** when a worker crashes or stops heartbeating:
   ```bash
   swarm reap --timeout 120 --db .swarm/state.db
   ```
7. **Seed verifier and follow-up tasks** once builder tasks complete:
   - Assign a verifier worker (e.g., `--worker verifier-1`) to inspect diffs, run the full build/test suite, and confirm each builder's `doneWhen` criteria.
   - If verification fails, seed focused fix tasks and re-verify.
8. **Confirm clean completion:** run `swarm status --db .swarm/state.db` and verify `counts.pending == 0` and `counts.claimed == 0`. Inspect any `counts.failed > 0` items via `recentTasks[].errorMessage` before reporting back to the user.

## Worker Loop

Run this loop inside each worker agent with a descriptive, unique `WORKER_ID`:

1. **Claim atomically:**
   ```bash
   swarm claim --worker "$WORKER_ID" --pid "$$" --db .swarm/state.db
   ```
   - If the returned JSON has `"task": null`, the queue is empty — exit cleanly.
   - Otherwise record `task.id`, `task.title`, and `task.payload` (`owns`, `context`, `doneWhen`, `verify`).
2. **Execute strictly within `payload.owns`:**
   - Do not modify files outside your assigned scope; if you discover a cross-cutting blocker, fail the task with a clear error describing it so the coordinator can split or reassign work.
   - For work taking longer than ~30–60 seconds, refresh your lease periodically:
     ```bash
     swarm heartbeat --worker "$WORKER_ID" --task "$TASK_ID" --db .swarm/state.db
     ```
   - If `heartbeat` exits non-zero with `"code":"not_claimed"`, another worker or `reap` has reclaimed the task — stop immediately and loop back to `claim`.
3. **Report outcome:**
   - On success (concise, verifiable `--summary` noting files changed and checks run):
     ```bash
     swarm done --worker "$WORKER_ID" --task "$TASK_ID" --summary "$SUMMARY" --db .swarm/state.db
     ```
   - On failure (exact, actionable `--error`; auto-requeued to `pending` while `attempts < maxAttempts`, else permanently `failed`):
     ```bash
     swarm fail --worker "$WORKER_ID" --task "$TASK_ID" --error "$ERROR" --db .swarm/state.db
     ```
4. **Repeat** from step 1 until `claim` returns `{"task":null}`.

## Command Reference

| Command | Purpose |
| --- | --- |
| `swarm init [--db <path>] [--no-skill] [--force]` | Create database, enable WAL mode, apply schema & index, and install `.agents/skills/swarm/SKILL.md` in the current directory. |
| `swarm seed [--file <path>] [--db <path>]` | Insert a JSON array of tasks in a single transaction. |
| `swarm claim --worker <id> [--pid <pid>] [--db <path>]` | Atomically claim oldest `pending` task, or return `{"task":null}`. |
| `swarm heartbeat --worker <id> --task <id> [--db <path>]` | Refresh `heartbeat_at` (task) and `last_heartbeat` (worker). |
| `swarm done --worker <id> --task <id> --summary <text> [--db <path>]` | Mark a claimed task `done` (guarded by `worker_id` + `status`). |
| `swarm fail --worker <id> --task <id> --error <text> [--db <path>]` | Requeue if `attempts < max_attempts`, else mark `failed`. |
| `swarm reap [--timeout <seconds>] [--db <path>]` | Reclaim stale `claimed` tasks (default timeout `120`s). |
| `swarm status [--db <path>] [--ui]` | Print JSON status summary, or open the live ANSI dashboard. |
| `swarm --ui [--db <path>]` | Shorthand for `swarm status --ui [--db <path>]`. |

## Failure Recovery & Best Practices

- **Check exit codes before assuming ownership:** `heartbeat`, `done`, and `fail` are strictly guarded by `WHERE id = @task AND worker_id = @worker AND status = 'claimed'`. Never ignore a `not_claimed` error.
- **Tune `maxAttempts`:** Use `maxAttempts: 1` for non-idempotent or destructive steps and `2`–`3` for retryable/flaky work.
- **Safe read-only monitoring:** `swarm status` and `swarm --ui` open SQLite in `Mode=ReadOnly` WAL mode, so monitoring never blocks active writers.
- **Keep summaries factual:** Workers should report exact commands run, pass/fail outcomes, and touched file paths so the coordinator and verifiers can judge quality without redoing the work.
