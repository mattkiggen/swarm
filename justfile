rid_os := if os() == "macos" { "osx" } else if os() == "windows" { "win" } else { "linux" }
rid_arch := if arch() == "aarch64" { "arm64" } else if arch() == "x86_64" { "x64" } else { arch() }
default_rid := rid_os + "-" + rid_arch
bin_ext := if os() == "windows" { ".exe" } else { "" }
project := "src/Swarm/Swarm.csproj"
install_dir := home_directory() / ".local/bin"

# List available recipes
default:
    @just --list

# Build managed IL (fast compile check)
build:
    dotnet build {{project}}

# Publish single-file Native AOT binary with statically linked SQLite
publish rid=default_rid:
    dotnet publish {{project}} -c Release -r {{rid}}
    @ls -lh "src/Swarm/bin/Release/net11.0/{{rid}}/publish/swarm{{bin_ext}}"

# Build and install the standalone swarm binary (defaults to ~/.local/bin)
install dir=install_dir rid=default_rid: (publish rid)
    mkdir -p "{{dir}}"
    cp "src/Swarm/bin/Release/net11.0/{{rid}}/publish/swarm{{bin_ext}}" "{{dir}}/swarm{{bin_ext}}"
    @if [ "{{bin_ext}}" = "" ]; then chmod +x "{{dir}}/swarm{{bin_ext}}"; fi
    @echo "Installed {{dir}}/swarm{{bin_ext}}"

# Install the reusable swarm agent skill (defaults to ~/.gemini/config/skills/swarm)
install-skill dir=(home_directory() / ".gemini/config/skills"):
    mkdir -p "{{dir}}"
    rm -rf "{{dir}}/swarm"
    cp -r .agents/skills/swarm "{{dir}}/swarm"
    @echo "Installed skill to {{dir}}/swarm"

# Run end-to-end smoke tests against an isolated copy of the standalone binary
smoke rid=default_rid:
    #!/usr/bin/env python3
    import json
    import os
    import select
    import shutil
    import stat
    import subprocess
    import sys
    import tempfile
    import time
    from concurrent.futures import ThreadPoolExecutor

    src_bin = os.path.abspath("src/Swarm/bin/Release/net11.0/{{rid}}/publish/swarm{{bin_ext}}")
    if not os.path.isfile(src_bin):
        sys.exit(f"Binary not found: {src_bin}. Run `just publish {{rid}}` first.")

    tmp = tempfile.mkdtemp(prefix="swarm-smoke-")
    bin_dir = os.path.join(tmp, "bin")
    os.makedirs(bin_dir, exist_ok=True)
    bin_name = "swarm{{bin_ext}}"
    bin_path = os.path.join(bin_dir, bin_name)
    shutil.copy2(src_bin, bin_path)
    if os.name != "nt":
        os.chmod(bin_path, os.stat(bin_path).st_mode | stat.S_IXUSR)
    assert os.listdir(bin_dir) == [bin_name], f"Unexpected files in bin_dir: {os.listdir(bin_dir)}"

    db = os.path.join(tmp, "nested", "state.db")

    def run(args, stdin_text=None, expect_ok=True):
        res = subprocess.run(
            [bin_path] + args,
            cwd=tmp,
            input=stdin_text,
            capture_output=True,
            text=True,
            timeout=15,
        )
        if expect_ok and res.returncode != 0:
            raise AssertionError(f"Expected 0 for {args}, got {res.returncode}\nSTDOUT: {res.stdout}\nSTDERR: {res.stderr}")
        if not expect_ok and res.returncode == 0:
            raise AssertionError(f"Expected non-zero for {args}, got 0\nSTDOUT: {res.stdout}")
        return res

    try:
        print(f"Testing standalone binary: {bin_path} ({os.path.getsize(bin_path)} bytes)")

        init_data = json.loads(run(["init", "--db", db]).stdout)
        assert init_data["ok"] is True and init_data["journalMode"].lower() == "wal", init_data
        assert init_data["skill"] == ".agents/skills/swarm/SKILL.md" and init_data["skillAction"] == "created", init_data
        skill_file = os.path.join(tmp, ".agents", "skills", "swarm", "SKILL.md")
        assert os.path.isfile(skill_file), "Expected SKILL.md to be created by swarm init"
        with open(skill_file, "r", encoding="utf-8") as f:
            skill_text = f.read()
        assert skill_text.startswith("---\nname: swarm"), f"Unexpected SKILL.md header: {skill_text[:60]!r}"

        with open(skill_file, "w", encoding="utf-8") as f:
            f.write("CUSTOM_MARKER")
        init_exists = json.loads(run(["init", "--db", db]).stdout)
        assert init_exists["skill"] == ".agents/skills/swarm/SKILL.md" and init_exists["skillAction"] == "exists", init_exists
        with open(skill_file, "r", encoding="utf-8") as f:
            assert f.read() == "CUSTOM_MARKER", "swarm init should not overwrite existing SKILL.md without --force"

        init_updated = json.loads(run(["init", "--db", db, "--force"]).stdout)
        assert init_updated["skill"] == ".agents/skills/swarm/SKILL.md" and init_updated["skillAction"] == "updated", init_updated
        with open(skill_file, "r", encoding="utf-8") as f:
            assert f.read().startswith("---\nname: swarm"), "swarm init --force should restore embedded SKILL.md"

        init_skip = json.loads(run(["init", "--db", db, "--no-skill"]).stdout)
        assert init_skip["skill"] is None and init_skip["skillAction"] == "skipped", init_skip

        seed_file = os.path.join(tmp, "tasks.json")
        with open(seed_file, "w") as f:
            json.dump([
                {"title": "Task A (done)", "payload": {"k": "a"}, "maxAttempts": 3},
                {"title": "Task B (requeue fail)", "payload": {"k": "b"}, "maxAttempts": 3},
                {"title": "Task C (reap timeout)", "payload": {"k": "c"}, "maxAttempts": 3},
            ], f)
        s1 = json.loads(run(["seed", "--file", seed_file, "--db", db]).stdout)
        assert s1["ok"] is True and s1["seeded"] == 3, s1

        stdin_tasks = json.dumps([
            {"title": "Task D (permanent fail)", "payload": {"k": "d"}, "maxAttempts": 1},
            {"title": "Task E (drain)", "payload": {"k": "e"}, "maxAttempts": 2},
        ])
        s2 = json.loads(run(["seed", "--db", db], stdin_text=stdin_tasks).stdout)
        assert s2["ok"] is True and s2["seeded"] == 2, s2

        with ThreadPoolExecutor(max_workers=3) as ex:
            results = list(ex.map(lambda i: run(["claim", "--worker", f"w{i}", "--pid", str(1000 + i), "--db", db]), [1, 2, 3]))
        claims = [json.loads(x.stdout)["task"] for x in results]
        assert all(c is not None for c in claims), claims
        assert len({c["id"] for c in claims}) == 3, f"Duplicate IDs: {[c['id'] for c in claims]}"
        by_worker = {c["workerId"]: c for c in claims}
        t1, t2, t3 = by_worker["w1"]["id"], by_worker["w2"]["id"], by_worker["w3"]["id"]

        hb = json.loads(run(["heartbeat", "--worker", "w1", "--task", str(t1), "--db", db]).stdout)
        assert hb["ok"] is True
        hb_bad = json.loads(run(["heartbeat", "--worker", "w2", "--task", str(t1), "--db", db], expect_ok=False).stderr)
        assert hb_bad["code"] == "not_claimed", hb_bad

        dn = json.loads(run(["done", "--worker", "w1", "--task", str(t1), "--summary", "Completed cleanly", "--db", db]).stdout)
        assert dn["status"] == "done", dn

        fl = json.loads(run(["fail", "--worker", "w2", "--task", str(t2), "--error", "Transient error", "--db", db]).stdout)
        assert fl["requeued"] is True and fl["status"] == "pending", fl

        time.sleep(2.1)
        rp = json.loads(run(["reap", "--timeout", "1", "--db", db]).stdout)
        assert rp["reaped"] >= 1 and t3 in rp["taskIds"], rp

        for _ in range(10):
            task = json.loads(run(["claim", "--worker", "w-drain", "--pid", "2000", "--db", db]).stdout)["task"]
            if task is None:
                break
            if task["maxAttempts"] == 1:
                pf = json.loads(run(["fail", "--worker", "w-drain", "--task", str(task["id"]), "--error", "Fatal error", "--db", db]).stdout)
                assert pf["requeued"] is False and pf["status"] == "failed", pf
            else:
                run(["done", "--worker", "w-drain", "--task", str(task["id"]), "--summary", "Drained", "--db", db])

        empty = json.loads(run(["claim", "--worker", "w-drain", "--db", db]).stdout)
        assert empty == {"task": None}, empty

        st = json.loads(run(["status", "--db", db]).stdout)
        assert st["counts"] == {
            "pending": 0,
            "claimed": 0,
            "done": 4,
            "failed": 1,
            "cancelled": 0,
            "blocked": 0,
            "total": 5,
        }, st["counts"]
        assert st["progressPercent"] == 80.0, st["progressPercent"]

        if sys.platform != "win32":
            import fcntl
            import pty
            import signal
            import struct
            import termios

            master_fd, slave_fd = pty.openpty()
            fcntl.ioctl(slave_fd, termios.TIOCSWINSZ, struct.pack("HHHH", 32, 120, 0, 0))
            proc = subprocess.Popen(
                [bin_path, "--ui", "--db", db],
                cwd=tmp,
                stdin=slave_fd,
                stdout=slave_fd,
                stderr=slave_fd,
                close_fds=True,
            )
            os.close(slave_fd)
            chunks = []
            start = time.time()
            actions = [
                (0.35, ("resize", 16, 52)),
                (0.65, ("resize", 38, 140)),
                (0.95, ("key", b"d")),
                (1.15, ("key", b"d")),
                (1.35, ("key", b"j")),
                (1.55, ("key", b"\r")),
                (1.85, ("key", b"\x1b")),
                (2.05, ("key", b"1")),
                (2.25, ("key", b"0")),
                (2.45, ("key", b"q")),
            ]
            next_action = 0
            while True:
                elapsed = time.time() - start
                if next_action < len(actions) and elapsed >= actions[next_action][0]:
                    kind, val = actions[next_action][1][0], actions[next_action][1][1:]
                    if kind == "resize":
                        rows, cols = val
                        fcntl.ioctl(master_fd, termios.TIOCSWINSZ, struct.pack("HHHH", rows, cols, 0, 0))
                        try:
                            os.kill(proc.pid, signal.SIGWINCH)
                        except OSError:
                            pass
                    else:
                        os.write(master_fd, val[0])
                    next_action += 1
                rlist, _, _ = select.select([master_fd], [], [], 0.05)
                if rlist:
                    try:
                        c = os.read(master_fd, 4096)
                        if not c:
                            break
                        chunks.append(c)
                    except OSError:
                        break
                if proc.poll() is not None:
                    while True:
                        rlist, _, _ = select.select([master_fd], [], [], 0.05)
                        if not rlist:
                            break
                        try:
                            c = os.read(master_fd, 4096)
                            if not c:
                                break
                            chunks.append(c)
                        except OSError:
                            break
                    break
                if elapsed > 10:
                    proc.kill()
                    raise AssertionError("Dashboard did not exit on 'q'")
            os.close(master_fd)
            rc = proc.wait(timeout=5)
            ui_out = b"".join(chunks).decode("utf-8", errors="replace")
            ui_upper = ui_out.upper()
            assert rc == 0 and "\x1b[?1049h" in ui_out and "\x1b[?1049l" in ui_out, f"UI exit/alt-screen failed: rc={rc}"
            assert "80.0% (4/5)" in ui_out, "Expected 80.0% (4/5) progress in dashboard"
            assert any(g in ui_out for g in ("▓", "▒", "░")), "Expected Bayer dither shade glyphs in dashboard"
            assert "PAYLOAD" in ui_upper or "EVENTS" in ui_upper, "Expected detail view PAYLOAD or EVENTS section"

        # Stage 2 tests on an isolated DB
        db2 = os.path.join(tmp, "v2", "state.db")
        init2 = json.loads(run(["init", "--db", db2, "--no-skill"]).stdout)
        assert init2["ok"] is True and init2["skillAction"] == "skipped", init2

        # DAG scheduling & cycle rejection
        dag_seed = json.dumps([
            {"key": "b1", "role": "builder", "priority": 1, "title": "Build core", "payload": {"part": "core"}},
            {"key": "v1", "role": "verifier", "priority": 5, "dependsOn": ["b1"], "title": "Verify core", "payload": {"check": "all"}},
        ])
        sd = json.loads(run(["seed", "--db", db2], stdin_text=dag_seed).stdout)
        assert sd["ok"] is True and sd["seeded"] == 2, sd
        b1_id, v1_id = sd["taskIds"]

        st_dag = json.loads(run(["status", "--db", db2]).stdout)
        assert st_dag["counts"]["blocked"] == 1 and st_dag["counts"]["pending"] == 2, st_dag["counts"]
        tasks_by_id = {t["id"]: t for t in st_dag["recentTasks"]}
        assert tasks_by_id[v1_id]["isBlocked"] is True and tasks_by_id[v1_id]["dependsOn"] == [b1_id], tasks_by_id[v1_id]

        assert json.loads(run(["claim", "--worker", "v-early", "--role", "verifier", "--db", db2]).stdout) == {"task": None}
        c_b1 = json.loads(run(["claim", "--worker", "b-1", "--pid", str(os.getpid()), "--role", "builder", "--db", db2]).stdout)["task"]
        assert c_b1 is not None and c_b1["id"] == b1_id, c_b1
        assert json.loads(run(["claim", "--worker", "v-mid", "--role", "verifier", "--db", db2]).stdout) == {"task": None}
        run(["done", "--worker", "b-1", "--task", str(b1_id), "--summary", "Built", "--db", db2])

        c_v1 = json.loads(run(["claim", "--worker", "v-1", "--pid", str(os.getpid()), "--role", "verifier", "--db", db2]).stdout)["task"]
        assert c_v1 is not None and c_v1["id"] == v1_id, c_v1
        run(["done", "--worker", "v-1", "--task", str(v1_id), "--summary", "Verified", "--db", db2])

        cyc_seed = json.dumps([
            {"key": "cyc-a", "dependsOn": ["cyc-b"], "title": "Cycle A"},
            {"key": "cyc-b", "dependsOn": ["cyc-a"], "title": "Cycle B"},
        ])
        cyc_err = json.loads(run(["seed", "--db", db2], stdin_text=cyc_seed, expect_ok=False).stderr)
        assert cyc_err["code"] == "cyclic_dependency", cyc_err

        # Roles & priority ordering
        rp_seed = json.dumps([
            {"key": "prio-low", "role": "builder", "priority": 1, "title": "Low prio"},
            {"key": "prio-high", "role": "builder", "priority": 10, "title": "High prio"},
            {"key": "prio-ver", "role": "verifier", "priority": 100, "title": "Verifier only"},
        ])
        srp = json.loads(run(["seed", "--db", db2], stdin_text=rp_seed).stdout)
        low_id, high_id, ver_id = srp["taskIds"]

        p1 = json.loads(run(["claim", "--worker", "w-role", "--role", "builder", "--db", db2]).stdout)["task"]
        assert p1 is not None and p1["id"] == high_id, p1
        run(["done", "--worker", "w-role", "--task", str(high_id), "--summary", "High done", "--db", db2])
        p2 = json.loads(run(["claim", "--worker", "w-role", "--role", "builder", "--db", db2]).stdout)["task"]
        assert p2 is not None and p2["id"] == low_id, p2
        run(["done", "--worker", "w-role", "--task", str(low_id), "--summary", "Low done", "--db", db2])
        assert json.loads(run(["claim", "--worker", "w-role", "--role", "builder", "--db", db2]).stdout) == {"task": None}

        pv = json.loads(run(["claim", "--worker", "w-ver", "--role", "verifier", "--db", db2]).stdout)["task"]
        assert pv is not None and pv["id"] == ver_id, pv
        run(["done", "--worker", "w-ver", "--task", str(ver_id), "--summary", "Ver done", "--db", db2])

        # add, show, log, retry, cancel
        added = json.loads(run([
            "add", "--title", "Added fail task", "--payload", '{"step":1}',
            "--key", "added-1", "--role", "ops", "--priority", "3", "--max-attempts", "1", "--db", db2,
        ]).stdout)
        assert added["ok"] is True and added["task"]["key"] == "added-1" and added["task"]["role"] == "ops", added
        assert added["task"]["priority"] == 3 and added["task"]["payload"] == {"step": 1}, added["task"]
        added_id = added["task"]["id"]

        ca = json.loads(run(["claim", "--worker", "w-ops", "--role", "ops", "--db", db2]).stdout)["task"]
        assert ca is not None and ca["id"] == added_id, ca
        fa = json.loads(run(["fail", "--worker", "w-ops", "--task", str(added_id), "--error", "Boom", "--db", db2]).stdout)
        assert fa["status"] == "failed" and fa["requeued"] is False, fa

        sh = json.loads(run(["show", "--task", str(added_id), "--db", db2]).stdout)
        assert sh["task"]["id"] == added_id, sh
        ev_types = [e["eventType"] for e in sh["events"]]
        assert ev_types == ["created", "claimed", "failed"], ev_types

        lg = json.loads(run(["log", "--limit", "10", "--db", db2]).stdout)
        assert 1 <= len(lg["events"]) <= 10, lg

        rt = json.loads(run(["retry", "--task", str(added_id), "--max-attempts", "2", "--db", db2]).stdout)
        assert rt["ok"] is True and rt["status"] == "pending" and rt["maxAttempts"] == 2, rt
        ca2 = json.loads(run(["claim", "--worker", "w-ops2", "--role", "ops", "--db", db2]).stdout)["task"]
        assert ca2 is not None and ca2["id"] == added_id, ca2
        run(["done", "--worker", "w-ops2", "--task", str(added_id), "--summary", "Retried OK", "--db", db2])

        to_cancel = json.loads(run(["add", "--title", "Cancel me", "--role", "ops", "--db", db2]).stdout)["task"]
        cancel_id = to_cancel["id"]
        cn = json.loads(run(["cancel", "--task", str(cancel_id), "--reason", "No longer needed", "--db", db2]).stdout)
        assert cn["ok"] is True and cn["status"] == "cancelled", cn
        st_cancel = json.loads(run(["status", "--db", db2]).stdout)
        assert st_cancel["counts"]["cancelled"] == 1, st_cancel["counts"]

        # reap --dead-pids & claim --reap-timeout
        dead_proc = subprocess.Popen([sys.executable, "-c", "pass"])
        dead_proc.wait(timeout=5)
        dead_pid = dead_proc.pid

        dp_task = json.loads(run(["add", "--title", "Dead PID task", "--role", "reaptest", "--db", db2]).stdout)["task"]
        dp_id = dp_task["id"]
        c_dead = json.loads(run(["claim", "--worker", "w-dead", "--pid", str(dead_pid), "--role", "reaptest", "--db", db2]).stdout)["task"]
        assert c_dead is not None and c_dead["id"] == dp_id, c_dead

        st_dead = json.loads(run(["status", "--db", db2]).stdout)
        w_dead = next(w for w in st_dead["workers"] if w["workerId"] == "w-dead")
        assert w_dead["pidAlive"] is False, w_dead

        rp_dead = json.loads(run(["reap", "--timeout", "300", "--dead-pids", "--db", db2]).stdout)
        assert rp_dead["checkedDeadPids"] is True and rp_dead["reaped"] >= 1 and dp_id in rp_dead["taskIds"], rp_dead

        c_stale = json.loads(run(["claim", "--worker", "w-stale", "--pid", str(os.getpid()), "--role", "reaptest", "--db", db2]).stdout)["task"]
        assert c_stale is not None and c_stale["id"] == dp_id, c_stale
        time.sleep(2.1)
        c_reclaim = json.loads(run(["claim", "--worker", "w-reclaim", "--role", "reaptest", "--reap-timeout", "1", "--db", db2]).stdout)["task"]
        assert c_reclaim is not None and c_reclaim["id"] == dp_id, c_reclaim
        run(["done", "--worker", "w-reclaim", "--task", str(dp_id), "--summary", "Reclaimed and done", "--db", db2])

        # wait settles cleanly
        wt = json.loads(run(["wait", "--timeout", "5", "--interval", "50", "--db", db2]).stdout)
        assert wt["ok"] is True and wt["settled"] is True and wt["counts"]["pending"] == 0 and wt["counts"]["claimed"] == 0, wt

        # claim --reap-timeout WITHOUT --dead-pids must NOT reap a live-heartbeat task with an exited PID
        pid_safe_task = json.loads(run(["add", "--title", "Subshell PID safe", "--role", "pidsafe", "--db", db2]).stdout)["task"]
        ps_id = pid_safe_task["id"]
        c_ps = json.loads(run(["claim", "--worker", "w-subshell", "--pid", str(dead_pid), "--role", "pidsafe", "--db", db2]).stdout)["task"]
        assert c_ps is not None and c_ps["id"] == ps_id, c_ps
        c_no_steal = json.loads(run(["claim", "--worker", "w-other", "--role", "pidsafe", "--reap-timeout", "300", "--db", db2]).stdout)
        assert c_no_steal == {"task": None}, c_no_steal
        run(["done", "--worker", "w-subshell", "--task", str(ps_id), "--summary", "Safe", "--db", db2])

        # claim --count 3 batch claiming & swarm batch NDJSON session
        db3 = os.path.join(tmp, "v3", "state.db")
        batch_seed = "\n".join([
            json.dumps({"cmd": "add", "title": "B1", "priority": 1}),
            json.dumps({"cmd": "add", "title": "B2", "priority": 2}),
            json.dumps({"cmd": "add", "title": "B3", "priority": 3}),
            json.dumps({"cmd": "status"}),
        ]) + "\n"
        bres = run(["batch", "--db", db3], stdin_text=batch_seed)
        blines = [json.loads(line) for line in bres.stdout.strip().splitlines()]
        assert len(blines) == 4 and blines[3]["counts"]["pending"] == 3, blines

        cb = json.loads(run(["claim", "--worker", "w-batch", "--count", "3", "--db", db3]).stdout)
        assert len(cb["tasks"]) == 3 and len({t["id"] for t in cb["tasks"]}) == 3, cb
        done_lines = "\n".join(
            json.dumps({"cmd": "done", "worker": "w-batch", "task": t["id"], "summary": "ok"})
            for t in cb["tasks"]
        ) + "\n"
        dres = run(["batch", "--db", db3], stdin_text=done_lines)
        dlines = [json.loads(line) for line in dres.stdout.strip().splitlines()]
        assert all(x["status"] == "done" for x in dlines), dlines

        print("Smoke tests passed (init, seed, parallel claim, heartbeat, done, fail, reap, drain, status, ui, dag, cycles, roles/priority, add/show/log/retry/cancel, dead-pids, reap-timeout, wait, pid-safety, claim-count, batch).")
    finally:
        shutil.rmtree(tmp, ignore_errors=True)

# Publish and run the standalone smoke test
verify rid=default_rid: (publish rid) (smoke rid)

# Launch the live terminal dashboard using the published binary
ui db=".swarm/state.db" rid=default_rid:
    "src/Swarm/bin/Release/net11.0/{{rid}}/publish/swarm{{bin_ext}}" --ui --db "{{db}}"

# Print queue status JSON using the published binary
status db=".swarm/state.db" rid=default_rid:
    "src/Swarm/bin/Release/net11.0/{{rid}}/publish/swarm{{bin_ext}}" status --db "{{db}}"

# Remove build outputs and any stray native object files
clean:
    rm -rf src/Swarm/bin src/Swarm/obj
    rm -f src/Swarm/native/*.o src/Swarm/native/*.obj src/Swarm/native/*.a src/Swarm/native/*.lib
