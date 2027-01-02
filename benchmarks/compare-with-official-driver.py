"""Compares EF and hand-written code on Whippet with the official MongoDB.Driver, shape by shape, in turns.

    python compare-with-official-driver.py [--shapes FilterRange,GroupByCount] [--rounds 10] [--max-load 40]
    python compare-with-official-driver.py --join <folder>      write comparison.benchmark-results.md again from the JSON files

Build both programs first:
    dotnet build benchmarks/MongoDB.EntityFrameworkCore.Benchmarks -c "Release EF10"
    dotnet build benchmarks/MongoDB.Driver.Benchmarks -c Release

Both drivers have an assembly named MongoDB.Bson, so each has a program of its own. MongoDB.EntityFrameworkCore.Benchmarks seeds the database, and both read
it. Before a shape is measured, the hashes of the data of all its arms must be the same; if not, the shape is refused and the exit code is 1.

The server's profiler is on while the data is hashed, and off while anything is measured. It shows the stages that each arm sends, and how many documents and
index keys the server reads for them. Where these differ, a difference in time is not only the client's.

Bytes are steady on a busy machine, and times are not. The load of the whole machine is measured during every turn, and times are shown
only from turns where it was at most --max-load percent. For a few shapes the official driver is measured twice, as a control: a time difference
no larger than the control's is noise. If the control is far off, try a lower --max-load with --join, which needs no new run. The default is a guess: a median of about 18% did no harm, and near 100% times are useless.

Results go to official-results/, which git ignores. They are figures: don't commit them, and don't put them in issues or pull requests.
Starts one mongod container and removes it. Needs Docker and Python 3.9+.
"""
import argparse, ctypes, datetime, json, os, random, statistics as st, subprocess, sys, time, uuid
from pathlib import Path

HERE = Path(__file__).resolve().parent
IMAGE, LIMITS = "mongo:8.0.40", ["--cpus", "8", "--memory", "8g"]
PROGRAMS = {
    "ef": HERE / "MongoDB.EntityFrameworkCore.Benchmarks/bin/Release EF10/net10.0/MongoDB.EntityFrameworkCore.Benchmarks.dll",
    "official": HERE / "MongoDB.Driver.Benchmarks/bin/Release/net10.0/MongoDB.Driver.Benchmarks.dll",
}
ARMS = [("official", "Official"), ("ef", "HandWritten"), ("ef", "EF_Native")]
# For these shapes, of different cost, Official is measured a second time as an arm of its own. What it differs from Official is noise.
CONTROL = ["CountAll", "FilterRange", "ProjectPair", "GroupByCount", "CollectionInclude", "MultipleReferenceIncludes"]
# Times need this many quiet turns of an arm, and at least half of them.
QUIET_TURNS = 3


def sh(*a, check=True, timeout=120):
    r = subprocess.run([str(x) for x in a], capture_output=True, text=True, encoding="utf-8", errors="replace", timeout=timeout)
    if check and r.returncode:
        raise SystemExit(f"FAILED {' '.join(map(str, a))}\n{r.stdout[-2000:]}\n{r.stderr[-2000:]}")
    return r.stdout.strip()


def cpu_times():
    """Idle and total CPU time of the whole machine since it started, or None if they can't be read."""
    def windows():
        # Idle, kernel (which includes idle) and user time.
        t = [ctypes.c_ulonglong() for _ in range(3)]
        if not ctypes.windll.kernel32.GetSystemTimes(*map(ctypes.byref, t)): raise OSError("GetSystemTimes")
        return t[0].value, t[1].value + t[2].value

    def linux():
        t = [int(x) for x in Path("/proc/stat").read_text().split("\n")[0].split()[1:9]]
        return t[3] + t[4], sum(t)

    try:
        return windows() if os.name == "nt" else linux()
    except OSError:
        return None


def load(before, after):
    """Percent of the machine's CPU in use between two readings, the benchmark's own part included. None if it isn't known."""
    if before is None or after is None or after[1] == before[1]: return None
    return round(100 * (1 - (after[0] - before[0]) / (after[1] - before[1])))


class Program:
    def __init__(self, name, *args):
        self.name = name
        # The same garbage collector settings in both, whatever their project files say.
        env = {**os.environ, "DOTNET_gcServer": "0", "DOTNET_gcConcurrent": "0"}
        self.process = subprocess.Popen(["dotnet", str(PROGRAMS[name]), *args], stdin=subprocess.PIPE, stdout=subprocess.PIPE, text=True, encoding="utf-8", env=env)
        self.about = self.answer()

    def answer(self):
        line = self.process.stdout.readline()
        if not line:
            raise SystemExit(f"The {self.name} program ended with exit code {self.process.wait()}.")
        answer = json.loads(line)
        if "error" in answer:
            raise SystemExit(f"{self.name}: {answer['error']}")
        return answer

    def ask(self, *words):
        self.process.stdin.write(" ".join(map(str, words)) + "\n"); self.process.stdin.flush()
        return self.answer()

    def stop(self):
        if self.process.poll() is None:
            try:
                self.process.stdin.close(); self.process.wait(20)
            except (OSError, subprocess.TimeoutExpired):
                self.process.kill()


class Profiler:
    """What the server was asked to do for each hash."""
    def __init__(self, container, database):
        self.js = lambda code: sh("docker", "exec", container, "mongosh", "--quiet", database, "--eval", code)
        # Of its own size: the default one holds only 1 MB.
        self.js("db.setProfilingLevel(0); db.system.profile.drop(); db.createCollection('system.profile', { capped: true, size: 64 * 1024 * 1024 }); db.setProfilingLevel(2)")

    def stop(self, expected):
        # mongosh reads the regex option s as the JavaScript flag g, which EJSON then refuses, so regexes are written here.
        rows = json.loads(self.js("""db.setProfilingLevel(0);
            const regex = (_, v) => Object.prototype.toString.call(v) === '[object RegExp]' ? `/${v.source}/${v.flags.replace('g', 's')}` : v;
            const all = db.system.profile.find({ op: { $in: ['command', 'query', 'getmore'] } }).sort({ $natural: 1 }).toArray();
            // The entry of a query is for its first batch only. The other batches have their own entries, with the same cursor.
            const total = (p, field) => all.filter(q => q === p || (q.op === 'getmore' && p.cursorid && String(q.cursorid) === String(p.cursorid))).reduce((sum, q) => sum + Number(q[field] || 0), 0);
            JSON.stringify(all.filter(p => p.op !== 'getmore')
            .filter(p => p.command.aggregate || p.command.find || p.command.count)
            .map(p => ({ stages: p.command.pipeline ? p.command.pipeline.map(s => Object.keys(s)[0]) : [p.command.find ? 'find' : 'count'],
                pipeline: JSON.stringify(p.command.pipeline || p.command.filter || {}, regex), plan: p.planSummary, docs: total(p, 'docsExamined'), keys: total(p, 'keysExamined') })))""").splitlines()[-1])
        # One query for each hash, in the order in which they were asked for.
        if len(rows) != expected: raise SystemExit(f"{expected} hashes made {len(rows)} queries, so the profile can't be assigned to the arms.")
        return rows


def output_folder(path):
    """Results must not get into the repository: a folder in it has to be ignored by git."""
    path = Path(path).resolve()
    inside = path.is_relative_to(HERE.parent)
    if inside and subprocess.run(["git", "-C", str(HERE), "check-ignore", "-q", str(path / "x")]).returncode:
        raise SystemExit(f"{path} is in the repository and git doesn't ignore it. Results are not committed: use the default folder, or one outside the repository.")
    path.mkdir(parents=True, exist_ok=True)
    return path


def measure(o):
    for program in PROGRAMS.values():
        if not program.exists():
            raise SystemExit(f"Not built: {program}\n{__doc__.split('Build both')[1].split('Both drivers')[0]}")
    out = output_folder(o.out or HERE / "official-results" / datetime.datetime.now().strftime("%Y-%m-%d-%H%M%S"))
    session, container, programs = uuid.uuid4().hex, f"ef-official-{os.getpid()}", {}
    results = {n: {"session": session, "image": IMAGE, "limits": LIMITS, "started": str(datetime.datetime.now()), "shapes": {}} for n in PROGRAMS}
    try:
        sh("docker", "run", "-d", "--name", container, *LIMITS, "-p", "127.0.0.1:0:27017", IMAGE, "--wiredTigerCacheSizeGB", "2")
        uri = f"mongodb://{sh('docker', 'port', container, '27017/tcp').splitlines()[0]}/?directConnection=true"
        for _ in range(60):
            if sh("docker", "exec", container, "mongosh", "--quiet", "--eval", "db.runCommand({ping:1}).ok", check=False) == "1": break
            time.sleep(1)
        database = "ef_bench_official_" + session
        programs["ef"] = Program("ef", "--serve", uri, database)
        programs["official"] = Program("official", uri, database)
        for n, p in programs.items():
            results[n].update(driver=p.about["driver"], runtime=p.about["runtime"])

        shapes = o.shapes.split(",") if o.shapes else [s for s, _ in programs["official"].about["arms"]]
        results["official"]["notes"] = programs["official"].about["notes"]
        profiler = Profiler(container, database)
        for s in shapes:
            for n, arm in ARMS:
                if [s, arm] not in programs[n].about["arms"]:
                    raise SystemExit(f"The {n} program has no {arm} for the shape {s}.")
                results[n]["shapes"].setdefault(s, {})[arm] = {"hash": programs[n].ask("hash", s, arm)["hash"], "turns": []}
        for (s, n, arm), server in zip([(s, n, arm) for s in shapes for n, arm in ARMS], profiler.stop(len(shapes) * len(ARMS))):
            results[n]["shapes"][s][arm]["server"] = server
        refused = refusals(results)
        for s, why in refused.items(): print(f"REFUSED {s}: {why}", flush=True)
        started = time.monotonic()
        for round_, s in ((r, s) for r in range(o.rounds) for s in shapes if s not in refused):
            if time.monotonic() - started > o.max_minutes * 60:
                print(f"STOPPED after {o.max_minutes} minutes, in round {round_ + 1} of {o.rounds}, before {s}", flush=True)
                break
            arms = ARMS + [("official", "Control")] * (s in CONTROL)
            for n, arm in random.sample(arms, len(arms)):
                before = cpu_times()
                turn = programs[n].ask("measure", s, "Official" if arm == "Control" else arm, o.batches, o.batch_ms)
                results[n]["shapes"][s].setdefault(arm, {"turns": []})["turns"].append({"round": round_, "load": load(before, cpu_times()), **turn})
            if s == [x for x in shapes if x not in refused][-1]: print(f"round {round_ + 1} of {o.rounds}, {time.monotonic() - started:.0f} s", flush=True)
    finally:
        for p in programs.values(): p.stop()
        sh("docker", "rm", "-f", "-v", container, check=False)
    for n, r in results.items():
        (out / f"{n}.benchmark-results.json").write_text(json.dumps(r, indent=1), encoding="utf-8")
    return out


def refusals(results):
    """Shape -> why its arms can't be compared."""
    if len({r["session"] for r in results.values()}) != 1:
        raise SystemExit("REFUSED: the files are not from the same run.")
    refused = {}
    for s in sorted({s for r in results.values() for s in r["shapes"]}):
        hashes = {arm: results[n]["shapes"].get(s, {}).get(arm, {}).get("hash") for n, arm in ARMS}
        if None in hashes.values():
            refused[s] = "no data from " + ", ".join(a for a, h in hashes.items() if h is None)
        elif len(set(hashes.values())) != 1:
            refused[s] = "the data differs: " + ", ".join(f"{a} {h[:12]}" for a, h in hashes.items())
    return refused


def join(folder, max_load):
    folder = Path(folder)
    results = {n: json.loads((folder / f"{n}.benchmark-results.json").read_text(encoding="utf-8")) for n in PROGRAMS}
    refused = refusals(results)
    quiet = lambda turn: turn["load"] is not None and turn["load"] <= max_load
    middle = lambda turns, what: st.median(st.median(t[what]) for t in turns)
    lines = ["# EF on Whippet and the official driver", "", f"Started {results['ef']['started']}; {results['ef']['image']}, {' '.join(results['ef']['limits'])}.",
             *(f"{n}: {r['driver']}, .NET {r['runtime']}." for n, r in results.items()), "",
             "Per operation: the median of each turn's batches, then of the turns. The percentages compare with Official.", "",
             "| Shape | Arm | KB | | Time, us | | CPU, us | Quiet turns | Documents and keys read by the server |", "|---|---|--:|--:|--:|--:|--:|--:|--:|"]
    server = lambda s, arm: next(results[n]["shapes"][s][arm]["server"] for n, a in ARMS if a == arm)
    read = lambda s, arm: f"{server(s, arm)['docs'] or 0:,} + {server(s, arm)['keys'] or 0:,}"
    percent = lambda value, base: f"{value / base - 1:+.1%}"
    noisy = False
    for s in results["official"]["shapes"]:
        if s in refused: continue
        turns = {arm: results[n]["shapes"][s][arm]["turns"] for n, arm in ARMS}
        if not all(turns.values()): continue
        calm = {arm: [t for t in x if quiet(t)] for arm, x in turns.items()}
        timed = all(len(calm[a]) >= max(QUIET_TURNS, len(turns[a]) / 2) for a in turns)
        short = any(len(x) < QUIET_TURNS for x in turns.values())
        noisy |= not timed and not short
        for arm in turns:
            kb, base = middle(turns[arm], "bytes") / 1024, middle(turns["Official"], "bytes") / 1024
            t = [f"{middle(calm[arm], 'us'):,.0f}", percent(middle(calm[arm], "us"), middle(calm["Official"], "us")), f"{middle(calm[arm], 'cpuUs'):,.0f}"] if timed else ["too few turns" if short else "load too high", "", ""]
            lines.append(f"| {s} | {arm} | {kb:,.1f} | {percent(kb, base)} | {' | '.join(t)} | {len(calm[arm])} of {len(turns[arm])} | {read(s, arm)} |")
    seen = [t["load"] for r in results.values() for shape in r["shapes"].values() for arm in shape.values() for t in arm["turns"]]
    known = [x for x in seen if x is not None]
    lines += ["", f"Machine load during the turns: median {st.median(known):.0f}%, highest {max(known)}%; quiet means at most {max_load}%." if known
              else "The machine load is not known, so no times are shown."]
    if noisy: lines += ["**The machine was too busy for times.** Only the bytes can be used."]
    control, worst = [], []
    for s, arms in results["official"]["shapes"].items():
        if s in refused or not arms.get("Control", {}).get("turns") or not arms["Official"]["turns"]: continue
        pair = [arms["Control"]["turns"], arms["Official"]["turns"]]
        calm = [[t for t in x if quiet(t)] for x in pair]
        time_ = "too few quiet turns"
        if all(len(c) >= max(QUIET_TURNS, len(x) / 2) for c, x in zip(calm, pair)):
            worst.append(abs(middle(calm[0], "us") / middle(calm[1], "us") - 1))
            time_ = percent(middle(calm[0], "us"), middle(calm[1], "us"))
        control.append(f"| {s} | {percent(middle(pair[0], 'bytes'), middle(pair[1], 'bytes'))} | {time_} | {len(calm[0])} of {len(pair[0])} |")
    if control:
        lines += ["", "## The control", "", "The official driver against itself: how much a second measurement of the same code differs from Official.", "",
                  "| Shape | KB | Time | Quiet turns |", "|---|--:|--:|--:|", *control, "",
                  f"**A time difference of {max(worst):.1%} or less is noise**: the control differs by that much." if worst else "No times of the control can be used, so it is not known how large the noise is."]
    lines += ["", "## The server's work", "", "Shapes for which the server reads other documents or keys, or gets other stages. A difference in time there is not only the client's.", ""]
    for s in results["official"]["shapes"]:
        if s in refused: continue
        work = {arm: (" ".join(server(s, arm)["stages"]), read(s, arm)) for _, arm in ARMS}
        note = results["official"].get("notes", {}).get(s)
        if len(set(work.values())) > 1 or note:
            lines += [f"- **{s}**" + (f": {note}" if note else ""), *(f"  - {arm}: {stages or 'no stages'}; reads {amount}" for arm, (stages, amount) in work.items())]
    for s, why in refused.items(): lines += ["", f"**REFUSED {s}:** {why}."]
    text = "\n".join(lines) + "\n"
    (folder / "comparison.benchmark-results.md").write_text(text, encoding="utf-8")
    print(text); print(folder / "comparison.benchmark-results.md")
    return 1 if refused else 0


if __name__ == "__main__":
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--shapes", help="default: all that the official driver's program has")
    ap.add_argument("--rounds", type=int, default=10); ap.add_argument("--batches", type=int, default=4); ap.add_argument("--batch-ms", type=int, default=500)
    ap.add_argument("--max-minutes", type=float, default=240, help="stop measuring after this time, and keep what there is (default 240)")
    ap.add_argument("--max-load", type=int, default=40, help="highest machine load during a turn, in percent, for times (default 40)")
    ap.add_argument("--out", help="default: official-results/<time>, which git ignores"); ap.add_argument("--join", metavar="FOLDER")
    o = ap.parse_args()
    sys.exit(join(o.join or measure(o), o.max_load))
