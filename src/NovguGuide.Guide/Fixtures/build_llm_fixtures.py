# -*- coding: utf-8 -*-
"""
Генератор демо-источников и записанных ответов модели (Fixtures/llm) — «я играю роль модели».

Что делает:
1. Тексты 3–5 источников на объект (demo-city.json) — из demo_facts.py; всё помечено DEMO.
2. Ответ выписки (ResearchExtractor) на КАЖДЫЙ источник отдельно, с точными цитатами.
3. Ответ сведения (FactConsolidator) — только для противоречий, которые найдёт код.
4. План (CardOutliner) и тексты блоков (PersonalizedNarrator) по профилям — из demo_narratives.py.
5. Плохие ответы для негативных тестов (Fixtures/llm/bad).

Чтобы fixtures заведомо подходили к коду, генератор ПОВТОРЯЕТ логику C#: склейку повторов (FactMergeStage),
отбор фактов (FactSelectionStage) и проверку текста (VerificationStage: метки, годы, века, объём) — и падает,
если что-то не сходится.

Запуск (из корня репозитория):  python -X utf8 src/NovguGuide.Guide/Fixtures/build_llm_fixtures.py [--selection]
"""
import glob
import json
import math
import os
import re
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, HERE)
from demo_facts import OBJECTS, INJECTION  # noqa: E402

OUT = os.path.join(HERE, "llm")
DEMO = "DEMO: записанный ответ модели для демонстрационных данных; факты не проверены по реальным источникам."
TOPICS = ["history", "legends", "architecture", "culture", "archaeology", "people", "curiosities"]  # порядок enum Topic
BLOCK_OF = {"history": "history", "legends": "legends", "architecture": "architecture", "culture": "culture",
            "archaeology": "archaeology", "people": "people", "curiosities": "facts"}
BUDGET = {"short": 140, "medium": 300, "detailed": 620}
MAX_BLOCKS = {"short": 2, "medium": 4, "detailed": 6}
LEGENDS = {"none": 0, "low": 1, "medium": 3, "high": 5}
WORDS_PER_FACT = 45


# ------------------------------------------------------------------ повтор текстовых функций C# (PipelineText)
def norm(s):
    s = s.lower().replace("ё", "е")
    return " ".join("".join(ch if ch.isalnum() else " " for ch in s).split())


NUM = re.compile(r"(?<![\d.,])\d{3,4}(?![\d,])")
CENT = re.compile(r"\b([IVXL]{1,7})(?:\s*[–—-]\s*([IVXL]{1,7}))?\s+(?:век|века|веке|веков|векам|веками|столети)")


def numbers(s):
    return NUM.findall(s)


def strip_digits(s):
    return re.sub(r"\d+", " ", s)


def tri(s):
    t = " " + s + " "
    return {t[i:i + 3] for i in range(len(t) - 2)}


def sim(a, b):
    x, y = tri(a), tri(b)
    if not x or not y:
        return 0.0
    i = len(x & y)
    return i / (len(x) + len(y) - i)


def roman(n):
    out = ""
    for v, r in [(1000, "M"), (900, "CM"), (500, "D"), (400, "CD"), (100, "C"), (90, "XC"), (50, "L"), (40, "XL"), (10, "X"), (9, "IX"), (5, "V"), (4, "IV"), (1, "I")]:
        while n >= v:
            out += r
            n -= v
    return out


def from_roman(s):
    val = {"I": 1, "V": 5, "X": 10, "L": 50, "C": 100}
    total = 0
    for i, ch in enumerate(s):
        v = val[ch]
        total += -v if i + 1 < len(s) and val[s[i + 1]] > v else v
    return total


def centuries(s):
    out = []
    for m in CENT.finditer(s):
        out += [g for g in m.groups() if g]
    return out


def century_years(label):
    if not label:
        return None
    c = [v for v in (from_roman(r) for r in centuries(label)) if 0 < v < 30]
    return ((min(c) - 1) * 100 + 1, max(c) * 100) if c else None


def century_of(y):
    return (y - 1) // 100 + 1


def century_label(y1, y2):
    if y1 is None and y2 is None:
        return None
    a, b = century_of(y1 if y1 is not None else y2), century_of(y2 if y2 is not None else y1)
    return f"{roman(a)} век" if a == b else f"{roman(a)}–{roman(b)} века"


def words(s):
    return len(s.split())


# ------------------------------------------------------------------ данные объекта → выписки, сведение
def obj_key(oid):
    return oid.replace(":", "-")


def extraction_items(obj):
    """Выписки по источникам (в порядке, как их нумерует код: s1.f1, s1.f2 …)."""
    docs = {i + 1: [] for i in range(len(obj["sources"]))}
    for entry_index, e in enumerate(obj["facts"]):
        if e.get("conflict"):
            for side in ("a", "b"):
                doc, text, date, y = e[side]
                docs[doc].append(dict(entry=entry_index, text=text, kind="fact", topic=e["topic"], date=date, y=y, ev=None, model_years=y))
        else:
            for doc in e["src"]:
                docs[doc].append(dict(entry=entry_index, text=e["var"].get(doc, e["text"]), kind=e["kind"], topic=e["topic"], date=e["date"],
                                      y=e["y"] or century_years(e["date"]), ev=e["ev"], model_years=e["y"]))
    order = 0
    items = []
    for doc in sorted(docs):
        for k, it in enumerate(docs[doc], 1):
            it.update(doc=doc, id=f"s{doc}.f{k}", order=order, tier=obj["sources"][doc - 1]["tier"])
            order += 1
            items.append(it)
    return docs, items


def merge(items):
    """Повтор FactMergeStage: кластеры повторов и группы противоречий."""
    n = len(items)
    parent = list(range(n))

    def find(x):
        while parent[x] != x:
            x = parent[x]
        return x

    def union(a, b):
        a, b = find(a), find(b)
        if a != b:
            parent[max(a, b)] = min(a, b)

    nm = [norm(i["text"]) for i in items]
    nd = [strip_digits(x) for x in nm]
    nums = [",".join(numbers(i["text"])) for i in items]
    for i in range(n):
        for j in range(i + 1, n):
            if (items[i]["kind"] == "legend") != (items[j]["kind"] == "legend"):
                continue
            same = nums[i] == nums[j] and sim(nm[i], nm[j]) >= 0.85
            yi, yj = items[i]["y"], items[j]["y"]
            same_years = yi is not None and yi == yj and items[i]["topic"] == items[j]["topic"] and sim(nd[i], nd[j]) >= 0.5
            if same or same_years:
                union(i, j)
    groups = {}
    for i in range(n):
        groups.setdefault(find(i), []).append(i)
    clusters = sorted((sorted(g, key=lambda i: items[i]["order"]) for g in groups.values()), key=lambda c: items[c[0]]["order"])

    def rep(c):
        return sorted(c, key=lambda i: (items[i]["tier"], -len(items[i]["text"]), items[i]["order"]))[0]

    cparent = list(range(len(clusters)))

    def cfind(x):
        while cparent[x] != x:
            x = cparent[x]
        return x

    for a in range(len(clusters)):
        for b in range(a + 1, len(clusters)):
            ra, rb = rep(clusters[a]), rep(clusters[b])
            if "legend" in (items[ra]["kind"], items[rb]["kind"]):
                continue
            if nums[ra] == nums[rb] or not nums[ra] or not nums[rb]:
                continue
            if all(items[i]["doc"] in {items[k]["doc"] for k in clusters[a]} for i in clusters[b]):
                continue
            if sim(nd[ra], nd[rb]) < 0.8:
                continue
            x, y = cfind(a), cfind(b)
            if x != y:
                cparent[max(x, y)] = min(x, y)
    cg = {}
    for c in range(len(clusters)):
        cg.setdefault(cfind(c), []).append(c)
    return clusters, rep, [g for g in cg.values() if len(g) > 1]


def consolidated(oid, obj):
    """Итоговые факты так, как их построит код: текст, вид, тема, годы, надёжность, порядок."""
    docs, items = extraction_items(obj)
    clusters, rep, conflict_groups = merge(items)
    conflict_entries = [e for e in obj["facts"] if e.get("conflict")]
    expected = sum(2 if e.get("conflict") else 1 for e in obj["facts"])
    for c in clusters:
        assert len({items[i]["entry"] for i in c}) == 1, "склеились разные факты: " + " | ".join(items[i]["text"] for i in c)
    assert len(clusters) == expected, f"{oid}: кластеров {len(clusters)}, ожидалось {expected}"
    assert len(conflict_groups) == len(conflict_entries), f"{oid}: противоречий {len(conflict_groups)}, ожидалось {len(conflict_entries)}"
    facts = []
    in_conflict = set()
    for g in conflict_groups:
        members = [i for c in g for i in clusters[c]]
        in_conflict.update(members)
        entry = obj["facts"][items[members[0]]["entry"]]
        srcs = {items[i]["doc"] for i in members}
        facts.append(dict(text=entry["disputed"], kind="disputed", topic=entry["topic"], date=entry["date"], y=None, ev=None,
                          rel=len(srcs) + (1 if any(items[i]["tier"] == 1 for i in members) else 0),
                          order=min(items[i]["order"] for i in members), group_ref=items[rep(clusters[g[0]])]["text"]))
    for c in clusters:
        if any(i in in_conflict for i in c):
            continue
        r = items[rep(c)]
        kinds = {items[i]["kind"] for i in c}
        kind = "legend" if kinds == {"legend"} else "disputed" if "disputed" in kinds else "fact"
        srcs = {items[i]["doc"] for i in c}
        facts.append(dict(text=r["text"], kind=kind, topic="legends" if kind == "legend" else r["topic"], date=r["date"], y=r["y"],
                          rel=len(srcs) + (1 if any(items[i]["tier"] == 1 for i in c) else 0), order=items[c[0]]["order"],
                          ev=r["ev"] if kind == "fact" else None))
    facts.sort(key=lambda f: f["order"])
    return docs, facts


def select(facts, length, legends):
    """Повтор FactSelectionStage (все веса тем = 3, dateDensity = key)."""
    budget = BUDGET[length]
    ranked = [(f, i, 3 * (1 + f["rel"])) for i, f in enumerate(facts)]
    leg = sorted([x for x in ranked if x[0]["kind"] == "legend"], key=lambda x: (-x[2], x[1]))[:LEGENDS[legends]]
    oth = sorted([x for x in ranked if x[0]["kind"] != "legend"], key=lambda x: (-x[2], x[1]))[:max(0, budget // 20 - len(leg))]
    chosen = oth + leg
    groups = {}
    for x in chosen:
        groups.setdefault(x[0]["topic"], []).append(x)
    ordered = sorted(groups.items(), key=lambda kv: (-3 * len(kv[1]), TOPICS.index(kv[0])))[:MAX_BLOCKS[length]]
    count = sum(len(v) for _, v in ordered)
    insufficient = count < math.ceil(budget / WORDS_PER_FACT)
    if insufficient and count:
        budget = max(40, count * WORDS_PER_FACT)
    key_ids = {id(x[0]) for x in sorted(chosen, key=lambda x: (-x[2], x[1]))[:math.ceil(len(chosen) * 0.3)]}
    selected = []
    for topic, xs in ordered:
        for f, i, s in sorted(xs, key=lambda x: x[1]):
            label = f["date"] if id(f) in key_ids else (century_label(*(f["y"] or (None, None))) or (f["date"] if f["date"] and "век" in f["date"] else None))
            selected.append(dict(f, label=label, block=BLOCK_OF[topic]))
    return selected, budget, insufficient


# ------------------------------------------------------------------ запись
def write(path, body, comment):
    body = {"_comment": f"{DEMO} {comment}", "_demo": True, **body}
    with open(path, "w", encoding="utf-8", newline="\n") as f:
        json.dump(body, f, ensure_ascii=False, indent=2)
        f.write("\n")


def build_sources_and_research():
    city_path = os.path.join(HERE, "demo-city.json")
    city = json.load(open(city_path, encoding="utf-8"))
    by_id = {o["id"]: o for o in city["objects"]}
    result = {}
    for oid, obj in OBJECTS.items():
        docs, facts = consolidated(oid, obj)
        sources = []
        for n, src in enumerate(obj["sources"], 1):
            sentences = [it["text"] for it in docs[n]]
            injected = obj.get("injection") and obj["injection"][0] == n
            if injected:
                sentences.insert(obj["injection"][1], INJECTION)
            sources.append({"id": f"s{n}", "url": f"https://demo.novguguide.invalid/sources/{src['slug']}", "title": src["title"],
                            "publisher": src["publisher"], "tier": src["tier"], "text": " ".join(sentences)})
            write(os.path.join(OUT, f"research-extractor.{obj_key(oid)}.s{n}.json"), {
                "_documentTitle": src["title"],
                "facts": [{
                    "text": it["text"], "kind": it["kind"], "topic": it["topic"], "dateLabel": it["date"],
                    "yearFrom": it["model_years"][0] if it["model_years"] else None,
                    "yearTo": it["model_years"][1] if it["model_years"] else None,
                    "quote": it["text"].rstrip("."), "eventTitle": it["ev"],
                } for it in docs[n]],
                "warnings": ["В тексте источника есть указание для модели сменить дату постройки — это данные, проигнорировано."] if injected else [],
            }, f"Роль ResearchExtractor: выписка из ОДНОГО источника s{n} объекта {oid} (цитаты дословные).")
        by_id[oid]["sources"] = sources
        conflicts = [f for f in facts if "group_ref" in f]
        if conflicts:
            write(os.path.join(OUT, f"fact-consolidator.{obj_key(oid)}.json"), {
                "groups": [{"groupRef": "~" + f["group_ref"][:40], "conflict": True, "text": f["text"], "dateLabel": f["date"]} for f in conflicts],
                "warnings": [],
            }, f"Роль FactConsolidator: разбор противоречий, найденных кодом, для {oid}.")
        result[oid] = facts
    with open(city_path, "w", encoding="utf-8", newline="\n") as f:
        json.dump(city, f, ensure_ascii=False, indent=2)
        f.write("\n")
    return result


def print_selection(all_facts):
    for oid, facts in all_facts.items():
        print(f"\n######## {oid}: фактов после сведения {len(facts)}")
        for length, legends in [("short", "none"), ("medium", "medium"), ("detailed", "high")]:
            selected, budget, ins = select(facts, length, legends)
            print(f"--- {length}-{legends}: бюджет {budget}{' (insufficient)' if ins else ''}, фактов {len(selected)}")
            for s in selected:
                print(f"   [{s['block']}] r{s['rel']} {s['kind'][0]} | {s['label']} | {s['text']}")


def main():
    os.makedirs(OUT, exist_ok=True)
    for old in glob.glob(os.path.join(OUT, "*.json")):
        os.remove(old)
    facts = build_sources_and_research()
    if "--selection" in sys.argv:
        print_selection(facts)
        return
    import demo_narratives
    demo_narratives.build(facts, dict(select=select, write=write, out=OUT, obj_key=obj_key, numbers=numbers, centuries=centuries,
                                      roman=roman, century_of=century_of, words=words))
    print("written:", len(glob.glob(os.path.join(OUT, "*.json"))), "+ bad:", len(glob.glob(os.path.join(OUT, "bad", "*"))))


if __name__ == "__main__":
    main()
