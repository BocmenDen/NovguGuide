"""Сводка ответов оценщика по манифесту: python tools/manifest_summary.py JUDGE_DIR -> JUDGE_DIR/SUMMARY.md"""
import json, os, sys, glob, re, collections

d = sys.argv[1]
index = collections.defaultdict(dict)
for line in open(os.path.join(d, "INDEX.tsv"), encoding="utf-8"):
    if "\t" not in line: continue
    key, m = line.strip().split("\t"); lab, run = m.split("=", 1); index[key][lab] = run
rows, crit, fixes = [], [], []
agg = collections.defaultdict(lambda: collections.defaultdict(list))
for f in sorted(glob.glob(os.path.join(d, "answers", "*.txt"))):
    key = os.path.basename(f)[:-4]; t = open(f, encoding="utf-8").read()
    try: j = json.loads(t[t.find("{"):t.rfind("}") + 1])
    except Exception: rows.append(f"| {key} | не разобран | | |"); continue
    vs = j.get("versions", {})
    cells = []
    for lab, v in vs.items():
        run = index[key].get(lab, lab)
        tot = v.get("total"); cells.append(f"{run}: **{tot}**")
        agg[run]["total"].append(float(tot or 0))
        for k2, s in (v.get("scores") or {}).items():
            try: agg[run][k2].append(float(s))
            except Exception: pass
        for c in v.get("critical") or []: crit.append(f"- {key} / {run}: {c}")
    win = j.get("winner"); win = index[key].get(win, win)
    rows.append(f"| {key} | {' · '.join(cells)} | {win} | {j.get('why','')[:300]} |")
    for x in j.get("fixes") or []: fixes.append(f"- [{x.get('where')}] {x.get('change')} → {x.get('expected')} ({key})")
out = ["# Оценщик по манифесту — сводка", "", "| карточка | баллы (0–100) | победитель | почему |", "|---|---|---|---|"] + rows
out += ["", "## Средние по критериям (0–10)", ""]
keys = ["total", "ход", "basics", "interests", "role", "volume", "position", "facts", "lost", "visual", "routes", "blocks", "transitions"]
out.append("| вариант | " + " | ".join(keys) + " |"); out.append("|---" * (len(keys) + 1) + "|")
for run, a in agg.items():
    out.append(f"| {run} | " + " | ".join(f"{sum(a[k])/len(a[k]):.1f}" if a[k] else "—" for k in keys) + " |")
out += ["", "## Критические замечания", ""] + crit + ["", "## Предложенные правки", ""] + fixes
open(os.path.join(d, "SUMMARY.md"), "w", encoding="utf-8").write("\n".join(out))
print("\n".join(out[:12 + len(rows)]))
