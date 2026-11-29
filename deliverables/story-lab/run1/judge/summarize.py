"""Сводка ответов судьи: answers/*.txt + INDEX.tsv → SUMMARY-JUDGE.md (UTF-8)."""
import json, os, statistics, collections
here = os.path.dirname(os.path.abspath(__file__))
idx = {}
for line in open(os.path.join(here, "INDEX.tsv"), encoding="utf-8"):
    p = line.rstrip("\n").split("\t")
    if len(p) >= 3: idx[p[0][:-3]] = {"A": p[1].split("=")[1], "B": p[2].split("=")[1]}

rows, scores, wins, accepted, crit = [], collections.defaultdict(list), collections.Counter(), collections.Counter(), collections.Counter()
crit_list, diag, changes, summaries = [], [], [], []
crit_keys = collections.Counter()
for name in sorted(idx):
    f = os.path.join(here, "answers", name + ".txt")
    if not os.path.exists(f): rows.append(f"| {name} | — | — | — | — | нет ответа |"); continue
    try: j = json.load(open(f, encoding="utf-8"))
    except Exception as e: rows.append(f"| {name} | — | — | — | — | не JSON: {e} |"); continue
    m = idx[name]; cell = {}
    for side in "AB":
        v = m[side]; s = j[side]
        scores[v].append(s.get("score100") or 0)
        if s.get("accepted"): accepted[v] += 1
        ce = s.get("criticalErrors") or []
        crit[v] += len(ce)
        for e in ce: crit_list.append(f"- **{name} · {v}**: {e if isinstance(e, str) else json.dumps(e, ensure_ascii=False)}")
        for k, c in (s.get("criteria") or {}).items():
            if isinstance(c, dict) and c.get("score") is not None: crit_keys[(v, k)] += c["score"]; crit_keys[(v, k, "n")] += 1
        cell[v] = f"{s.get('score100')}{' ✓' if s.get('accepted') else ''} ({len(ce)} крит.)"
    w = (j.get("comparison") or {}).get("winner")
    wv = m.get(w, w)
    wins[wv] += 1
    rows.append(f"| {name} | {cell['steps']} | {cell['paragraphs']} | {wv} | {j.get('recommendation')} | {j.get('confidence')} |")
    summaries.append(f"**{name}** (победил: {wv}). {j.get('ownerSummary')}")
    for d in j.get("diagnostics") or []: diag.append(f"- {name}: {json.dumps(d, ensure_ascii=False)}")
    for d in (j.get("promptChanges") or []) + (j.get("systemChanges") or []): changes.append(f"- {name}: {json.dumps(d, ensure_ascii=False)}")

out = ["# Оценка судьи (ChatGPT, High) — steps vs paragraphs", "",
       "| пакет | steps (score100) | paragraphs (score100) | победитель | рекомендация | уверенность |", "|---|---|---|---|---|---|", *rows, "",
       "## Итог по вариантам", ""]
for v in ("steps", "paragraphs"):
    if scores[v]: out.append(f"- **{v}**: средний балл {statistics.mean(scores[v]):.1f} (мин {min(scores[v])}, макс {max(scores[v])}), принят {accepted[v]}/{len(scores[v])}, побед {wins[v]}, критических ошибок {crit[v]}")
out.append(f"- ничьих/оба отклонены: {sum(c for k, c in wins.items() if k not in ('steps', 'paragraphs'))}")
out += ["", "## Средние по критериям (0–2)", "", "| критерий | steps | paragraphs |", "|---|---|---|"]
keys = sorted({k[1] for k in crit_keys if len(k) == 2})
for k in keys:
    def a(v): n = crit_keys[(v, k, "n")]; return f"{crit_keys[(v, k)] / n:.2f}" if n else "—"
    out.append(f"| {k} | {a('steps')} | {a('paragraphs')} |")
out += ["", "## Критические ошибки", "", *crit_list, "", "## Резюме судьи по пакетам", "", *summaries, "", "## Диагностика", "", *diag, "", "## Предложенные правки", "", *changes]
open(os.path.join(here, "SUMMARY-JUDGE.md"), "w", encoding="utf-8").write("\n".join(out))
print("ok", sum(len(v) for v in scores.values()) // 2, "packs")
