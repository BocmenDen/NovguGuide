using System.Text.Json.Nodes;

namespace NovguGuide.Guide.Tests;

/// <summary>§8.10: изоляция клиентов, отсутствие состояния, отсутствие секретов и персональных данных в логах.</summary>
public class IsolationTests
{
    [Fact]
    public async Task ParallelClients_WithDifferentProfiles_DoNotInterfere()
    {
        await using var app = await GuideTestApp.StartAsync();
        var a = new { @object = Demo.SofiaRef, preferences = new { textLength = "short", legendDensity = "none", includeTimeline = false } };
        var b = new { @object = Demo.SofiaRef, preferences = new { textLength = "detailed", legendDensity = "high", includeTimeline = true } };
        var tasks = Enumerable.Range(0, 16).Select(i => app.OkAsync("/api/v1/objects/card", i % 2 == 0 ? a : b)).ToList();
        var cards = await Task.WhenAll(tasks);
        for (int i = 0; i < cards.Length; i++)
        {
            bool legends = cards[i]["blocks"]!.Arr().Any(x => x["type"].S() == "legends");
            Assert.Equal(i % 2 == 1, legends);
            Assert.Equal(i % 2 == 1, cards[i]["timeline"] is not null);
        }
        // Одинаковые запросы — одинаковые ответы (кеш общих сведений не смешивает профили).
        Assert.Equal(cards[0].ToJsonString(), cards[2].ToJsonString());
        Assert.Equal(cards[1].ToJsonString(), cards[3].ToJsonString());
    }

    [Fact]
    public async Task SameRequestWithFullHistory_WorksAfterRestart_NoServerState()
    {
        var ctx = Demo.ExampleContext();
        var body = new JsonObject { ["origin"] = JsonNode.Parse("""{"latitude":58.52,"longitude":31.28}"""), ["preferences"] = ctx["preferences"]!.DeepClone(), ["history"] = ctx["history"]!.DeepClone() };
        string first, second;
        await using (var app = await GuideTestApp.StartAsync()) first = (await app.OkAsync("/api/v1/routes/generate", body.DeepClone())).ToJsonString();
        await using (var app = await GuideTestApp.StartAsync()) second = (await app.OkAsync("/api/v1/routes/generate", body.DeepClone())).ToJsonString();
        Assert.Equal(first, second);

        // История не накапливается на сервере: без истории в запросе просмотренный объект снова доступен.
        await using var fresh = await GuideTestApp.StartAsync();
        await fresh.OkAsync("/api/v1/routes/generate", body.DeepClone());
        var noHistory = await fresh.OkAsync("/api/v1/routes/generate", new { origin = Demo.Center, preferences = new { routePointCount = 7, walkingRadiusMeters = 6000 } });
        Assert.Contains("demo:sofia", noHistory["points"]!.Arr().Select(p => p["object"]!["id"].S()));
    }

    [Fact]
    public async Task Logs_ContainNoSecretsCoordinatesPhotosOrHistory()
    {
        const string llmKey = "llm-secret-XYZ-987", yandexKey = "yandex-secret-ABC-654";
        await using var app = await GuideTestApp.StartAsync(new Dictionary<string, string?>
        {
            ["Guide:Llm:ApiKey"] = llmKey, ["Guide:Yandex:ApiKey"] = yandexKey, ["Guide:Yandex:FolderId"] = "folder-secret-QQQ",
        });
        var photo = Demo.Photo(Demo.SofiaColor);
        var location = new { latitude = 58.523456, longitude = 31.274321 };
        await app.RecognizeAsync(photo, new { location, accuracyMeters = 12, city = "Великий Новгород" });
        await app.OkAsync("/api/v1/routes/generate", new
        {
            origin = location,
            history = new { viewedObjects = new[] { new { objectId = "demo:sofia", viewedAt = "2026-11-24T12:34:56Z" } }, previousRoutes = new[] { new { routeId = "my-private-route-777", pointIds = new[] { "demo:palace" } } } },
        });
        await app.OkAsync("/api/v1/quizzes/generate", new { materials = new[] { new { id = "private-material-555", facts = new[] { new { id = "f1", text = "Личная заметка пользователя 4242." } } } } });
        await app.PostAsync("/api/v1/objects/card", "{broken");

        var logs = app.Logs.All;
        Assert.NotEmpty(app.Logs.Lines);
        foreach (var secret in new[] { llmKey, yandexKey, "folder-secret-QQQ" }) Assert.DoesNotContain(secret, logs);
        foreach (var coord in new[] { "58.523456", "31.274321", "58,523456", "58.52", "31.27" }) Assert.DoesNotContain(coord, logs);
        Assert.DoesNotContain(Convert.ToBase64String(photo)[..24], logs);
        foreach (var personal in new[] { "12:34:56", "my-private-route-777", "private-material-555", "Личная заметка", "Великий Новгород" }) Assert.DoesNotContain(personal, logs);
    }
}

/// <summary>§8.11: сквозные HTTP-сценарии; клиент сам передаёт полученные данные обратно.</summary>
public class EndToEndTests
{
    [Fact]
    public async Task Recognize_Card_TimelineImage_Route_Quiz()
    {
        await using var app = await GuideTestApp.StartAsync();

        // 1. Распознавание по фото и GPS.
        var (_, recognition) = await app.RecognizeAsync(Demo.Photo(Demo.SofiaColor), new { location = Demo.Sofia, accuracyMeters = 10, locale = "ru" });
        Assert.Equal("recognized", recognition!["status"].S());
        var objectRef = recognition["candidates"]![0]!.DeepClone();

        // 2. Карточка по подтверждённому ObjectRef (клиент возвращает его как есть).
        var history = new JsonObject { ["viewedObjects"] = new JsonArray(), ["previousRoutes"] = new JsonArray() };
        var card = await app.OkAsync("/api/v1/objects/card", new JsonObject
        {
            ["object"] = objectRef.DeepClone(),
            ["preferences"] = JsonNode.Parse("""{"textLength":"medium","legendDensity":"low","includeTimeline":true}"""),
            ["history"] = history.DeepClone(),
        });
        CardAssert.ReferencesResolve(card);
        var events = card["timeline"]!["events"]!.Arr().ToList();
        Assert.NotEmpty(events);
        history["viewedObjects"]!.AsArray().Add(new JsonObject { ["objectId"] = card["object"]!["id"].S(), ["viewedAt"] = "2026-11-24T12:00:00Z" });

        // 3. Изображение для события без картинки — отдельным вызовом, реконструкция только по явному разрешению.
        var ev = events.First(e => e["image"] is null);
        var image = await app.OkAsync("/api/v1/objects/timeline/image", new JsonObject
        {
            ["object"] = card["object"]!.DeepClone(), ["event"] = ev.DeepClone(), ["mode"] = "archivalOrReconstruction",
        });
        Assert.Equal("reconstruction", image["kind"].S());

        // 4. Маршрут от объекта с историей просмотров.
        var route = await app.OkAsync("/api/v1/routes/generate", new JsonObject
        {
            ["origin"] = card["object"]!["location"]!.DeepClone(),
            ["preferences"] = JsonNode.Parse("""{"routePointCount":3,"objectCategories":["temple","architecture","historicBuilding"]}"""),
            ["history"] = history.DeepClone(),
            ["constraints"] = new JsonObject { ["startObjectId"] = card["object"]!["id"].S() },
        });
        var routeIds = route["points"]!.Arr().Select(p => p["object"]!["id"].S()).ToList();
        // Старт у собора: палата, звонница и «Тысячелетие» ближе 150 м — это точка старта, не остановки маршрута.
        Assert.Equal(2, routeIds.Count);
        Assert.DoesNotContain("demo:belfry", routeIds);
        Assert.DoesNotContain("demo:sofia", routeIds);
        history["previousRoutes"]!.AsArray().Add(new JsonObject { ["routeId"] = route["id"].S(), ["pointIds"] = new JsonArray(routeIds.Select(i => (JsonNode)i).ToArray()), ["createdAt"] = "2026-11-24T13:00:00Z" });

        // 5. Тест по сохранённой карточке.
        var quiz = await app.OkAsync("/api/v1/quizzes/generate", new JsonObject
        {
            ["materials"] = new JsonArray(new JsonObject
            {
                ["id"] = "card-1", ["objectId"] = card["object"]!["id"].S(), ["title"] = card["title"]!.DeepClone(),
                ["facts"] = card["facts"]!.DeepClone(), ["sources"] = card["sources"]!.DeepClone(),
            }),
            ["questionCount"] = 3,
        });
        Assert.Equal(3, quiz["questions"]!.AsArray().Count);

        // Повторный маршрут с накопленной историей не повторяет точки.
        var next = await app.OkAsync("/api/v1/routes/generate", new JsonObject
        {
            ["origin"] = card["object"]!["location"]!.DeepClone(),
            ["preferences"] = JsonNode.Parse("""{"routePointCount":3,"walkingRadiusMeters":6000}"""),
            ["history"] = history.DeepClone(),
        });
        Assert.Empty(next["points"]!.Arr().Select(p => p["object"]!["id"].S()).Intersect(routeIds.Append("demo:sofia")));
    }

    [Fact]
    public async Task Search_Then_Card()
    {
        await using var app = await GuideTestApp.StartAsync();
        var found = await app.OkAsync("/api/v1/objects/search", new { query = "Тысячелетие России", location = Demo.Center });
        var obj = found["items"]![0]!;
        Assert.Equal("demo:millennium", obj["id"].S());
        var card = await app.OkAsync("/api/v1/objects/card", new JsonObject { ["object"] = obj.DeepClone() });
        CardAssert.ReferencesResolve(card);
        Assert.Equal("demo:millennium", card["object"]!["id"].S());
        Assert.Null(card["object"]!["distanceMeters"]);
    }
}
