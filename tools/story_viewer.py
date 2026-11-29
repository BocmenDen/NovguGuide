"""Визуализатор карточек рассказа: одна HTML-страница без сервера.

    python tools/story_viewer.py deliverables/story-lab/run2 [--compare deliverables/story-lab/run1] [--variant paragraphs]

Пишет <run>/viewer.html: список карточек слева, рассказ с фото, хронологией, доп. фактами и замечаниями проверки;
клик по [n] показывает текст источника. С --compare — два прогона рядом (было / стало) и оценка судьи, если она есть.
Оценки владельца (1–5 и комментарий) хранятся в браузере и выгружаются кнопкой «Скачать мои оценки».
"""
import argparse, glob, html, json, os

ap = argparse.ArgumentParser()
ap.add_argument("run")
ap.add_argument("--compare")
ap.add_argument("--variant", default="paragraphs")
ap.add_argument("--compare-variant")
a = ap.parse_args()


def load(run, variant):
    cards = {}
    for f in sorted(glob.glob(os.path.join(run, f"*__{variant}.json"))):
        r = json.load(open(f, encoding="utf-8"))
        r.pop("raw", None)
        key = os.path.basename(f).rsplit("__", 1)[0]
        cards[key] = r
    return cards


def judge(run):
    out = {}
    for f in glob.glob(os.path.join(run, "judge", "answers", "*.txt")):
        try:
            j = json.load(open(f, encoding="utf-8"))
        except Exception:
            continue
        key = os.path.basename(f)[:-4]
        out[key] = {"winner": (j.get("comparison") or {}).get("winner"), "summary": j.get("ownerSummary"),
                    "A": (j.get("A") or {}).get("score100"), "B": (j.get("B") or {}).get("score100"),
                    "Aok": (j.get("A") or {}).get("accepted"), "Bok": (j.get("B") or {}).get("accepted")}
    idx = os.path.join(run, "judge", "INDEX.tsv")
    if os.path.exists(idx):
        for line in open(idx, encoding="utf-8"):
            p = line.rstrip("\n").split("\t")
            k = p[0][:-3]
            if k in out:
                out[k]["map"] = {"A": p[1].split("=", 1)[1], "B": p[2].split("=", 1)[1]}
    return out


new = load(a.run, a.variant)
old = load(a.compare, a.compare_variant or a.variant) if a.compare else {}
data = {
    "title": os.path.basename(os.path.normpath(a.run)),
    "compareTitle": os.path.basename(os.path.normpath(a.compare)) if a.compare else None,
    "variant": a.variant,
    "keys": sorted(set(new) | set(old)),
    "new": new, "old": old,
    "judge": judge(a.run),
}

page = open(os.path.join(os.path.dirname(os.path.abspath(__file__)), "story_viewer.html"), encoding="utf-8").read()
page = page.replace("/*DATA*/null", json.dumps(data, ensure_ascii=False).replace("</", "<\\/"))
out = os.path.join(a.run, "viewer.html")
open(out, "w", encoding="utf-8").write(page)
print(out, len(data["keys"]), "карточек")
