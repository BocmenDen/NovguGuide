using System.Text.Json;
using System.Text.Json.Nodes;
using NovguGuide.Guide.Contracts;

namespace NovguGuide.Guide.Mock;

/// <summary>Демонстрационные данные mock-режима (Fixtures/demo-city.json + записанные ответы модели Fixtures/llm/*).</summary>
public sealed class DemoData
{
    public sealed class DemoSource
    {
        public string Id { get; set; } = "";
        public string Url { get; set; } = "";
        public string Title { get; set; } = "";
        public string? Publisher { get; set; }
        public string Text { get; set; } = "";
        /// <summary>Надёжность: 1 — музей/энциклопедия, 2 — Википедия, 3 — прочее.</summary>
        public int Tier { get; set; } = 3;
    }

    public sealed class DemoImage
    {
        public string Id { get; set; } = "";
        public int? YearFrom { get; set; }
        public int? YearTo { get; set; }
        public string Caption { get; set; } = "";
        public string Url { get; set; } = "";
        public string? Attribution { get; set; }
        public string? License { get; set; }
    }

    public sealed class DemoObject
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public List<string> Aliases { get; set; } = [];
        public List<ObjectCategory> Categories { get; set; } = [];
        public GeoPoint? Location { get; set; }
        public string? Address { get; set; }
        public double? Popularity { get; set; }
        /// <summary>Комплекс (например, «Новгородский кремль»): объекты комплекса — одна остановка маршрута.</summary>
        public string? Complex { get; set; }
        public string DemoPhotoColor { get; set; } = "#000000";
        public List<DemoSource> Sources { get; set; } = [];
        public List<DemoImage> Images { get; set; } = [];

        public ObjectRef ToRef() => new()
        {
            Id = Id, Name = Name, Aliases = [.. Aliases], Categories = [.. Categories], Location = Location, Address = Address,
            SourceRefs = ["demo-catalog:" + Id], IsDemo = true,
        };
    }

    sealed class File
    {
        public string City { get; set; } = "";
        public List<DemoObject> Objects { get; set; } = [];
        public string AmbiguousPhotoColor { get; set; } = "";
        public List<string> AmbiguousObjectIds { get; set; } = [];
    }

    public string City { get; }
    public IReadOnlyList<DemoObject> Objects { get; }
    public string AmbiguousPhotoColor { get; }
    public IReadOnlyList<string> AmbiguousObjectIds { get; }

    /// <summary>Дата «получения» демонстрационных источников — фиксированная, чтобы ответы были воспроизводимы.</summary>
    public static readonly DateTimeOffset RetrievedAt = new(2026, 11, 1, 0, 0, 0, TimeSpan.Zero);

    public DemoData(string? fixturesDir = null)
    {
        var dir = fixturesDir ?? Path.Combine(AppContext.BaseDirectory, "Fixtures");
        var f = JsonSerializer.Deserialize<File>(System.IO.File.ReadAllText(Path.Combine(dir, "demo-city.json")), GuideJson.Options)
                ?? throw new InvalidOperationException("demo-city.json пуст");
        City = f.City;
        Objects = f.Objects;
        AmbiguousPhotoColor = f.AmbiguousPhotoColor;
        AmbiguousObjectIds = f.AmbiguousObjectIds;
        Fixtures = new LlmFixtures(Path.Combine(dir, "llm"));
    }

    public DemoObject? Find(string id) => Objects.FirstOrDefault(o => o.Id == id);

    /// <summary>Записанные ответы модели из Fixtures/llm.</summary>
    public LlmFixtures Fixtures { get; }
}
