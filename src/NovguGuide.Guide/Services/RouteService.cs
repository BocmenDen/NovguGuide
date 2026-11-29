using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using NovguGuide.Guide.Contracts;
using NovguGuide.Guide.Llm;
using NovguGuide.Guide.Providers;

namespace NovguGuide.Guide.Services;

/// <summary>
/// Маршрут (§2 плана). Кандидаты каталога в радиусе выбранного транспорта → исключения (старт &lt; 150 м, история,
/// дубли, категории) → комплексы рядом стоящих объектов становятся одной остановкой → RouteRanker (если доступен) только
/// повышает интерес, порядок не задаёт → матрица времени OSRM table → отбор под бюджет и порядок обхода кодом
/// (<see cref="RoutePlanner"/>: ближайший сосед + 2-opt) → проверка ограничений → геометрия OSRM.
/// В разреженном районе — честный ответ и вариант на машине. Служебные детали — в diagnostics.
/// </summary>
public sealed class RouteService(GuideOptions options, IObjectCatalog catalog, IRoutingProvider? routing, GuideLlm llm, ILogger<RouteService> log)
{
    /// <summary>Объект ближе этого к origin считается точкой старта и в маршрут не попадает.</summary>
    public const double StartRadiusMeters = 150;
    /// <summary>Сколько остановок отдаём на матрицу времени (публичный OSRM ограничивает размер table).</summary>
    const int MaxStopsForMatrix = 24;
    const int MaxMembersPerStop = 4;
    /// <summary>На машине объекты ближе этого к главному объекту остановки — её подпункты (одна парковка).</summary>
    public const double CarClusterMeters = 600;
    /// <summary>Центр города для машины: в радиусе — не больше двух стоянок.</summary>
    public const double CarCoreMeters = 2200; // Кремль и вся Торговая сторона с Красным полем
    public const int CarCoreStops = 2;

    /// <summary>
    /// Радиус кандидатов, м. Пешком растёт с бюджетом: за ~60 % времени можно дойти до места и ещё осмотреть его
    /// (120 мин ≈ 4 км, 495 мин ≈ 17 км, потолок 25 км), но не меньше 2,5 км.
    /// </summary>
    public static int RadiusFor(Transport t, int? budgetMinutes = null) => t switch
    {
        Transport.Car => 25000,
        Transport.Bike => 8000,
        _ => budgetMinutes is { } b ? Math.Clamp((int)(b * 60 * Geo.WalkingSpeed * 0.6 / Geo.DetourFactor), 2500, 25000) : 2500,
    };
    public static int VisitSecondsFor(Transport t) => t == Transport.Car ? 15 * 60 : 10 * 60;
    static string Label(Transport t, bool en = false) => en
        ? t switch { Transport.Car => "By car", Transport.Bike => "By bike", _ => "On foot" }
        : t switch { Transport.Car => "На машине", Transport.Bike => "На велосипеде", _ => "Пешком" };
    /// <summary>Текст для пользователя на языке маршрута.</summary>
    static string T(Route r, string ru, string en) => r.Language == "en" ? en : ru;

    sealed record Pool(List<CatalogItem> Items, List<string> Excluded, int StartComplexHeld = 0);

    public async Task<Route> GenerateAsync(RouteRequest req, CancellationToken ct)
    {
        InputValidator.Location(req.Origin, "origin", required: true);
        var origin = req.Origin!;
        var prefs = InputValidator.Prefs(req.Preferences);
        var history = InputValidator.History(req.History);
        var constraints = req.Constraints ?? new RouteConstraints();
        constraints.ExcludeObjectIds ??= [];
        var transport = prefs.Transport ?? Transport.Walk;
        int? budget = prefs.TimeBudgetMinutes;
        var route = new Route { Origin = origin, Transport = transport, TimeBudgetMinutes = budget, Language = prefs.Language == "en" ? "en" : "ru" };
        int radius = prefs.Transport is null ? prefs.WalkingRadiusMeters : RadiusFor(transport, budget);

        constraints.MustVisitObjectIds ??= [];
        if (constraints.Finish is not null) InputValidator.Location(constraints.Finish, "constraints.finish", required: true);
        var only = constraints.OnlyMustVisit && constraints.MustVisitObjectIds.Count > 0;
        // С бюджетом времени главное в комплексе у старта (собор, музей в кремле) — тоже остановки: стоять во дворе ≠ побывать внутри.
        var pool = await PoolAsync(origin, radius, prefs, history, constraints, route, ct, keepStartComplex: budget is not null);
        // Новый режим (время + транспорт): интерес и порядок считает код, RouteRanker не вызывается — экономим вызов LLM
        // (§5: ≤ 12 вызовов на маршрут из 4 точек с карточками). Старый режим «N точек» — как раньше.
        var reasons = budget is null ? await RankAsync(pool.Items, prefs, ct) : (Boost: new Dictionary<string, double>(), Reasons: new Dictionary<string, string>());
        var required = constraints.MustVisitObjectIds.ToHashSet();
        var stops = Stops(origin, pool.Items, prefs, reasons.Boost, transport, budget is null ? prefs.RoutePointCount : MaxMembersPerStop, required, budget, CityCenter);
        var (plan, input) = await PlanAsync(origin, stops, prefs, transport, constraints.Finish, ct, allowLoop: !only);
        // Старт в комплексе обычно значит «его уже видно» (у Софии — Кремль). Но если без комплекса прогулка заполняет
        // меньше 60 % времени (сценарий B, Ярославово дворище: остальное далеко), его храмы и есть маршрут — пересчитываем с ними.
        if (!only && budget is not null && pool.StartComplexHeld > 0 && plan.TravelSeconds + plan.VisitSeconds < 0.6 * budget.Value * 60)
        {
            var wide = await PoolAsync(origin, radius, prefs, history, constraints, new Route(), ct, keepStartComplex: true);
            var wideStops = Stops(origin, wide.Items, prefs, reasons.Boost, transport, MaxMembersPerStop, required, budget, CityCenter);
            var (widePlan, wideInput) = await PlanAsync(origin, wideStops, prefs, transport, constraints.Finish, ct);
            if (Objects(widePlan, wideInput) > Objects(plan, input))
            {
                RequestDiagnostics.Note($"Без комплекса у старта маршрут заполнял {(plan.TravelSeconds + plan.VisitSeconds) / 60:F0} из {budget} мин — комплекс включён.");
                (pool, stops, plan, input) = (wide, wideStops, widePlan, wideInput);
            }
        }
        if (budget is not null && plan.TravelSeconds + plan.VisitSeconds > budget * 60 && plan.Order.Any(i => input.Stops[i].Required))
            route.Warnings.Add(T(route, $"С обязательными точками прогулка займёт около {(plan.TravelSeconds + plan.VisitSeconds) / 60:F0} мин — больше выбранных {budget} мин.",
                $"With the chosen places the walk takes about {(plan.TravelSeconds + plan.VisitSeconds) / 60:F0} min — more than the selected {budget} min."));

        // Разреженный район: в бюджет влезает меньше двух остановок — честно говорим и считаем вариант на машине.
        if (budget is not null && Objects(plan, input) < 2 && transport != Transport.Car && required.Count == 0)
            await SparseAsync(route, origin, prefs, history, constraints, plan, input, ct);
        else if (!only && budget is not null && transport == Transport.Walk && route.Message is null)
        {
            // Старт далеко от центра (сценарий C, Юрьев монастырь): маршрут рядом есть, но честно говорим, что центр не вошёл.
            var center = new GeoPoint(options.Routing.CenterLatitude, options.Routing.CenterLongitude);
            bool reachesCentre = plan.Order.Any(i => Geo.DistanceMeters(center, input.Stops[i].Location) < 1500);
            if (Geo.DistanceMeters(origin, center) > 3000 && !reachesCentre)
            {
                var km = Geo.DistanceMeters(origin, center) * Geo.DetourFactor / 1000;
                route.Message = T(route, $"До центра города около {km:F1} км — пешком примерно {km * 1000 / Geo.WalkingSpeed / 60:F0} мин, в этот маршрут он не вошёл.",
                    $"The city centre is about {km.ToString("F1", System.Globalization.CultureInfo.InvariantCulture)} km away — roughly {km * 1000 / Geo.WalkingSpeed / 60:F0} min on foot, so it is not part of this route.");
                // Мест рядом мало (сценарий F) — предлагаем реальную альтернативу на машине, а не только предупреждение.
                if (Objects(plan, input) <= 2 && required.Count == 0
                    && await CarAlternativeAsync(route, origin, prefs, history, constraints, ct) is { } names)
                    route.Message += CarHint(route, names.Count);
            }
        }

        if (budget is null && Objects(plan, input) < prefs.RoutePointCount)
        {
            int got = Objects(plan, input);
            var why = pool.Excluded.Count > 0 ? " Исключено: " + string.Join(", ", pool.Excluded) + "." : "";
            route.Warnings.Add((got == 0
                ? "Подходящих мест в радиусе не найдено с учётом исключений и интересов."
                : $"Подходящих мест меньше запрошенного: {got} из {prefs.RoutePointCount}. Исключённые точки не повторяются.") + why);
        }

        // Бюджет проверяем по фактическим плечам геосервиса (между всеми подпунктами), а не только по матрице
        // остановок: не укладываемся — убираем наименее ценную остановку и пересчитываем порядок.
        var order = plan.Order;
        var baseWarnings = route.Warnings.ToList();
        int trimmed = 0;
        while (true)
        {
            route.Points.Clear(); route.Stops.Clear(); route.Geometry = null;
            route.Warnings = baseWarnings.ToList();
            Materialize(route, order, input, reasons.Reasons, prefs, Leaders(pool.Items, prefs));
            await AttachGeometryAsync(route, input, transport, ct);
            if (budget is null || route.EstimatedTotalMinutes is null || route.EstimatedTotalMinutes <= budget) break;
            if (order.All(i => input.Stops[i].Required)) break; // сверх бюджета только обязательные — предупреждение уже есть
            // Убираем остановку с наименьшей ценностью на сэкономленную минуту (объезд + осмотр), а не просто наименее ценную:
            // иначе остаётся дальняя слабая точка-крюк (сценарий G: крюк на запад к церкви Александра Невского).
            var drop = order.Where(i => !input.Stops[i].Required).OrderBy(i => input.Stops[i].Score / Math.Max(60, SavedSeconds(input, order, i))).First();
            var weak = input.Stops[drop];
            if (weak.Members.Count > 1)
            {
                // Комплекс: сначала убираем наименее интересный подпункт.
                var kept = weak.Members.Take(weak.Members.Count - 1).ToList();
                var keptVisit = StopVisit(kept, prefs, transport, budget);
                input.Stops[drop] = new PlanStop
                {
                    Members = kept, Complex = weak.Complex, Required = weak.Required, Filler = weak.Filler,
                    Score = weak.Score * 0.9, VisitSeconds = keptVisit.Values.Sum() * 60, VisitById = keptVisit,
                };
                order = RoutePlanner.Improve(input, order);
            }
            else if (order.Count > 1) order = RoutePlanner.Improve(input, order.Where(i => i != drop).ToList());
            else break;
            trimmed++;
        }
        // Бюджет добираем до 85–100 %; не набирается (по интересам рядом мало) — честно говорим, сколько вышло
        if (!only && budget is not null && required.Count == 0 && route.Message is null && route.EstimatedTotalMinutes is { } filled && route.Points.Count > 0
            && filled < 0.85 * budget.Value)
            route.Message = T(route, $"По вашим интересам рядом набралось мест на {filled} из {budget} мин — у любимых можно задержаться подольше.",
                $"Places matching your interests nearby fill {filled} of {budget} min — feel free to linger at your favourites.");
        route.Id = Ids.Stable("route-", origin.ToString(), transport.ToString(), string.Join(",", route.Points.Select(p => p.Object.Id)));
        if (budget is not null && route.EstimatedTotalMinutes is { } est)
            plan.Checks.Add(new PlanCheck("budgetActual", est <= budget || order.All(i => input.Stops[i].Required), $"по плечам геосервиса: {est} из {budget} мин{(trimmed > 0 ? $", убрано остановок: {trimmed}" : "")}"));

        RequestDiagnostics.Set("routePlan", new JsonObject
        {
            ["transport"] = transport.ToString().ToLowerInvariant(),
            ["radiusMeters"] = radius,
            ["candidates"] = pool.Items.Count,
            ["stopsConsidered"] = input.Stops.Count,
            ["matrixFromRoutingService"] = input.Matrix.FromRoutingService,
            ["loop"] = input.Loop,
            ["finish"] = input.Finish is null ? null : "задан пользователем",
            ["mustVisit"] = required.Count,
            ["maxLegMinutes"] = input.MaxLegSeconds / 60,
            ["removedForConstraints"] = plan.RemovedForConstraints,
            ["trimmedForBudget"] = trimmed,
            ["valid"] = plan.Valid,
            ["checks"] = new JsonArray(plan.Checks.Select(c => (JsonNode)new JsonObject { ["name"] = c.Name, ["passed"] = c.Passed, ["detail"] = c.Detail }).ToArray()),
            // Лучшие кандидаты-остановки (для разбора, почему в маршрут не вошло очевидное): без координат пользователя.
            ["topStops"] = new JsonArray(input.Stops.Select((s, i) => (s, i)).OrderByDescending(x => x.s.Score).Where((x, rank) => rank < 12 || plan.Order.Contains(x.i)).Select(x => (JsonNode)new JsonObject
            {
                ["name"] = x.s.Members[0].Object.Name,
                ["members"] = x.s.Members.Count,
                ["complex"] = x.s.Complex,
                ["score"] = Math.Round(x.s.Score, 2),
                ["visitMin"] = x.s.VisitSeconds / 60,
                ["fromStartMin"] = Math.Round(input.Matrix.Seconds[0, x.i + 1] / 60, 1),
                ["taken"] = plan.Order.Contains(x.i),
            }).ToArray()),
        });
        if (route.Points.Any(p => p.Object.IsDemo)) route.Warnings.Add(T(route, "DEMO: точки и геометрия — демонстрационные данные mock-режима.", "DEMO: places and geometry are mock-mode demo data."));
        log.LogInformation("Route: {Transport}, {Stops} stops, {Points} points, status {Status}, valid {Valid}",
            transport, route.Stops.Count, route.Points.Count, route.RoutingStatus, plan.Valid);
        return route;
    }

    /// <summary>
    /// Маршрут в 2 шага, шаг 1: <paramref name="max"/> лучших мест по интересам рядом; те, что входят в маршрут под бюджет
    /// (тот же расчёт, что у <see cref="GenerateAsync"/>), отмечены Preselected и идут первыми в порядке обхода.
    /// </summary>
    public async Task<RouteSuggestion> SuggestAsync(RouteRequest req, CancellationToken ct, int max = 15)
    {
        var route = await GenerateAsync(req, ct);
        var prefs = InputValidator.Prefs(req.Preferences);
        var history = InputValidator.History(req.History);
        var transport = prefs.Transport ?? Transport.Walk;
        var origin = req.Origin!;
        var pool = await PoolAsync(origin, prefs.Transport is null ? prefs.WalkingRadiusMeters : RadiusFor(transport, prefs.TimeBudgetMinutes), prefs, history, new RouteConstraints(), new Route(), ct, keepStartComplex: prefs.TimeBudgetMinutes is not null);
        var byId = pool.Items.ToDictionary(c => c.Object.Id);
        var main = Leaders(pool.Items, prefs);
        var must = (req.Constraints?.MustVisitObjectIds ?? []).ToHashSet();
        var result = new RouteSuggestion { Route = route, Message = route.Message, Warnings = route.Warnings.Where(w => !w.StartsWith("DEMO") && !w.StartsWith("С обязательными") && !w.StartsWith("With the chosen")).ToList() };
        // отмеченные вручную места дают маршрут дольше бюджета — говорим это одной фразой
        if (must.Count > 0 && prefs.TimeBudgetMinutes is { } bud && route.EstimatedTotalMinutes is { } est && est > bud)
            result.Message = T(route, $"С выбранными местами выходит ≈ {est} мин — больше времени, чем вы указали.", $"With the places you picked it comes to ≈ {est} min — more than the time you set.");
        // время осмотра точки — по её виду (главный объект остановки полностью, подпункт — 60 %), как в маршруте
        int Visit(CatalogItem c, bool sub) => StopVisit([c], prefs, transport, prefs.TimeBudgetMinutes).Values.Sum();
        foreach (var stop in route.Stops.OrderBy(s => s.Order))
        {
            // главный объект остановки — самый ценный (как в планировщике), а не первый по порядку обхода
            var primary = stop.PointIds.OrderByDescending(id => byId.TryGetValue(id, out var c) ? Interest(c, prefs, 0) : 0).First();
            for (int k = 0; k < stop.PointIds.Count; k++)
            {
                var p = route.Points.First(x => x.Object.Id == stop.PointIds[k]);
                result.Points.Add(new SuggestedPoint
                {
                    Object = p.Object, Reason = p.Reason, Preselected = true, InterestLevel = p.InterestLevel, Required = must.Contains(p.Object.Id),
                    VisitMinutes = p.VisitMinutes > 0 ? p.VisitMinutes : Math.Max(1, stop.VisitMinutes / stop.PointIds.Count),
                });
            }
        }
        // остальное — самые ценные по интересам места рядом (главное не выпадает: отбор по ценности, а не по удалённости)
        var taken = result.Points.Select(p => p.Object.Id).ToHashSet();
        var extra = Stops(origin, pool.Items, prefs, [], transport, MaxMembersPerStop, null, prefs.TimeBudgetMinutes, CityCenter)
            .SelectMany(s => s.Members.Select((m, k) => (m, sub: k > 0)))
            .Where(x => !taken.Contains(x.m.Object.Id))
            .DistinctBy(x => x.m.Object.Id)
            .OrderByDescending(x => Interest(x.m, prefs, 0)).ThenBy(x => x.m.Object.Id, StringComparer.Ordinal);
        foreach (var (m, sub) in extra)
        {
            if (result.Points.Count >= max) break;   // предвыбранные идут все (в долгой прогулке их больше max), добор — до max
            result.Points.Add(new SuggestedPoint
            {
                Object = m.Object.Plain(), Reason = DefaultReason(m, prefs, main.Contains(m)), Preselected = false,
                VisitMinutes = Visit(m, sub), InterestLevel = LevelOf(m, prefs, main),
            });
        }
        // «по пути»: мелочь рядом с предвыбранным (не больше двух) — отдельным добором, не предвыбрана и не выше ★
        var chosen = result.Points.Where(p => p.Preselected && p.Object.Location is not null).Select(p => p.Object.Location!).ToList();
        foreach (var t in pool.Items.Where(c => PlaceValue.IsTrifle(c) && !result.Points.Any(p => p.Object.Id == c.Object.Id) && c.Object.Location is not null
                     && chosen.Any(l => Geo.DistanceMeters(l, c.Object.Location!) <= 400))
                     .OrderByDescending(c => c.Significance ?? 0).ThenBy(c => c.Object.Id, StringComparer.Ordinal).Take(2))
        {
            if (result.Points.Count >= Math.Max(max, result.Points.Count(p => p.Preselected) + 2)) break;
            var noun = PlaceInterest.Noun(PlaceInterest.KindOf(t), prefs.Language == "en");
            result.Points.Add(new SuggestedPoint
            {
                Object = t.Object.Plain(), Preselected = false, InterestLevel = 1, VisitMinutes = Visit(t, false),
                Reason = char.ToUpperInvariant(noun[0]) + noun[1..] + (prefs.Language == "en" ? " on the way." : " по пути."),
            });
        }
        // рядом мало: заполнено меньше 60 % бюджета, или одно место и бюджет не добран, или больше половины времени уходит на дорогу
        // (отмеченные вручную места в счёт не идут)
        var totals = RouteMetrics.Compute(route);
        int total = route.EstimatedTotalMinutes ?? 0;
        result.SparseHere = must.Count == 0 && prefs.TimeBudgetMinutes is { } b2
            && (total < 0.6 * b2 || (route.Points.Count < 2 && total < 0.8 * b2) || (totals is not null && totals.TravelMinutes > 0.5 * totals.TotalMinutes));
        return result;
    }

    /// <summary>
    /// «Откуда начать»: до трёх районов, где больше всего ценных мест (значимость × интерес) в ~800 м, без уже виденного.
    /// <paramref name="excludeNearMeters"/> — не предлагать районы ближе этого к старту (когда рядом и так мало).
    /// </summary>
    public async Task<List<StartArea>> StartsAsync(RouteRequest req, CancellationToken ct, int excludeNearMeters = 0)
    {
        InputValidator.Location(req.Origin, "origin", required: true);
        var origin = req.Origin!;
        var prefs = InputValidator.Prefs(req.Preferences);
        var history = InputValidator.History(req.History);
        // весь город с запасом: районы ищем по каталогу, а не по радиусу прогулки
        var pool = await PoolAsync(origin, StartsRadius, prefs, history, new RouteConstraints(), new Route(), ct, keepStartComplex: true);
        var seen = history.ViewedObjects.Select(v => v.ObjectId).Concat(history.PreviousRoutes.SelectMany(r => r.PointIds ?? [])).ToHashSet();
        return RouteStarts.Find(pool.Items.Where(c => !seen.Contains(c.Object.Id)), prefs.Interests, origin, 3, excludeNearMeters);
    }

    const int StartsRadius = 15000;

    /// <summary>Сколько секунд освободится, если убрать остановку stop из order: объезд по матрице плюс осмотр.</summary>
    static double SavedSeconds(PlanInput input, List<int> order, int stop)
    {
        var m = input.Matrix.Seconds;
        int k = order.IndexOf(stop);
        int prev = k == 0 ? 0 : order[k - 1] + 1, cur = stop + 1;
        int? next = k + 1 < order.Count ? order[k + 1] + 1 : input.Loop ? 0 : null;
        double detour = next is { } n ? m[prev, cur] + m[cur, n] - m[prev, n] : m[prev, cur];
        return Math.Max(0, detour) + input.Stops[stop].VisitSeconds;
    }

    static int Objects(PlanResult plan, PlanInput input) => plan.Order.Sum(i => input.Stops[i].Members.Count);

    async Task<Pool> PoolAsync(GeoPoint origin, int radius, Preferences prefs, History history, RouteConstraints constraints, Route route, CancellationToken ct, bool keepStartComplex = false)
    {
        var candidates = (await catalog.NearbyAsync(origin, radius, 300, ct)).ToList();
        // выбор пользователя: только отмеченные точки (остальные найдутся по ID ниже)
        if (constraints.OnlyMustVisit && constraints.MustVisitObjectIds is { Count: > 0 } picked)
            candidates = candidates.Where(c => picked.Contains(c.Object.Id)).ToList();
        // Сначала каталог (он загружает контуры комплексов), потом «где старт» — тогда есть запасной ответ по контурам.
        // Обязательные точки берём по ID, даже если они дальше радиуса.
        foreach (var id in constraints.MustVisitObjectIds ?? [])
        {
            if (candidates.Any(c => c.Object.Id == id)) continue;
            CatalogItem? found = null;
            try { found = await catalog.FindAsync(id, ct); }
            catch (ProviderException ex) { RequestDiagnostics.Note("Обязательная точка не загружена: " + ex.Message); }
            if (found?.Object.Location is not null) candidates.Add(found);
            else route.Warnings.Add(T(route, $"Обязательная точка {id} не найдена в каталоге — маршрут построен без неё.", $"Place {id} was not found in the catalogue — the route is built without it."));
        }
        var must = (constraints.MustVisitObjectIds ?? []).ToHashSet();
        // Территория, внутри которой стоит пользователь (кремль, монастырь), — место старта, не остановка.
        IReadOnlySet<string> inside;
        try { inside = await catalog.ContainingAsync(origin, ct); }
        catch (ProviderException ex) { inside = new HashSet<string>(); RequestDiagnostics.Note("Не удалось определить, внутри какого комплекса старт: " + ex.Message); }
        var viewed = history.ViewedObjects.Select(v => v.ObjectId).ToHashSet();
        var previous = history.PreviousRoutes.SelectMany(r => r.PointIds ?? []).ToHashSet();
        // Фильтрация кодом ДО модели: RouteRanker получает только оставшиеся ID.
        var pool = new List<CatalogItem>();
        var held = new List<CatalogItem>(); // подходят, но исключены историей (на случай AllowRepeats)
        int atStart = 0, startHeld = 0, byViewed = 0, byPrevious = 0, beyond = 0, notStepFree = 0, unknownAccess = 0;
        // Старт внутри комплекса (у Софии — в Кремле, у ворот Юрьева монастыря): вся его территория — место старта, не остановка.
        var startComplexes = candidates.Where(c => c.Complex is not null && c.Object.Location is not null && !must.Contains(c.Object.Id)
                && (inside.Contains(c.Object.Id) || c.Object.Id == constraints.StartObjectId || Geo.DistanceMeters(origin, c.Object.Location) < StartRadiusMeters))
            .Select(c => c.Complex!).ToHashSet();
        foreach (var c in candidates.DistinctBy(c => c.Object.Id))
        {
            var o = c.Object;
            if (o.Location is null || constraints.ExcludeObjectIds!.Contains(o.Id)) continue;
            if (must.Contains(o.Id)) { pool.Add(c); continue; } // выбор пользователя важнее фильтров
            if (prefs.StepFree && c.StepFree == false) { notStepFree++; continue; }
            if (o.Id == constraints.StartObjectId || inside.Contains(o.Id) || Geo.DistanceMeters(origin, o.Location) < StartRadiusMeters) { atStart++; continue; }
            if (!keepStartComplex && c.Complex is not null && startComplexes.Contains(c.Complex)) { atStart++; startHeld++; continue; }
            if (Geo.DistanceMeters(origin, o.Location) > radius) { beyond++; continue; }
            // одно имя рядом — один объект; у набережной и моста (много отрезков) — в пределах 1,5 км
            var near = o.Categories.Contains(ObjectCategory.Viewpoint) || o.Categories.Contains(ObjectCategory.PublicSpace) ? 1500 : 60;
            if (pool.Any(p => TextNorm.Normalize(p.Object.Name) == TextNorm.Normalize(o.Name) && Geo.DistanceMeters(p.Object.Location!, o.Location) < near)) continue;
            if (prefs.ObjectCategories.Count > 0 && !o.Categories.Intersect(prefs.ObjectCategories).Any()) continue;
            bool isViewed = prefs.AvoidViewed && viewed.Contains(o.Id), isPrevious = prefs.AvoidPreviousRoutePoints && previous.Contains(o.Id);
            if (isViewed || isPrevious)
            {
                if (isViewed) byViewed++; else byPrevious++;
                held.Add(c);
                continue;
            }
            if (prefs.StepFree && c.StepFree is null) unknownAccess++;
            pool.Add(c);
        }
        if (prefs.StepFree)
            route.Warnings.Add(notStepFree > 0 || unknownAccess > 0
                ? $"Без лестниц: исключено мест с отметкой «нет доступа» — {notStepFree}; у {unknownAccess} мест в маршруте и рядом данных о доступности нет — проверьте на месте."
                : "Без лестниц: учтены отметки доступности OpenStreetMap.");
        if (constraints.AllowRepeats && pool.Count < prefs.RoutePointCount)
        {
            pool.AddRange(held.Take(prefs.RoutePointCount - pool.Count));
            if (held.Count > 0) route.Warnings.Add("По разрешению allowRepeats добавлены ранее просмотренные или пройденные точки.");
        }
        if (prefs.Popularity != Popularity.Any && !catalog.HasPopularity)
            route.Warnings.Add("У геопровайдера нет данных о популярности — настройка popularity не учтена.");

        var excluded = new List<string>();
        if (atStart > 0) excluded.Add($"в точке старта — {atStart}");
        if (byViewed > 0) excluded.Add($"уже просмотрены — {byViewed}");
        if (byPrevious > 0) excluded.Add($"были в прошлых маршрутах — {byPrevious}");
        if (notStepFree > 0) excluded.Add($"недоступны без лестниц — {notStepFree}");
        if (beyond > 0) excluded.Add($"дальше радиуса — {beyond}");
        return new Pool(pool, excluded, startHeld);
    }

    /// <summary>
    /// Ценность места кодом: значимость × совпадение с интересами посетителя (<see cref="PlaceValue"/>), популярность.
    /// Без расстояния — его учитывает планировщик. Место не по интересу стоит в пять раз меньше: ★3 по интересу не проигрывает ★1 без него.
    /// </summary>
    static double Interest(CatalogItem c, Preferences prefs, double boost)
    {
        double interest = prefs.ObjectCategories.Count == 0 ? 1 : c.Object.Categories.Intersect(prefs.ObjectCategories).Count();
        double s = interest * PlaceValue.Value(c, prefs.Interests) * (1 + boost);
        // старый API без чипов интересов: «что интереснее» — мягкий бонус по категориям
        if (prefs.Interests.Count == 0 && prefs.PreferredCategories.Count > 0 && c.Object.Categories.Intersect(prefs.PreferredCategories).Any()) s *= 1.4;
        if (c.Popularity is { } pop)
            s *= prefs.Popularity switch { Popularity.Popular => 0.5 + pop, Popularity.HiddenGems => 1.5 - pop, _ => 1 };
        return Math.Round(s, 4);
    }

    /// <summary>
    /// RouteRanker: модель видит только отфильтрованные ID и даёт порядок интереса + пояснения. Это лишь повышает
    /// интерес (до +50%); отбор под бюджет и порядок обхода считает код.
    /// </summary>
    async Task<(Dictionary<string, double> Boost, Dictionary<string, string> Reasons)> RankAsync(List<CatalogItem> pool, Preferences prefs, CancellationToken ct)
    {
        var boost = new Dictionary<string, double>();
        var reasons = new Dictionary<string, string>();
        var scored = pool.Select(c => (c, score: Interest(c, prefs, 0))).OrderByDescending(x => x.score).ThenBy(x => x.c.Object.Id, StringComparer.Ordinal).Take(30).ToList();
        if (scored.Count < 2) return (boost, reasons);
        var payload = new JsonObject
        {
            ["preferences"] = new JsonObject
            {
                ["objectCategories"] = new JsonArray(prefs.ObjectCategories.Select(c => (JsonNode)Camel(c)).ToArray()),
                ["popularity"] = Camel(prefs.Popularity),
                ["topicWeights"] = System.Text.Json.JsonSerializer.SerializeToNode(prefs.TopicWeights, GuideJson.Options),
            },
            ["candidates"] = new JsonArray(scored.Select(x => (JsonNode)new JsonObject
            {
                ["id"] = x.c.Object.Id, ["name"] = x.c.Object.Name,
                ["categories"] = new JsonArray(x.c.Object.Categories.Select(c => (JsonNode)Camel(c)).ToArray()),
                ["matchedCategories"] = new JsonArray(x.c.Object.Categories.Intersect(prefs.ObjectCategories).Select(c => (JsonNode)Camel(c)).ToArray()),
                ["popularity"] = catalog.HasPopularity ? x.c.Popularity : null,
                ["codeScore"] = Math.Round(x.score, 3),
            }).ToArray()),
        };
        try
        {
            var r = await llm.RunAsync(Prompts.Task(LlmRole.RouteRanker, "submit_ranking", RoleSchemas.RouteRanker(), payload), ct);
            var allowed = scored.Select(x => x.c.Object.Id).ToHashSet();
            var ranked = new List<string>();
            int unknown = 0;
            foreach (var item in r["ranked"]!.AsArray())
            {
                var id = item!["id"]!.GetValue<string>();
                if (!allowed.Contains(id)) { unknown++; continue; }
                if (ranked.Contains(id)) continue;
                ranked.Add(id);
                reasons[id] = item["reason"]!.GetValue<string>().Trim();
            }
            for (int i = 0; i < ranked.Count; i++) boost[ranked[i]] = 0.5 * (1 - (double)i / ranked.Count);
            if (unknown > 0) RequestDiagnostics.Note($"Модель вернула ID вне списка кандидатов ({unknown}) — отброшены.");
        }
        catch (ProviderException ex) { RequestDiagnostics.Note("Ранжирование моделью недоступно, интерес оценён кодом: " + ex.Message); }
        return (boost, reasons);
    }

    /// <summary>
    /// Комплексы: объекты внутри одной территории (кремль, монастырь, музей под открытым небом — контур из каталога)
    /// — одна остановка с подпунктами. Подпункты — самые интересные, не больше четырёх. Остальные объекты — отдельные остановки.
    /// </summary>
    static List<PlanStop> Stops(GeoPoint origin, List<CatalogItem> pool, Preferences prefs, Dictionary<string, double> boost, Transport transport,
        int maxMembers = MaxMembersPerStop, IReadOnlySet<string>? required = null, int? budgetMinutes = null, GeoPoint? cityCenter = null)
    {
        required ??= new HashSet<string>();
        // мелочь (скульптура, шуточный памятник, «просто место») в маршрут не берём и не предвыбираем: она не повод идти;
        // рядом с выбранным она попадает в предложение отдельным добором «по пути»
        pool = pool.Where(c => required.Contains(c.Object.Id) || !PlaceValue.IsTrifle(c)).ToList();
        maxMembers = Math.Clamp(maxMembers, 1, MaxMembersPerStop);
        var score = pool.ToDictionary(c => c.Object.Id, c => Interest(c, prefs, boost.GetValueOrDefault(c.Object.Id)));
        var ordered = pool.OrderByDescending(c => score[c.Object.Id]).ThenBy(c => c.Object.Id, StringComparer.Ordinal).ToList();
        var stops = new List<PlanStop>();
        // Комплекс — одна остановка из коротких осмотров (собор, звонница); долгий осмотр (музей, крепость, 30+ мин) — своя
        // остановка рядом: время осмотра объекта одно и то же в любом сценарии, а планировщик сам решает, брать ли его.
        bool Long(CatalogItem c) => PlaceValue.VisitMinutes(c, prefs.WithKids) >= 30;
        var groups = ordered.Where(c => c.Complex is not null && !Long(c)).GroupBy(c => c.Complex!).Select(g => g.ToList())
            .Concat(ordered.Where(c => c.Complex is null || Long(c)).Select(c => new List<CatalogItem> { c }));
        // На машине одна остановка — одна парковка: соседние объекты (до ClusterMeters от главного) — её подпункты, пешком.
        // Иначе центр города съедает весь бюджет десятком «остановок» по минуте езды, а загородные места не влезают.
        if (transport == Transport.Car)
        {
            var clusters = new List<List<CatalogItem>>();
            foreach (var group in groups.OrderByDescending(g => g.Any(c => required.Contains(c.Object.Id))).ThenByDescending(g => score[g[0].Object.Id]))
            {
                var at = group[0].Object.Location!;
                var home = clusters.FirstOrDefault(cl => Geo.DistanceMeters(cl[0].Object.Location!, at) <= CarClusterMeters);
                if (home is null) clusters.Add([.. group]);
                else home.AddRange(group);
            }
            groups = clusters;
        }
        foreach (var group in groups)
        {
            var members = group.OrderByDescending(c => required.Contains(c.Object.Id)).ThenByDescending(c => score[c.Object.Id]).Take(maxMembers).ToList();
            // Подпункт того же комплекса добавляет ценности больше, чем соседний объект у той же парковки.
            double value = score[members[0].Object.Id] + members.Skip(1)
                .Sum(m => (m.Complex is not null && m.Complex == members[0].Complex ? 0.3 : 0.1) * score[m.Object.Id]);
            // «Стоимость подхода» (§2): на машине и велосипеде ценность места падает с удалением от старта; масштаб — от бюджета
            // (2 ч на машине — ≈ 6 км, полдня — ≈ 12 км). Иначе из любой точки маршрут уезжает в центр.
            if (transport != Transport.Walk && budgetMinutes is { } bm)
                value *= Math.Exp(-Geo.DistanceMeters(origin, members[0].Object.Location!) / (bm / 60.0 * (transport == Transport.Car ? 3000 : 1500)));
            var visit = StopVisit(members, prefs, transport, budgetMinutes);
            stops.Add(new PlanStop
            {
                Members = members,
                Complex = members[0].Complex,
                Score = value,
                VisitSeconds = visit.Values.Sum() * 60,
                VisitById = visit,
                Filler = prefs.Interests.Count > 0 && members.All(m => PlaceValue.Match(m, prefs.Interests) <= PlaceValue.NoMatch),
                Required = members.Any(m => required.Contains(m.Object.Id)),
            });
        }
        // На машине центр города — не больше CarCoreStops стоянок (там гуляют пешком внутри остановки), остальной бюджет —
        // загородным местам (§2, сценарии D, G: Перынь, Нередица, Липна, Хутынь), без зигзагов по городу.
        // Отдельная стоянка ради рядового памятника (без охраны и Википедии: «Танк Т-34», бюст) того не стоит — он остаётся
        // только подпунктом рядом с чем-то значимым (сценарий G).
        if (transport == Transport.Car)
            stops.RemoveAll(s => !s.Required && s.Members.All(m => (m.Significance ?? 0.5) < 0.4));
        if (transport == Transport.Car && cityCenter is not null)
        {
            var core = stops.Where(s => !s.Required && Geo.DistanceMeters(cityCenter, s.Location) < CarCoreMeters)
                .OrderByDescending(s => s.Score).Skip(CarCoreStops).ToHashSet();
            stops.RemoveAll(core.Contains);
        }
        // На матрицу — самые ценные с учётом удалённости (публичный OSRM ограничивает размер table).
        double scale = RadiusFor(transport, budgetMinutes) / 2.0;
        return stops.OrderByDescending(s => s.Required).ThenByDescending(s => s.Score * Math.Exp(-Geo.DistanceMeters(origin, s.Location) / scale))
            .Take(Math.Max(MaxStopsForMatrix, stops.Count(s => s.Required))).ToList();   // выбранные вручную не отбрасываем
    }

    /// <summary>
    /// Осмотр остановки по виду мест (<see cref="PlaceValue.VisitMinutes"/>): главный объект полностью, подпункты — 60 %.
    /// Короткая прогулка — осмотр короче (не больше половины бюджета на остановку, у 30 мин — снаружи); на машине — не меньше
    /// 10 мин (парковка).
    /// </summary>
    static Dictionary<string, int> StopVisit(List<CatalogItem> members, Preferences prefs, Transport transport, int? budgetMinutes)
    {
        // пешком осмотр объекта — по его виду, одинаково для главного и подпункта (долгие осмотры — отдельные остановки);
        // на машине подпункты — соседи у той же парковки: заход пешком, 60 % осмотра, не больше 10 мин
        var minutes = new Dictionary<string, int>();
        for (int i = 0; i < members.Count; i++)
        {
            int v = PlaceValue.VisitMinutes(members[i], prefs.WithKids);
            minutes[members[i].Object.Id] = transport == Transport.Car && i > 0 ? Math.Clamp((int)(0.6 * v), 3, 10) : v;
        }
        var first = members[0].Object.Id;
        int total = minutes.Values.Sum();
        int cap = budgetMinutes is { } b ? Math.Max(5, b <= 45 ? b / 4 : b * 3 / 4) : int.MaxValue;   // у короткой прогулки осмотр снаружи, иначе ≤ ¾ бюджета
        if (total > cap)
        {
            foreach (var id in minutes.Keys.ToList()) minutes[id] = Math.Max(1, minutes[id] * cap / total);
            int rest = cap - minutes.Values.Sum();
            if (rest > 0) minutes[first] += rest;
        }
        if (transport == Transport.Car && minutes.Values.Sum() < 10) minutes[first] += 10 - minutes.Values.Sum();
        return minutes;
    }

    static int StopVisitSeconds(List<CatalogItem> members, Preferences prefs, Transport transport, int? budgetMinutes) =>
        StopVisit(members, prefs, transport, budgetMinutes).Values.Sum() * 60;

    async Task<(PlanResult Plan, PlanInput Input)> PlanAsync(GeoPoint origin, List<PlanStop> stops, Preferences prefs, Transport transport, GeoPoint? finish, CancellationToken ct, bool allowLoop = true)
    {
        var points = new List<GeoPoint> { origin };
        points.AddRange(stops.Select(s => s.Location));
        if (finish is not null) points.Add(finish);
        TravelMatrix? matrix = null;
        if (routing is not null && stops.Count > 0)
        {
            // матрица нужна планировщику для выбора; медленную публичную /table не ждём — ноги и итог потом всё равно по /route
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromSeconds(Math.Max(0.5, options.Routing.TableTimeoutSeconds)));
            try { matrix = await routing.TableAsync(points, transport, limit.Token); }
            catch (ProviderException ex) { RequestDiagnostics.Note("Матрица времени геосервиса недоступна: " + ex.Message); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { RequestDiagnostics.Note("Матрица времени геосервиса не успела — выбор по прямой × 1,3, ноги по маршруту."); }
        }
        matrix ??= Approximate(points, transport);

        var center = new GeoPoint(options.Routing.CenterLatitude, options.Routing.CenterLongitude);
        int? budget = prefs.TimeBudgetMinutes;
        // Кольцо — только для коротких прогулок (§2, сценарий B: 30 мин). Час и больше — путь без возврата (сценарий A).
        bool loop = allowLoop && finish is null && budget is not null && transport == Transport.Walk && budget <= 45;
        var input = new PlanInput
        {
            Origin = origin,
            Stops = stops,
            Matrix = matrix,
            Transport = transport,
            BudgetSeconds = budget * 60,
            TargetObjects = budget is null ? prefs.RoutePointCount : null,
            MaxTravelSeconds = prefs.MaxWalkingMinutes * 60,
            Loop = loop,
            // Путь A→B ведём «в сторону центра», если старт не в центре.
            FinishTowards = !loop && budget is not null && Geo.DistanceMeters(origin, center) > 1500 ? center : null,
            Finish = finish,
            MaxLegSeconds = prefs.WithKids ? 15 * 60 : RoutePlanner.MaxWalkLegSeconds,
        };
        return (RoutePlanner.Plan(input), input);
    }

    static TravelMatrix Approximate(IReadOnlyList<GeoPoint> points, Transport transport)
    {
        int n = points.Count;
        var sec = new double[n, n];
        var met = new double[n, n];
        for (int i = 0; i < n; i++)
            for (int j = 0; j < n; j++)
            {
                met[i, j] = Geo.DistanceMeters(points[i], points[j]) * Geo.DetourFactor;
                sec[i, j] = met[i, j] / RoutePlanner.Speed(transport);
            }
        return new TravelMatrix(sec, met, FromRoutingService: false);
    }

    async Task SparseAsync(Route route, GeoPoint origin, Preferences prefs, History history, RouteConstraints constraints, PlanResult plan, PlanInput input, CancellationToken ct)
    {
        if (LongVisit(route, prefs, plan, input) is { } longVisit) { route.Message = longVisit; return; }
        var near = plan.Order.Select(i => input.Stops[i].Name).ToList();
        var budgetText = Minutes(prefs.TimeBudgetMinutes!.Value);
        var en = route.Language == "en";
        if (en) budgetText = MinutesEn(prefs.TimeBudgetMinutes!.Value);
        var head = en
            ? near.Count == 0 ? $"{Label(input.Transport, true)} within {budgetText} there are no suitable places nearby." : $"{Label(input.Transport, true)} within {budgetText} there is only {near[0]} nearby."
            : near.Count == 0 ? $"{Label(input.Transport)} за {budgetText} рядом нет подходящих мест." : $"{Label(input.Transport)} за {budgetText} рядом только {near[0]}.";

        if (await CarAlternativeAsync(route, origin, prefs, history, constraints, ct) is { } names)
            route.Message = head + CarHint(route, names.Count);
        else route.Message = head + T(route, " Других мест в разумной доступности тоже нет.", " There are no other places within reasonable reach either.");
        var center = new GeoPoint(options.Routing.CenterLatitude, options.Routing.CenterLongitude);
        if (input.Transport == Transport.Walk && Geo.DistanceMeters(origin, center) > 3000)
        {
            var km = Geo.DistanceMeters(origin, center) * Geo.DetourFactor / 1000;
            route.Message += T(route, $" До центра около {km:F1} км — пешком примерно {km * 1000 / Geo.WalkingSpeed / 60:F0} мин.",
                $" The centre is about {km.ToString("F1", System.Globalization.CultureInfo.InvariantCulture)} km away — roughly {km * 1000 / Geo.WalkingSpeed / 60:F0} min on foot.");
        }
    }

    /// <summary>
    /// Влезло одно место не потому, что рядом пусто, а потому, что осмотр долгий (музей): «За 1 час пешком успеете 1 музей
    /// (Музей, 40 мин); для двух — от 1,5 ч». Время на два — по второй по ценности остановке рядом. Иначе null.
    /// </summary>
    static string? LongVisit(Route route, Preferences prefs, PlanResult plan, PlanInput input)
    {
        if (plan.Order.Count != 1) return null;
        var first = input.Stops[plan.Order[0]];
        var second = Enumerable.Range(0, input.Stops.Count).Where(i => i != plan.Order[0] && !input.Stops[i].Filler)
            .OrderByDescending(i => input.Stops[i].Score).Cast<int?>().FirstOrDefault();
        if (second is not { } s) return null;
        var need = plan.TravelSeconds + plan.VisitSeconds + input.Matrix.Seconds[plan.Order[0] + 1, s + 1] + input.Stops[s].VisitSeconds;
        if (need > 3 * prefs.TimeBudgetMinutes!.Value * 60) return null;   // второе место далеко — это и правда редкий район
        var hours = Math.Ceiling(need / 1800.0) / 2;
        var en = route.Language == "en";
        var museum = first.Members.Any(m => PlaceInterest.KindOf(m) == "museum");
        var visit = (int)Math.Round(first.VisitSeconds / 60.0);
        var h = hours.ToString(hours % 1 == 0 ? "0" : "0.0", en ? System.Globalization.CultureInfo.InvariantCulture : System.Globalization.CultureInfo.GetCultureInfo("ru-RU"));
        return en
            ? $"In {MinutesEn(prefs.TimeBudgetMinutes.Value)} {Label(input.Transport, true).ToLowerInvariant()} you can see 1 {(museum ? "museum" : "place")} ({visit} min); for two, allow {h} h or more."
            : $"За {Minutes(prefs.TimeBudgetMinutes.Value)} {Label(input.Transport).ToLowerInvariant()} успеете 1 {(museum ? "музей" : "место")} ({visit} мин); для двух — от {h} ч.";
    }

    static string PlacesRu(int n) => n % 100 is >= 11 and <= 14 ? "мест" : (n % 10) switch { 1 => "место", 2 or 3 or 4 => "места", _ => "мест" };

    /// <summary>Подсказка про машину одной короткой фразой — без перечня названий (они в предложении по кнопке).</summary>
    static string CarHint(Route route, int n) => T(route, $" На машине за то же время — {n} {PlacesRu(n)}.", $" By car in the same time: {n} {(n == 1 ? "place" : "places")}.");

    GeoPoint CityCenter => new(options.Routing.CenterLatitude, options.Routing.CenterLongitude);

    /// <summary>Вариант на машине за то же время (§2 п. 5): названия остановок или null, если меньше двух.</summary>
    async Task<List<string>?> CarAlternativeAsync(Route route, GeoPoint origin, Preferences prefs, History history, RouteConstraints constraints, CancellationToken ct)
    {
        var carPrefs = prefs.Clone();
        carPrefs.Transport = Transport.Car;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(options.Routing.AlternativeTimeoutSeconds));
        PlanResult carPlan; PlanInput carInput;
        try
        {
            var carPool = await PoolAsync(origin, RadiusFor(Transport.Car), carPrefs, history, constraints, new Route(), limit.Token);
            var carStops = Stops(origin, carPool.Items, carPrefs, [], Transport.Car, budgetMinutes: carPrefs.TimeBudgetMinutes, cityCenter: CityCenter);
            (carPlan, carInput) = await PlanAsync(origin, carStops, carPrefs, Transport.Car, constraints.Finish, limit.Token);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is OperationCanceledException or ProviderException)
        {
            // Альтернатива — дополнение: без неё маршрут всё равно отдаём, а не 504.
            RequestDiagnostics.Note("Вариант на машине не посчитан вовремя: " + ex.Message);
            return null;
        }
        if (carPlan.Order.Count < 2) return null;
        var names = carPlan.Order.Select(i => carInput.Stops[i].Name).ToList();
        route.Alternative = new RouteAlternative
        {
            Transport = Transport.Car,
            PointNames = names,
            EstimatedMinutes = (int)Math.Round((carPlan.TravelSeconds + carPlan.VisitSeconds) / 60),
        };
        return names;
    }

    /// <summary>Переходы между точками (§3, приём 6) — кодом: время, сторона света, тот же комплекс. Без новых сведений об объектах.</summary>
    static void Transitions(Route route, Transport transport)
    {
        string how = transport switch { Transport.Car => "на машине", Transport.Bike => "на велосипеде", _ => "пешком" };
        var prev = route.Origin;
        for (int i = 0; i < route.Points.Count; i++)
        {
            var p = route.Points[i];
            var to = p.Object.Location!;
            int min = (int)Math.Max(1, Math.Round((p.DurationFromPreviousSeconds ?? 0) / 60));
            bool sameStop = i > 0 && route.Points[i - 1].Stop == p.Stop;
            p.Transition = sameStop
                ? $"Рядом, в той же остановке: «{p.Object.Name}»."
                : $"{(i == 0 ? "От старта" : "Дальше")} {min} мин {how} на {Direction(RoutePlanner.Bearing(prev, to))} — к «{p.Object.Name}».";
            prev = to;
        }
    }

    static string Direction(double bearing) =>
        new[] { "север", "северо-восток", "восток", "юго-восток", "юг", "юго-запад", "запад", "северо-запад" }[(int)Math.Round(bearing / 45) % 8];

    static string Minutes(int m) => m switch { 30 => "30 минут", 60 => "1 час", 120 => "2 часа", 240 => "полдня", _ => $"{m} мин" };
    static string MinutesEn(int m) => m switch { 60 => "1 hour", 120 => "2 hours", 240 => "half a day", _ => $"{m} min" };

    static void Materialize(Route route, List<int> stopOrder, PlanInput input, Dictionary<string, string> reasons, Preferences prefs, HashSet<CatalogItem> main)
    {
        route.IsLoop = input.Loop;
        var cur = input.Origin;
        int order = 0;
        for (int s = 0; s < stopOrder.Count; s++)
        {
            var stop = input.Stops[stopOrder[s]];
            // Внутри комплекса — ближайший к текущей точке подпункт первым.
            var members = new List<CatalogItem>();
            var left = stop.Members.ToList();
            while (left.Count > 0)
            {
                var next = left.OrderBy(m => Geo.DistanceMeters(cur, m.Object.Location!)).First();
                members.Add(next); left.Remove(next); cur = next.Object.Location!;
            }
            int Visit(CatalogItem m) => stop.VisitById?.GetValueOrDefault(m.Object.Id) ?? Math.Max(1, stop.VisitSeconds / 60 / members.Count);
            route.Stops.Add(new RouteStop
            {
                Order = s + 1,
                Name = stop.Complex is not null || members.Count == 1 ? stop.Name : $"{stop.Name} и ещё {members.Count - 1}",
                PointIds = members.Select(m => m.Object.Id).ToList(),
                VisitMinutes = members.Sum(Visit),
            });
            foreach (var m in members)
                route.Points.Add(new RoutePoint
                {
                    Order = ++order,
                    Stop = s + 1,
                    VisitMinutes = Visit(m),
                    Object = m.Object.Plain(),
                    Reason = reasons.TryGetValue(m.Object.Id, out var r) ? r : DefaultReason(m, prefs, main.Contains(m)),
                    Interest = Interest(m, prefs, 0),
                    // ★★★/★★/★ — по значимости места и совпадению с интересом, а не по месту в списке
                    InterestLevel = LevelOf(m, prefs, main),
                });
        }
        route.TotalVisitSeconds = route.Points.Sum(p => p.VisitMinutes) * 60;
    }

    static string Camel<T>(T v) where T : struct, Enum => System.Text.Json.JsonNamingPolicy.CamelCase.ConvertName(v.ToString());

    /// <summary>
    /// Главные места выдачи: с интересами — верхние ~10 % (не меньше двух) по ценности среди мест, сильно отвечающих
    /// интересу; они ★★★, даже если абсолютная значимость ниже порога (музеи без охранного статуса). Без интересов — по значимости.
    /// </summary>
    static HashSet<CatalogItem> Leaders(IReadOnlyCollection<CatalogItem> pool, Preferences prefs)
    {
        if (prefs.Interests.Count == 0) return PlaceInterest.Main(pool);
        var strong = pool.Where(c => PlaceValue.Match(c, prefs.Interests) >= 0.8 && !PlaceValue.MinorView(c)).ToList();
        return strong.OrderByDescending(c => PlaceValue.Value(c, prefs.Interests)).ThenBy(c => c.Object.Id, StringComparer.Ordinal)
            .Take(Math.Max(2, (int)Math.Ceiling(strong.Count * 0.1))).ToHashSet();
    }

    static int LevelOf(CatalogItem c, Preferences prefs, HashSet<CatalogItem> leaders)
    {
        if (PlaceValue.IsTrifle(c)) return 1;   // мелочь — не выше ★
        var level = Math.Max(PlaceValue.Level(c, prefs.Interests), prefs.Interests.Count > 0 && leaders.Contains(c) ? 3 : 0);
        // безымянная или служебная видовая точка (без Wikidata) — не «главное место»
        return PlaceValue.MinorView(c) ? Math.Min(level, 2) : level;
    }

    /// <summary>Причина без модели — единый механизм с картой «Куда дальше» (<see cref="PlaceInterest"/>).</summary>
    static string DefaultReason(CatalogItem c, Preferences prefs, bool main)
    {
        // «одно из главных мест» — только у ★★★ (по интересам); иначе хвост повторялся бы почти на каждой точке
        if (prefs.Interests.Count > 0) main = main || PlaceValue.Level(c, prefs.Interests) == 3;
        var t = PlaceInterest.Reason(c, prefs.Interests, main, prefs.Language);
        return char.ToUpperInvariant(t[0]) + t[1..] + ".";
    }

    /// <summary>Открытый путь от старта по прямой (оставлен для совместимости и тестов).</summary>
    public static List<CatalogItem> OrderTour(GeoPoint origin, List<CatalogItem> points)
    {
        var stops = points.Select(p => new PlanStop { Members = [p], Score = 1, VisitSeconds = 0 }).ToList();
        var pts = new List<GeoPoint> { origin };
        pts.AddRange(stops.Select(s => s.Location));
        var input = new PlanInput { Origin = origin, Stops = stops, Matrix = Approximate(pts, Transport.Walk), Transport = Transport.Walk, Loop = false };
        return RoutePlanner.Improve(input, Enumerable.Range(0, stops.Count).ToList()).Select(i => points[i]).ToList();
    }

    /// <summary>Подпункты стоянки (не первые в ней) — пешком: оценка по прямой с поправкой на улицы.</summary>
    static void WalkInsideStops(Route route, List<int> heads)
    {
        var isHead = heads.ToHashSet();
        for (int i = 1; i < route.Points.Count; i++)
        {
            if (isHead.Contains(i)) continue;
            var d = Math.Round(Geo.DistanceMeters(route.Points[i - 1].Object.Location!, route.Points[i].Object.Location!) * Geo.DetourFactor);
            route.Points[i].DistanceFromPreviousMeters = d;
            route.Points[i].DurationFromPreviousSeconds = Math.Round(d / Geo.WalkingSpeed);
        }
    }

    private async Task AttachGeometryAsync(Route route, PlanInput input, Transport transport, CancellationToken ct)
    {
        if (route.Points.Count == 0) { route.RoutingStatus = RoutingStatus.Unavailable; return; }
        // На машине и велосипеде едем только между стоянками; между подпунктами одной стоянки идут пешком
        // (иначе геосервис везёт «к Амбару» в Витославлицах 7 км в объезд).
        var heads = Enumerable.Range(0, route.Points.Count)
            .Where(i => transport == Transport.Walk || i == 0 || route.Points[i].Stop != route.Points[i - 1].Stop).ToList();
        var pts = new List<GeoPoint> { route.Origin };
        pts.AddRange(heads.Select(i => route.Points[i].Object.Location!));
        var end = input.Finish ?? (route.IsLoop ? route.Origin : null);
        if (end is not null) pts.Add(end);

        WalkingRoute? walk = null;
        if (routing is null) RequestDiagnostics.Note("Геосервис маршрутов не настроен.");
        else
        {
            try { walk = await routing.RouteAsync(pts, transport, ct); }
            catch (ProviderException ex) { RequestDiagnostics.Note("Геосервис маршрутов недоступен: " + ex.Message); }
            if (walk is null) RequestDiagnostics.Note("Геосервис не построил маршрут.");
        }

        double returnSeconds = 0, returnMeters = 0;
        if (walk is not null && walk.Legs.Count == pts.Count - 1)
        {
            route.RoutingStatus = RoutingStatus.Verified;
            route.Geometry = walk.Geometry;
            for (int k = 0; k < heads.Count; k++)
            {
                route.Points[heads[k]].DistanceFromPreviousMeters = Math.Round(walk.Legs[k].DistanceMeters);
                route.Points[heads[k]].DurationFromPreviousSeconds = Math.Round(walk.Legs[k].DurationSeconds);
            }
            WalkInsideStops(route, heads);
            if (end is not null) (returnMeters, returnSeconds) = (walk.Legs[^1].DistanceMeters, walk.Legs[^1].DurationSeconds);
            if (walk.IsDemo) RequestDiagnostics.Note("DEMO: геометрия построена mock-геосервисом.");
        }
        else if (options.Routing.AllowApproximateFallback)
        {
            route.RoutingStatus = RoutingStatus.Approximate;
            route.Geometry = walk?.Geometry;
            for (int k = 0; k < heads.Count; k++)
            {
                var d = Math.Round(Geo.DistanceMeters(pts[k], pts[k + 1]) * Geo.DetourFactor);
                route.Points[heads[k]].DistanceFromPreviousMeters = d;
                route.Points[heads[k]].DurationFromPreviousSeconds = Math.Round(d / RoutePlanner.Speed(transport));
            }
            WalkInsideStops(route, heads);
            if (end is not null)
            {
                returnMeters = Geo.DistanceMeters(pts[^2], end) * Geo.DetourFactor;
                returnSeconds = returnMeters / RoutePlanner.Speed(transport);
            }
            route.Warnings.Add(T(route, "Время в пути примерное: геосервис не ответил, расстояния оценены по прямой.", "Travel times are approximate: the routing service did not respond, distances are estimated in a straight line."));
        }
        else
        {
            route.RoutingStatus = RoutingStatus.Unavailable;
            route.Warnings.Add(T(route, "Построить маршрут по улицам не удалось: показана только подборка мест в рекомендуемом порядке.", "Could not build a street route: only the places in the suggested order are shown."));
            return;
        }

        foreach (var p in route.Points)
            if (transport == Transport.Walk && p.DurationFromPreviousSeconds > input.MaxLegSeconds)
                p.LegHint = $"Пешком около {p.DurationFromPreviousSeconds / 60:F0} мин — удобнее на автобусе или такси.";

        Transitions(route, transport);
        route.ReturnSeconds = returnSeconds; route.ReturnMeters = returnMeters;
        route.TotalDurationSeconds = Math.Round(route.Points.Sum(p => p.DurationFromPreviousSeconds ?? 0) + returnSeconds);
        // итоги — сумма видимых округлённых слагаемых (RouteMetrics): в интерфейсе цифры сходятся
        var totals = RouteMetrics.Compute(route)!;
        route.TotalDistanceMeters = totals.TotalMeters;
        route.EstimatedTotalMinutes = totals.TotalMinutes;
        RequestDiagnostics.Set("legs", new JsonArray(route.Points.Select(p => (JsonNode)new JsonObject
        {
            ["to"] = p.Object.Name, ["stop"] = p.Stop, ["minutes"] = Math.Round((p.DurationFromPreviousSeconds ?? 0) / 60, 1), ["meters"] = p.DistanceFromPreviousMeters,
        }).Concat(end is not null ? [new JsonObject { ["to"] = input.Finish is not null ? "финиш" : "старт", ["minutes"] = Math.Round(returnSeconds / 60, 1), ["meters"] = Math.Round(returnMeters) }] : []).ToArray()));
    }
}
