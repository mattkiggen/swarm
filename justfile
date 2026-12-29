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
        assert st["counts"] == {"pending": 0, "claimed": 0, "done": 4, "failed": 1, "total": 5}, st["counts"]
        assert st["progressPercent"] == 80.0, st["progressPercent"]

        if sys.platform != "win32":
            import pty
            master_fd, slave_fd = pty.openpty()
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
            sent_q = False
            while True:
                if not sent_q and time.time() - start >= 1.3:
                    os.write(master_fd, b"q")
                    sent_q = True
                rlist, _, _ = select.select([master_fd], [], [], 0.1)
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
                if time.time() - start > 8:
                    proc.kill()
                    raise AssertionError("Dashboard did not exit on 'q'")
            os.close(master_fd)
            rc = proc.wait(timeout=5)
            ui_out = b"".join(chunks).decode("utf-8", errors="replace")
            assert rc == 0 and "\x1b[?1049h" in ui_out and "\x1b[?1049l" in ui_out and "80.0% (4/5)" in ui_out

        print("Smoke tests passed (init, seed, parallel claim, heartbeat, done, fail, reap, drain, status, ui).")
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
