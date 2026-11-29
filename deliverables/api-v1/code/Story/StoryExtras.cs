using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace NovguGuide.Guide.Services.Story;

/// <summary>
/// Наглядные элементы шага (вариант flowx): терпимый разбор ответа модели и проверка кодом по фрагментам.
/// Элемент без опоры на текст источника выбрасывается — наглядность не должна приносить выдумки.
/// </summary>
public static class StoryExtras
{
    static string S(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s.Trim() : n is JsonValue v2 ? v2.ToString() : "";
    static string? N(string s) => s.Length > 0 ? s : null;

    public static List<StoryExtra>? Parse(JsonNode? node)
    {
        if (node is null) return null;
        var list = new List<StoryExtra>();
        // Gemma пишет и массив [{type,...}], и словарь {"number": {...}, "quote": {...}}, и один объект {type,...}
        IEnumerable<(string Key, JsonNode? Node)> items = node switch
        {
            JsonArray a => a.Select(x => ("", x)),
            JsonObject o when o["type"] is not null => [("", o)],
            JsonObject o => o.Select(kv => (kv.Key, kv.Value)),
            _ => [],
        };
        foreach (var (key, n) in items)
        {
            if (n is not JsonObject o) continue;
            var type = (S(o["type"]) is { Length: > 0 } tp ? tp : key).ToLowerInvariant().Replace("-", "_");
            var e = new StoryExtra
            {
                Type = type, Text = N(S(o["text"]) is { Length: > 0 } t ? t : S(o["quote"])), Who = N(S(o["who"]) is { Length: > 0 } w ? w : S(o["author"])),
                Value = N(S(o["value"])), Caption = N(S(o["caption"])),
                LeftTitle = N(S(o["leftTitle"]) is { Length: > 0 } lt ? lt : S(o["left_title"])), Left = N(S(o["left"])),
                RightTitle = N(S(o["rightTitle"]) is { Length: > 0 } rt ? rt : S(o["right_title"])), Right = N(S(o["right"])),
                Answer = N(S(o["answer"])),
                SourceIds = (o["sourceIds"] ?? o["source_ids"] ?? o["sources"]) is JsonArray ids
                    ? ids.Select(x => int.TryParse(S(x), out var i) ? i : 0).Where(i => i > 0).ToList() : [],
            };
            if (o["items"] is JsonArray its)
                e.Items = its.OfType<JsonObject>().Select(x => new StoryExtraItem { Date = S(x["date"]), Text = S(x["text"]) is { Length: > 0 } tx ? tx : S(x["event"]) })
                    .Where(x => x.Date.Length > 0 && x.Text.Length > 0).ToList();
            list.Add(e);
        }
        return list;
    }

    static readonly Regex Word = new(@"[\p{L}\d]{4,}", RegexOptions.Compiled);
    static HashSet<string> Stems(string s) => Word.Matches(s.ToLowerInvariant()).Select(m => m.Value.Length > 6 ? m.Value[..6] : m.Value).ToHashSet();

    internal static double Support(string claim, string source)
    {
        var c = Stems(StoryChecks.StripCites(claim)); if (c.Count == 0) return 0;
        var s = Stems(source); return c.Count(s.Contains) / (double)c.Count;
    }

    /// <summary>Проверить элементы всех шагов; вернуть число выброшенных.</summary>
    public static int Validate(List<StoryStep> steps, IReadOnlyList<StoryFragment> fragments, string style, List<string> warnings)
    {
        int dropped = 0;
        string Src(List<int> ids) => string.Join("\n", (ids.Count > 0 ? fragments.Where(f => ids.Contains(f.N)) : fragments).Select(f => f.Text));
        foreach (var st in steps)
        {
            if (st.Extras is null) continue;
            var keep = new List<StoryExtra>();
            foreach (var e in st.Extras)
            {
                var src = Src(e.SourceIds);
                bool ok = e.Type switch
                {
                    "quote" => e.Text is { Length: > 10 } q && Support(q, src) >= 0.7,
                    "number" => e.Value is { Length: > 0 } v && e.Caption is { Length: > 0 } && Regex.Matches(v, @"\d+").All(m => src.Contains(m.Value)) && Regex.IsMatch(v, @"\d"),
                    "compare" => e.Left is { Length: > 0 } l && e.Right is { Length: > 0 } r && Support(l, src) >= 0.5 && Support(r, src) >= 0.5,
                    "timeline" => (e.Items = e.Items?.Where(i => Regex.Matches(i.Date, @"\d{3,4}").All(m => src.Contains(m.Value)) && Support(i.Text, src) >= 0.4).ToList()) is { Count: >= 2 },
                    "riddle" => style == "kids" && e.Text is { Length: > 5 } && e.Answer is { Length: > 0 },
                    _ => false,
                };
                // элемент не должен повторять текст шага
                if (ok && e.Type is "quote" or "compare" && Support(e.Text ?? (e.Left + " " + e.Right), st.Text) > 0.85) ok = false;
                if (ok) keep.Add(e); else dropped++;
            }
            st.Extras = keep.Take(2).ToList();
        }
        if (dropped > 0) warnings.Add($"Наглядные элементы без опоры на источник выброшены: {dropped}.");
        return dropped;
    }

    /// <summary>«Тогда и сейчас»: старое фото из хронологии рядом с обложкой — к первому шагу.</summary>
    public static void ThenNow(StoryResult r)
    {
        if (r.Cover is null || r.Steps.Count == 0) return;
        var old = r.Timeline.Where(t => t.OldPhoto is not null).Select(t => (t.Date, Photo: t.OldPhoto!)).FirstOrDefault();
        if (old.Photo is null) return;
        var first = r.Steps[0];
        first.Extras ??= [];
        first.Extras.Insert(0, new StoryExtra { Type = "then_now", Caption = $"{old.Date}: {old.Photo.Caption}", Then = old.Photo, Now = r.Cover });
    }
}
