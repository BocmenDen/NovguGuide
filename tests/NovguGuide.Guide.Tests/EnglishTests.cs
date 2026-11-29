using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using NovguGuide.Guide.Services;
using NovguGuide.Server.V1;

namespace NovguGuide.Guide.Tests;

/// <summary>language=en: в текстовых полях ответа нет кириллицы (имена, адреса, причины, сообщения, подписи, ошибки). Без сети.</summary>
public class EnglishTests
{
    static readonly Regex Cyr = new("[А-Яа-яЁё]");

    /// <summary>Все строковые поля JSON с кириллицей: путь и значение (ссылки не в счёт).</summary>
    static List<string> Cyrillic(JsonNode? n, string path = "$")
    {
        var found = new List<string>();
        switch (n)
        {
            case JsonObject o: foreach (var kv in o) found.AddRange(Cyrillic(kv.Value, path + "." + kv.Key)); break;
            case JsonArray a: for (int i = 0; i < a.Count; i++) found.AddRange(Cyrillic(a[i], $"{path}[{i}]")); break;
            case JsonValue v when v.TryGetValue(out string? s) && s is not null && !s.StartsWith("http") && Cyr.IsMatch(s): found.Add($"{path} = {s}"); break;
        }
        return found;
    }

    [Fact]
    public void Translit_And_Names()
    {
        Assert.Equal("Sofiyskiy sobor", PlaceNames.Translit("Софийский собор"));
        Assert.Equal("Bolshaya Moskovskaya ulitsa, 5B", PlaceNames.Translit("Большая Московская улица, 5Б"));
        Assert.Equal("Shchuka", PlaceNames.Translit("Щука"));
        PlaceNames.Register("t:en1", "Тестовый кремль", "Test Kremlin", null);
        Assert.Equal("Test Kremlin", PlaceNames.En("t:en1", "Тестовый кремль"));
        Assert.Equal("Test Kremlin", PlaceNames.En(null, "Тестовый кремль"));   // остановка без id — по имени
        PlaceNames.Register("t:en2", "Тестовый собор", null, "Q999001");
        PlaceNames.LabelLookup = q => q == "Q999001" ? "Test Cathedral" : null;
        try { Assert.Equal("Test Cathedral", PlaceNames.En("t:en2", "Тестовый собор")); }
        finally { PlaceNames.LabelLookup = null; }
    }

    [Fact]
    public void Names_StripCityTail_TranslateGenericWords_CenturyPhrase()
    {
        var city = PlaceNames.City;
        PlaceNames.City = "Великий Новгород";
        try
        {
            Assert.Equal("Dvortsovaya Tower", PlaceNames.StripCity("Dvortsovaya Tower of Veliky Novgorod Detinets"));
            Assert.Equal("Saint Andrew Stratelates Church", PlaceNames.StripCity("Saint Andrew Stratelates Church in Veliky Novgorod"));
            Assert.Equal("Church of St. Paraskevi", PlaceNames.StripCity("Church of St. Paraskevi, Novgorod"));
            Assert.Equal("Novgorod Kremlin", PlaceNames.StripCity("Novgorod Kremlin"));
        }
        finally { PlaceNames.City = city; }
        Assert.Equal("Church of Vlasiya", PlaceNames.TranslitName("Церковь Власия"));
        Assert.Equal("Znamenskiy Cathedral", PlaceNames.TranslitName("Знаменский собор"));
        Assert.Equal("Dukhov Monastery", PlaceNames.TranslitName("Духов монастырь"));
        Assert.Equal("Church of Spasa Preobrazheniya na Iline Ulitse", PlaceNames.TranslitName("Церковь Спаса Преображения на Ильине улице"));
        var church = new NovguGuide.Guide.Providers.CatalogItem(new NovguGuide.Guide.Contracts.ObjectRef { Id = "c", Name = "c", Categories = [NovguGuide.Guide.Contracts.ObjectCategory.Temple], Built = "1050" });
        Assert.Equal("the forms and masonry of an 11th-century church", PlaceInterest.Reason(church, [NovguGuide.Guide.Contracts.Interest.Architecture], false, "en"));
        Assert.Equal("an 11th-century church", PlaceInterest.Reason(church, [NovguGuide.Guide.Contracts.Interest.IconsFrescoes], false, "en"));
    }

    [Fact]
    public void EnglishPass_StoryShapedJson_HasNoCyrillic()
    {
        var story = JsonNode.Parse("""
        {"type":"done","story":{"object":{"id":"t:x","name":"Церковь Спаса","address":"улица Ильина, 26"},
         "cover":{"url":"https://x/y.jpg","caption":"Церковь Спаса (1890)","author":"PastVu, снимок №218546"},
         "blocks":[{"text":"English text","photos":[{"caption":"Оригинальный крест","author":"иллюстрация статьи Википедии об объекте"}]}],
         "sources":[{"title":"Церковь Спаса на Ильине — Википедия","url":"https://ru.wikipedia.org/wiki/x"}],
         "map":{"points":[{"place":{"id":"t:y","name":"Знаменский собор","address":"улица Ильина, 30"}}]}}}
        """);
        var pass = new EnglishPass();
        pass.Fix(story);
        Assert.Empty(Cyrillic(story));
        Assert.Equal("PastVu, photo no. 218546", story!["story"]!["cover"]!["author"]!.GetValue<string>());
        Assert.Equal("Church of Spasa (1890)", story["story"]!["cover"]!["caption"]!.GetValue<string>());
        Assert.StartsWith("Wikipedia (Russian): ", story["story"]!["sources"]![0]!["title"]!.GetValue<string>());
        // блок стрима без объекта — подпись по объекту рассказа из первого события
        var block = JsonNode.Parse("""{"type":"block","block":{"photos":[{"caption":"Интерьер (1960)"}]}}""");
        pass.Fix(block);
        Assert.Equal("Church of Spasa (1960)", block!["block"]!["photos"]![0]!["caption"]!.GetValue<string>());
    }

    [Fact]
    public void Errors_InEnglish()
    {
        Assert.Equal("Coordinates are out of range.", EnglishPass.Error("validation_failed", "Координаты вне диапазона."));
        Assert.Equal("overpass returned 400.", EnglishPass.Error("provider_unavailable", "overpass вернул 400."));
        Assert.DoesNotMatch(Cyr, EnglishPass.Error("validation_failed", "Какая-то новая ошибка."));
    }

    [Fact]
    public async Task Api_En_NoCyrillic_InObjectsSuggestRoutesAndErrors()
    {
        await using var app = await GuideTestApp.StartAsync();
        var en = new { language = "en", interests = new[] { "architecture" }, timeBudgetMinutes = 120 };
        var origin = new { lat = Demo.Sofia.Latitude, lon = Demo.Sofia.Longitude };

        var objects = JsonNode.Parse(await app.Client.GetStringAsync($"/api/v1/objects?lat={origin.lat.ToString(System.Globalization.CultureInfo.InvariantCulture)}&lon={origin.lon.ToString(System.Globalization.CultureInfo.InvariantCulture)}&radius=2000&lang=en"));
        Assert.NotEmpty(objects!["objects"]!.AsArray());
        Assert.Empty(Cyrillic(objects));

        var (s1, suggest) = await app.PostAsync("/api/v1/routes/suggest", new { origin, profile = en });
        Assert.Equal(System.Net.HttpStatusCode.OK, s1);
        Assert.NotEmpty(suggest!["points"]!.AsArray());
        Assert.Empty(Cyrillic(suggest));

        var include = suggest["points"]!.AsArray().Where(p => p!["preselected"]!.GetValue<bool>()).Select(p => p!["place"]!["id"]!.GetValue<string>()).ToArray();
        var (s2, route) = await app.PostAsync("/api/v1/routes", new { origin, profile = en, include });
        Assert.Equal(System.Net.HttpStatusCode.OK, s2);
        Assert.Empty(Cyrillic(route));

        var (s3, error) = await app.PostAsync("/api/v1/routes/suggest", new { origin = new { lat = 999, lon = 0 }, profile = en });
        Assert.Equal(System.Net.HttpStatusCode.BadRequest, s3);
        Assert.Empty(Cyrillic(error));
        var (_, badProfile) = await app.PostAsync("/api/v1/routes/suggest", new { origin, profile = new { language = "en", style = "novel" } });
        Assert.Empty(Cyrillic(badProfile));
    }
}
