using System.Text.Json.Serialization;

namespace NovguGuide.Guide.Services.Fast;

/// <summary>Вид блока быстрой карточки (как в старом приложении: зацепка, разделы, предания, факты, «посмотрите сами», вопрос, хронология).</summary>
[JsonConverter(typeof(JsonStringEnumConverter<FastBlockKind>))]
public enum FastBlockKind { Hook, Summary, Dating, Text, Legend, Facts, Look, Question, Timeline, Items }

/// <summary>Блок в плане карточки: план строит код по персонализации, модель только заполняет.</summary>
public sealed record FastPlanBlock(string Key, FastBlockKind Kind, string Heading, int Words);

/// <summary>Предложение или пункт карточки со ссылками на фрагменты [n].</summary>
public sealed class FastEntry
{
    public string Text { get; set; } = "";
    public List<int> Cites { get; set; } = [];
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Date { get; set; }
    /// <summary>Элемент фокус-блока: название (образ, элемент здания, человек, предание, точка съёмки).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Title { get; set; }
    /// <summary>Элемент фокус-блока: где увидеть / кто такой.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Where { get; set; }
    /// <summary>Секунда от начала запроса, когда пункт прошёл проверку (для замеров).</summary>
    public double At { get; set; }
}

public sealed class FastBlock
{
    public string Key { get; set; } = "";
    public FastBlockKind Kind { get; set; }
    public string Heading { get; set; } = "";
    /// <summary>Абзацы из предложений (для Hook, Summary, Text, Legend).</summary>
    public List<List<FastEntry>> Paragraphs { get; set; } = [[]];
    /// <summary>Пункты (для Facts, Look, Question, Timeline, Dating).</summary>
    public List<FastEntry> Items { get; set; } = [];
    public double? FirstAt { get; set; }
    public double? DoneAt { get; set; }
    [JsonIgnore] internal string Buffer = "";
    [JsonIgnore] public bool IsEmpty => Items.Count == 0 && Paragraphs.All(p => p.Count == 0);
}

/// <summary>Что вырезала проверка и почему (видно в диагностике, не пользователю).</summary>
public sealed record FastRemoved(string Block, string Text, string Reason, double At);

/// <summary>Предложение, у которого ссылка [n] переадресована на другой фрагмент.</summary>
public sealed record FastRedirect(string Text, string Reason, int To);

/// <summary>Событие потоковой выдачи: блок открыт, пункт принят, пункт вырезан, блок закрыт.</summary>
public sealed record FastCardEvent(string Type, string BlockKey, FastBlockKind Kind, string? Heading = null, FastEntry? Entry = null, string? Reason = null);

/// <summary>Пронумерованный фрагмент источника, который видит модель.</summary>
public sealed class FastFragment
{
    public int N { get; set; }
    public string Url { get; set; } = "";
    public string Title { get; set; } = "";
    public string Host { get; set; } = "";
    public string Query { get; set; } = "";
    public double Score { get; set; }
    public string Text { get; set; } = "";
    [JsonIgnore] public List<string> Chunks { get; set; } = [];
    [JsonIgnore] public List<string> AllWindows { get; set; } = [];
    [JsonIgnore] public double TavilyScore { get; set; }
    [JsonIgnore] public bool IsOverview { get; set; }
}
