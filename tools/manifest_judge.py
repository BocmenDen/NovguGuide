"""Пакеты для оценщика по манифесту.
python tools/manifest_judge.py OUTDIR RUN_A[:variant] [RUN_B[:variant]] --cards key__profile,key__profile ...
Пакет = инструкция + манифест + профиль + карточки (A/B, порядок случайный по хэшу) + тексты источников."""
import json, os, sys, hashlib, re

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))

def card_md(run, key, variant):
    md = open(os.path.join(run, f"{key}__{variant}.md"), encoding="utf-8").read()
    return re.split(r"\n## Замеры", md)[0]

def main():
    a = sys.argv[1:]
    cards = a[a.index("--cards") + 1].split(","); a = a[:a.index("--cards")]
    out, runs = a[0], [r.split(":") for r in a[1:]]
    runs = [(r[0], r[1] if len(r) > 1 else "flow") for r in runs]
    os.makedirs(out, exist_ok=True)
    instr = open(os.path.join(ROOT, "docs/research/judge/JUDGE-MANIFEST.md"), encoding="utf-8").read()
    manifest = open(os.path.join(ROOT, "docs/aiguide/RESULT-VISION.md"), encoding="utf-8").read()
    index = []
    for key in cards:
        order = list(range(len(runs)))
        if len(runs) == 2 and int(hashlib.md5(key.encode()).hexdigest(), 16) % 2: order.reverse()
        labels = "AB"
        parts, frs = [], {}
        for lab, i in zip(labels, order):
            run, var = runs[i]
            parts.append(f"\n\n# ВЕРСИЯ {lab}\n\n" + card_md(run, key, var))
            d = json.load(open(os.path.join(run, f"{key}__{var}.json"), encoding="utf-8"))
            for f in d.get("fragments", []): frs.setdefault(f["url"], f)
            prof = d.get("profile")
            index.append(f"{key}\t{lab}={os.path.basename(run.rstrip('/'))}:{var}")
        src = "\n\n# ТЕКСТЫ ИСТОЧНИКОВ (номера могут отличаться между версиями — сверяй по url)\n"
        for f in list(frs.values()):
            src += f"\n[{f['n']}] {f['title']} — {f['url']}\n{f['text'][:6000]}\n"
        pack = instr + "\n\n---\n\n# МАНИФЕСТ ВЛАДЕЛЬЦА\n\n" + manifest + f"\n\n---\n\n# ПРОФИЛЬ ПОСЕТИТЕЛЯ\n```json\n{json.dumps(prof, ensure_ascii=False, indent=1)}\n```\n" + "".join(parts) + src
        open(os.path.join(out, key + ".md"), "w", encoding="utf-8").write(pack)
    open(os.path.join(out, "INDEX.tsv"), "a", encoding="utf-8").write("\n".join(index) + "\n")
    print(len(cards), "пакетов в", out)

main()
