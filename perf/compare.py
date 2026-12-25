#!/usr/bin/env python3
import json, sys, argparse, datetime, glob, os, re

def tolerance(mid, thr):
    for suf, t in thr.get("bySuffix", {}).items():
        if mid.endswith(suf): return t
    best = None
    best_len = -1
    for pre, t in thr.get("byPrefix", {}).items():
        key = pre.rstrip("*")
        if mid.startswith(key) and len(key) > best_len:
            best = t
            best_len = len(key)
    return best if best is not None else thr.get("default", 0.08)

def load(path):
    with open(path) as f: return json.load(f)

def regressed(mid, cur, base, higher_is_better, tol):
    if base == 0:
        if not higher_is_better and cur > 1e-9: return True, float('inf')
        return False, 0.0
    delta = (cur - base) / base
    signed = delta if higher_is_better else -delta   # positive = improvement
    return (signed < -tol), delta

def major(block):
    """The .NET major version a run was measured on, from env.dotnet (".NET 10.0.1")."""
    found = re.search(r"(\d+)\.", block.get("env", {}).get("dotnet", ""))
    return found.group(1) if found else "?"

def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--machine", required=True)
    ap.add_argument("--configs", nargs="+", required=True)
    ap.add_argument("--out-dir", default="perf/out")
    ap.add_argument("--baseline-dir", default="perf/baseline")
    ap.add_argument("--thresholds", default="perf/thresholds.json")
    ap.add_argument("--bless", action="store_true")
    args = ap.parse_args()

    thr = load(args.thresholds)
    base_path = os.path.join(args.baseline_dir, args.machine + ".json")
    baseline = load(base_path) if os.path.exists(base_path) else {"configs": {}}
    baseline.setdefault("configs", {})

    any_regression = False
    unusable = []
    for config in args.configs:
        cur = load(os.path.join(args.out_dir, config + ".json"))
        cur_metrics = {m["id"]: m for m in cur["metrics"]}
        if args.bless:
            baseline["configs"][config] = {
                "env": cur["env"], "commit": cur["commit"], "timestampUtc": cur["timestampUtc"],
                "metrics": cur["metrics"],
            }
            print(f"[bless] {config}: {len(cur['metrics'])} metrics")
            continue
        base_metrics = {m["id"]: m for m in baseline["configs"].get(config, {}).get("metrics", [])}

        # A tripwire that cannot fail is worse than no tripwire, because a green run reads as
        # coverage. Two ways that happens silently: no baseline at all for this machine class (every
        # metric prints NEW and nothing regresses), and a metric that vanished from the run (a
        # benchmark renamed or dropped is simply not compared). Both are hard errors.
        if not base_metrics:
            print(f"\n== {config} ({args.machine}) ==")
            print(f"  NO BASELINE for '{config}' on machine class '{args.machine}'"
                  f" — nothing to compare against. Seed it with --bless.")
            unusable.append(f"{config}: no baseline (run --bless to seed it)")
            continue

        # Another .NET major moves every number, so its delta says nothing about this repo's change.
        base_net = major(baseline["configs"][config])
        cur_net = major(cur)
        if base_net != cur_net:
            unusable.append(f"{config}: baseline measured on .NET {base_net}, this run on .NET {cur_net} (re-bless on .NET {cur_net})")

        dropped = sorted(set(base_metrics) - set(cur_metrics))
        if dropped:
            unusable.append(f"{config}: {len(dropped)} baselined metric(s) missing from the run: "
                            + ", ".join(dropped))

        print(f"\n== {config} ({args.machine}) ==")
        print(f"{'metric':32} {'baseline':>14} {'current':>14} {'delta':>9} {'tol':>6}  status")
        for mid, m in sorted(cur_metrics.items()):
            b = base_metrics.get(mid)
            if b is None:
                print(f"{mid:32} {'-':>14} {m['value']:>14.2f} {'NEW':>9}")
                continue
            tol = tolerance(mid, thr)
            reg, delta = regressed(mid, m["value"], b["value"], m["higherIsBetter"], tol)
            status = "REGRESSED" if reg else "ok"
            if reg: any_regression = True
            dcol = "  NEW>0%" if delta == float('inf') else f"{delta*100:>8.1f}%"
            print(f"{mid:32} {b['value']:>14.2f} {m['value']:>14.2f} {dcol} {tol*100:>5.0f}% {status}")

    if args.bless:
        os.makedirs(os.path.dirname(base_path) or ".", exist_ok=True)
        with open(base_path, "w") as f: json.dump(baseline, f, indent=2)
        write_rollup(args.baseline_dir)
        print(f"[bless] wrote {base_path}")
        return 0

    if unusable:
        print("\nComparison is not trustworthy:")
        for u in unusable:
            print(f"  - {u}")
        return 2

    return 1 if any_regression else 0

def write_rollup(baseline_dir):
    lines = ["# Prague performance baseline\n",
             f"_Generated {datetime.datetime.now(datetime.timezone.utc).strftime('%Y-%m-%dT%H:%M:%S')}Z_\n"]
    for path in sorted(glob.glob(os.path.join(baseline_dir, "*.json"))):
        data = load(path)
        machine = os.path.splitext(os.path.basename(path))[0]
        lines.append(f"\n## {machine}\n")
        for config, block in sorted(data.get("configs", {}).items()):
            env = block.get("env", {})
            lines.append(f"\n### {config}  \n`{env.get('cpu','?')}` · `{env.get('os','?')}` · "
                         f"`{env.get('dotnet','?')}` · commit `{block.get('commit','?')}`\n")
            lines.append("| metric | value | unit |\n|---|---:|---|\n")
            for m in block.get("metrics", []):
                lines.append(f"| {m['id']} | {m['value']:.2f} | {m['unit']} |\n")
    path = "perf/BASELINE.md"
    os.makedirs(os.path.dirname(path) or ".", exist_ok=True)
    with open(path, "w") as f: f.writelines(lines)

if __name__ == "__main__":
    sys.exit(main())
