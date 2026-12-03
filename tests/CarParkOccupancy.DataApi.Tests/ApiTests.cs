using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

public class ApiTests
{
    sealed class FakeStore : IOccupancyStore
    {
        public List<OccupancyRow> Rows = [];
        public List<OfficialHourlyRow> OfficialHourly = [];
        // Mirrors INNER JOIN dbo.CarPark + cp.IsClosed = 0: code present and false → open catalog match.
        public Dictionary<string, bool> CatalogIsClosed = new(StringComparer.Ordinal);
        public Task InsertAsync(IReadOnlyCollection<OccupancyRow> rows) { Rows.AddRange(rows); return Task.CompletedTask; }

        public Task<IReadOnlyList<OccupancyRow>> GetLatestAsync()
        {
            IReadOnlyList<OccupancyRow> latest = Rows
                .Where(r => r.CarparkNo == 0
                    && CatalogIsClosed.TryGetValue(r.CarParkCode, out var closed) && !closed)
                .Select((row, index) => (row, index))
                .GroupBy(x => (x.row.CarParkCode, x.row.CountingCategory))
                .Select(g => g.OrderByDescending(x => x.row.SnapshotTime).ThenByDescending(x => x.index).First().row)
                .OrderBy(r => r.CarParkCode, StringComparer.Ordinal)
                .ThenBy(r => r.CountingCategory, StringComparer.Ordinal)
                .ToList();
            return Task.FromResult(latest);
        }

        public Task<IReadOnlyList<OccupancyRow>> GetHistoryAsync(
            string carParkCode, string countingCategory, int carparkNo, DateTimeOffset from, DateTimeOffset to)
        {
            IReadOnlyList<OccupancyRow> rows = Rows
                .Where(r => r.CarParkCode == carParkCode
                    && r.CountingCategory == countingCategory
                    && r.CarparkNo == carparkNo
                    && r.SnapshotTime >= from
                    && r.SnapshotTime <= to)
                .OrderBy(r => r.SnapshotTime)
                .ToList();
            return Task.FromResult(rows);
        }

        public Task<RecentOccupancy> GetRecentAsync(string carParkCode, string? countingCategory)
        {
            var (recentSince, priorSince, priorUntil) = OccupancyForecast.SampleWindow(DateTimeOffset.UtcNow);
            var rows = Rows
                .Where(r => r.CarParkCode == carParkCode && r.CarparkNo == 0
                    && (r.SnapshotTime >= recentSince || (r.SnapshotTime >= priorSince && r.SnapshotTime <= priorUntil)))
                .ToList();

            var categories = rows.Select(r => r.CountingCategory).Distinct().ToList();
            if (categories.Count == 0)
                return Task.FromResult(new RecentOccupancy([], []));
            if (countingCategory is null && categories.Count > 1)
                return Task.FromResult(new RecentOccupancy(categories, []));

            var category = countingCategory ?? categories[0];
            static OccupancyPoint ToPoint(OccupancyRow r) => new()
            {
                SnapshotTime = r.SnapshotTime,
                CountingCategory = r.CountingCategory,
                CurrentLevel = r.CurrentLevel,
                Capacity = r.Capacity
            };

            var points = rows
                .Where(r => r.CountingCategory == category && r.SnapshotTime >= priorSince && r.SnapshotTime <= priorUntil)
                .OrderByDescending(r => r.SnapshotTime)
                .Take(OccupancyForecast.WindowPoints)
                .Select(ToPoint)
                .Concat(rows
                    .Where(r => r.CountingCategory == category && r.SnapshotTime >= recentSince)
                    .OrderByDescending(r => r.SnapshotTime)
                    .Take(OccupancyForecast.WindowPoints)
                    .Select(ToPoint))
                .OrderBy(p => p.SnapshotTime)
                .ToList();
            if (points.Count == 0 || points[^1].SnapshotTime < recentSince)
                return Task.FromResult(new RecentOccupancy([], []));
            return Task.FromResult(new RecentOccupancy([category], points));
        }

        public Task UpsertOfficialHourlyAsync(IReadOnlyCollection<OfficialHourlyRow> rows)
        {
            foreach (var row in rows)
            {
                var i = OfficialHourly.FindIndex(r =>
                    r.OfficialHourHk == row.OfficialHourHk && r.CarParkCode == row.CarParkCode);
                // Mirrors MERGE COALESCE(@Forecast*, t.Forecast*): null must not wipe a prior forecast.
                if (i >= 0)
                {
                    var prev = OfficialHourly[i];
                    OfficialHourly[i] = row with
                    {
                        ForecastLevel = row.ForecastLevel ?? prev.ForecastLevel,
                        ForecastPercent = row.ForecastPercent ?? prev.ForecastPercent
                    };
                }
                else OfficialHourly.Add(row);
            }
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<OfficialHourlyRow>> GetOfficialHourlyAsync(
            string carParkCode, DateTimeOffset from, DateTimeOffset to)
        {
            IReadOnlyList<OfficialHourlyRow> rows = OfficialHourly
                .Where(r => r.CarParkCode == carParkCode
                    && r.OfficialHourHk >= from
                    && r.OfficialHourHk <= to)
                .OrderBy(r => r.OfficialHourHk)
                .ToList();
            return Task.FromResult(rows);
        }

        public List<VertexTokenLogRow> VertexTokenLogs = [];
        public Exception? VertexTokenLogError;
        public Task InsertVertexTokenLogAsync(VertexTokenLogRow row)
        {
            if (VertexTokenLogError is not null)
                return Task.FromException(VertexTokenLogError);
            VertexTokenLogs.Add(row);
            return Task.CompletedTask;
        }
    }

    sealed class FakeGemini : IGeminiClient
    {
        public string Text = SixHours;
        public Exception? Error;
        // When set, fail this many calls then succeed with Text (ignores permanent Error after).
        public int? TransientFailures;
        public int CallCount;
        public string? LastPrompt;
        public int? PromptTokenCount;
        public int? CandidatesTokenCount;
        public int? TotalTokenCount;

        public Task<GeminiReply> GenerateAsync(string prompt, CancellationToken cancellationToken)
        {
            CallCount++;
            LastPrompt = prompt;
            if (TransientFailures is int left)
            {
                if (left > 0)
                {
                    TransientFailures = left - 1;
                    return Task.FromException<GeminiReply>(
                        Error ?? new GeminiException((int)HttpStatusCode.BadGateway, "transient", "fake-model"));
                }
                return Task.FromResult(new GeminiReply("fake-model", Text, PromptTokenCount, CandidatesTokenCount, TotalTokenCount));
            }
            return Error is null
                ? Task.FromResult(new GeminiReply("fake-model", Text, PromptTokenCount, CandidatesTokenCount, TotalTokenCount))
                : Task.FromException<GeminiReply>(Error);
        }
    }

    sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            send(request, cancellationToken);
    }

    const string SixHours = """
        {"forecasts":[
          {"hourOffset":1,"currentLevel":41},
          {"hourOffset":2,"currentLevel":42},
          {"hourOffset":3,"currentLevel":43},
          {"hourOffset":4,"currentLevel":44},
          {"hourOffset":5,"currentLevel":45},
          {"hourOffset":6,"currentLevel":46}
        ]}
        """;

    const string TestApiKey = "test-api-key";
    const string Row = """{"CarParkCode":"{0}","SnapshotTime":"2026-01-01T10:00:00+08:00","CarparkNo":1,"CarparkDesig":"A","CountingCategoryNo":1,"CountingCategory":"Total","FreeLimit":5,"OccupancyLimit":95,"CurrentLevel":40,"Capacity":100}""";

    static StringContent Json(string body) => new(body, Encoding.UTF8, "application/json");

    static OccupancyRow Point(string code, string category, int level, int capacity = 100, double hoursAgo = 1, int carparkNo = 0) => new()
    {
        CarParkCode = code,
        SnapshotTime = DateTimeOffset.UtcNow.AddHours(-hoursAgo),
        CarparkNo = carparkNo,
        CarparkDesig = "A",
        CountingCategoryNo = 1,
        CountingCategory = category,
        FreeLimit = 5,
        OccupancyLimit = 95,
        CurrentLevel = level,
        Capacity = capacity
    };

    static (HttpClient Client, FakeStore Store, FakeGemini Gemini) Create(bool sendKey = true, string? apiKey = TestApiKey)
    {
        var store = new FakeStore();
        var gemini = new FakeGemini();
        var client = new WebApplicationFactory<Program>()
            .WithWebHostBuilder(b =>
            {
                b.ConfigureAppConfiguration((_, cfg) =>
                {
                    cfg.AddInMemoryCollection(new Dictionary<string, string?> { ["ApiKey"] = apiKey });
                });
                b.ConfigureServices(s =>
                {
                    s.AddSingleton<IOccupancyStore>(store);
                    s.AddSingleton<IGeminiClient>(gemini);
                });
            })
            .CreateClient();
        if (sendKey)
            client.DefaultRequestHeaders.TryAddWithoutValidation("X-Api-Key", apiKey);
        return (client, store, gemini);
    }

    static async Task<JsonElement> Body(HttpResponseMessage res) =>
        JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement;

    static int[] ForecastLevels(JsonElement json)
    {
        var forecasts = json.GetProperty("forecasts");
        return Enumerable.Range(0, forecasts.GetArrayLength())
            .Select(i => forecasts[i].GetProperty("currentLevel").GetInt32())
            .ToArray();
    }

    [Fact]
    public async Task Health_ReturnsOk()
    {
        var (c, _, _) = Create();
        Assert.Equal(HttpStatusCode.OK, (await c.GetAsync("/health")).StatusCode);
    }

    [Fact]
    public async Task Occupancy_MissingOrWrongApiKey_Returns401_HealthStaysOpen()
    {
        var (missing, store, gemini) = Create(sendKey: false);
        Assert.Equal(HttpStatusCode.OK, (await missing.GetAsync("/health")).StatusCode);

        var post = await missing.PostAsync("/api/occupancy", Json($"[{Row.Replace("{0}", "CP1")}]"));
        Assert.Equal(HttpStatusCode.Unauthorized, post.StatusCode);
        Assert.Equal("Unauthorized.", (await Body(post)).GetProperty("error").GetString());
        Assert.Empty(store.Rows);
        Assert.Equal(HttpStatusCode.Unauthorized, (await missing.GetAsync("/api/occupancy/latest")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await missing.GetAsync("/api/occupancy/history?carParkCode=CP1&hoursBack=1")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await missing.GetAsync("/api/occupancy/predict?carParkCode=CP1")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await missing.PostAsync("/api/occupancy/official-hourly", content: null)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await missing.GetAsync("/api/occupancy/official-hourly?carParkCode=CP1&from=2026-01-01T00:00:00%2B08:00&to=2026-01-01T01:00:00%2B08:00")).StatusCode);
        Assert.Null(gemini.LastPrompt);

        var (wrong, _, _) = Create(sendKey: false);
        wrong.DefaultRequestHeaders.TryAddWithoutValidation("X-Api-Key", "wrong-key");
        Assert.Equal(HttpStatusCode.Unauthorized, (await wrong.GetAsync("/api/occupancy/latest")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await wrong.GetAsync("/api/occupancy/history?carParkCode=CP1&hoursBack=1")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await wrong.PostAsync("/api/occupancy", Json($"[{Row.Replace("{0}", "CP1")}]"))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await wrong.GetAsync("/api/occupancy/predict?carParkCode=CP1")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await wrong.PostAsync("/api/occupancy/official-hourly", content: null)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await wrong.GetAsync("/api/occupancy/official-hourly?carParkCode=CP1&from=2026-01-01T00:00:00%2B08:00&to=2026-01-01T01:00:00%2B08:00")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await wrong.GetAsync("/health")).StatusCode);

        var (unset, _, _) = Create(sendKey: true, apiKey: " ");
        Assert.Equal(HttpStatusCode.Unauthorized, (await unset.GetAsync("/api/occupancy/latest")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await unset.GetAsync("/health")).StatusCode);
    }

    [Fact]
    public async Task Ingest_Valid_Persists()
    {
        var (c, store, _) = Create();
        var res = await c.PostAsync("/api/occupancy", Json($"[{Row.Replace("{0}", "CP1")}]"));
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Single(store.Rows);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("""[{"SnapshotTime":"2026-01-01T10:00:00+08:00"}]""")]
    public async Task Ingest_Invalid_BadRequest(string body)
    {
        var (c, store, _) = Create();
        Assert.Equal(HttpStatusCode.BadRequest, (await c.PostAsync("/api/occupancy", Json(body))).StatusCode);
        Assert.Empty(store.Rows);
    }

    [Fact]
    public async Task Ingest_BlankCarParkCode_BadRequest()
    {
        var (c, _, _) = Create();
        var res = await c.PostAsync("/api/occupancy", Json($"[{Row.Replace("{0}", " ")}]"));
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
    }

    [Fact]
    public async Task Latest_ReturnsNewestTotalRowPerCarPark()
    {
        var (c, store, _) = Create();
        store.CatalogIsClosed["CP1"] = false;
        store.CatalogIsClosed["CP2"] = false;
        store.CatalogIsClosed["CP3"] = false;
        store.Rows.Add(Point("CP1", "Total", 10, hoursAgo: 3));
        store.Rows.Add(Point("CP1", "Total", 40, capacity: 82, hoursAgo: 1));
        store.Rows.Add(Point("CP1", "Total", 99, hoursAgo: 0.1, carparkNo: 1));
        store.Rows.Add(Point("CP2", "Total", 3, hoursAgo: 2));
        store.Rows.Add(Point("CP1", "EV", 7, hoursAgo: 2));
        store.Rows.Add(Point("CP3", "total", 9, hoursAgo: 1));
        store.Rows.Add(Point("CP4", "Total", 8, carparkNo: 2));

        var res = await c.GetAsync("/api/occupancy/latest");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var json = await Body(res);
        Assert.Equal(2, json.GetArrayLength());

        Assert.Equal("CP1", json[0].GetProperty("carParkCode").GetString());
        Assert.Equal("Total", json[0].GetProperty("countingCategory").GetString());
        Assert.Equal(0, json[0].GetProperty("carparkNo").GetInt32());
        Assert.Equal(40, json[0].GetProperty("currentLevel").GetInt32());
        Assert.Equal(82, json[0].GetProperty("capacity").GetInt32());

        Assert.Equal("CP2", json[1].GetProperty("carParkCode").GetString());
        Assert.Equal("Total", json[1].GetProperty("countingCategory").GetString());
        Assert.Equal(3, json[1].GetProperty("currentLevel").GetInt32());
        Assert.Equal(JsonValueKind.Null, json[0].GetProperty("area").ValueKind);
        Assert.Equal(JsonValueKind.Null, json[0].GetProperty("district").ValueKind);
        Assert.Equal(JsonValueKind.Null, json[0].GetProperty("subDistrict").ValueKind);
        Assert.Equal(JsonValueKind.Null, json[0].GetProperty("areaEn").ValueKind);
        Assert.Equal(JsonValueKind.Null, json[0].GetProperty("districtEn").ValueKind);
        Assert.Equal(JsonValueKind.Null, json[0].GetProperty("subDistrictEn").ValueKind);
        Assert.Equal(JsonValueKind.Null, json[0].GetProperty("name").ValueKind);
        Assert.Equal(JsonValueKind.Null, json[0].GetProperty("nameEn").ValueKind);
    }

    [Fact]
    public async Task Latest_IncludesOpenCatalogFields_AndOmitsUncataloguedOrClosed()
    {
        var (c, store, _) = Create();
        store.CatalogIsClosed["CP1"] = false;
        store.CatalogIsClosed["CP3"] = false;
        store.CatalogIsClosed["CP5"] = true;
        store.Rows.Add(Point("CP1", "Total", 40, capacity: 82) with
        {
            Area = "香港島",
            District = "中西區",
            SubDistrict = "中環",
            AreaEn = "Hong Kong Island",
            DistrictEn = "Central and Western",
            SubDistrictEn = "Central",
            Name = "中區政府合署停車場",
            NameEn = "Central Government Offices Car Park"
        });
        store.Rows.Add(Point("CP2", "Total", 3)); // no catalog row → omitted
        store.Rows.Add(Point("CP3", "Total", 9) with
        {
            Area = null,
            District = null,
            SubDistrict = null,
            AreaEn = null,
            DistrictEn = null,
            SubDistrictEn = null,
            Name = null,
            NameEn = null
        });
        store.Rows.Add(Point("CP5", "Total", 12) with { Name = "closed-park" }); // IsClosed = 1 → omitted
        store.Rows.Add(Point("CP1", "EV", 7) with { Area = "should-not-appear", Name = "ev" });
        store.Rows.Add(Point("CP4", "Total", 8, carparkNo: 2) with { Name = "level-row" });

        var res = await c.GetAsync("/api/occupancy/latest");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var json = await Body(res);
        Assert.Equal(2, json.GetArrayLength());

        Assert.Equal("CP1", json[0].GetProperty("carParkCode").GetString());
        Assert.Equal(40, json[0].GetProperty("currentLevel").GetInt32());
        Assert.Equal("香港島", json[0].GetProperty("area").GetString());
        Assert.Equal("中西區", json[0].GetProperty("district").GetString());
        Assert.Equal("中環", json[0].GetProperty("subDistrict").GetString());
        Assert.Equal("Hong Kong Island", json[0].GetProperty("areaEn").GetString());
        Assert.Equal("Central and Western", json[0].GetProperty("districtEn").GetString());
        Assert.Equal("Central", json[0].GetProperty("subDistrictEn").GetString());
        Assert.Equal("中區政府合署停車場", json[0].GetProperty("name").GetString());
        Assert.Equal("Central Government Offices Car Park", json[0].GetProperty("nameEn").GetString());
        Assert.False(json[0].TryGetProperty("isClosed", out _));

        Assert.Equal("CP3", json[1].GetProperty("carParkCode").GetString());
        Assert.Equal(9, json[1].GetProperty("currentLevel").GetInt32());
        Assert.Equal(JsonValueKind.Null, json[1].GetProperty("area").ValueKind);
        Assert.Equal(JsonValueKind.Null, json[1].GetProperty("name").ValueKind);
        Assert.Equal(JsonValueKind.Null, json[1].GetProperty("nameEn").ValueKind);
    }

    [Fact]
    public async Task History_HoursBack_ReturnsTotalRowsInWindowOldestFirst()
    {
        var (c, store, _) = Create();
        var matchOld = Point("CP1", "Total", 10, capacity: 82, hoursAgo: 0.6) with { CarparkNo = 0 };
        var matchNew = Point("CP1", "Total", 40, capacity: 82, hoursAgo: 0.2) with { CarparkNo = 0 };
        store.Rows.Add(matchNew);
        store.Rows.Add(matchOld);
        store.Rows.Add(Point("CP1", "Total", 99, hoursAgo: 0.2));
        store.Rows.Add(Point("CP1", "EV", 7, hoursAgo: 0.2) with { CarparkNo = 0 });
        store.Rows.Add(Point("CP2", "Total", 3, hoursAgo: 0.2) with { CarparkNo = 0 });
        store.Rows.Add(Point("CP1", "Total", 1, hoursAgo: 3) with { CarparkNo = 0 });

        var res = await c.GetAsync("/api/occupancy/history?carParkCode=CP1&hoursBack=1");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var json = await Body(res);
        // Point("CP1","Total",99,hoursAgo:0.2) defaults CarparkNo=0, so it is in the window (3 rows, not 2).
        Assert.Equal(3, json.GetArrayLength());

        Assert.Equal("CP1", json[0].GetProperty("carParkCode").GetString());
        Assert.Equal(10, json[0].GetProperty("currentLevel").GetInt32());
        Assert.Equal(0, json[0].GetProperty("carparkNo").GetInt32());
        Assert.Equal("Total", json[0].GetProperty("countingCategory").GetString());
        Assert.Equal(82, json[0].GetProperty("capacity").GetInt32());
        Assert.Equal("A", json[0].GetProperty("carparkDesig").GetString());
        Assert.Equal(1, json[0].GetProperty("countingCategoryNo").GetInt32());
        Assert.Equal(5, json[0].GetProperty("freeLimit").GetInt32());
        Assert.Equal(95, json[0].GetProperty("occupancyLimit").GetInt32());
        Assert.True(json[0].GetProperty("snapshotTime").GetDateTimeOffset() < json[1].GetProperty("snapshotTime").GetDateTimeOffset());
        Assert.Equal(40, json[1].GetProperty("currentLevel").GetInt32());
        Assert.Equal(99, json[2].GetProperty("currentLevel").GetInt32());
        Assert.True(json[1].GetProperty("snapshotTime").GetDateTimeOffset() <= json[2].GetProperty("snapshotTime").GetDateTimeOffset());

        var empty = await c.GetAsync("/api/occupancy/history?carParkCode=NONE&countingCategory=Total&hoursBack=1");
        Assert.Equal(HttpStatusCode.OK, empty.StatusCode);
        Assert.Equal(0, (await Body(empty)).GetArrayLength());
    }

    [Fact]
    public async Task History_FromTo_IsInclusive()
    {
        var (c, store, _) = Create();
        var from = new DateTimeOffset(2026, 1, 1, 2, 0, 0, TimeSpan.Zero);
        var to = new DateTimeOffset(2026, 1, 1, 3, 0, 0, TimeSpan.Zero);
        store.Rows.Add(Point("CP1", "Total", 1) with { CarparkNo = 2, SnapshotTime = from.AddMinutes(-1) });
        store.Rows.Add(Point("CP1", "Total", 2) with { CarparkNo = 2, SnapshotTime = from });
        store.Rows.Add(Point("CP1", "Total", 3) with { CarparkNo = 2, SnapshotTime = to });
        store.Rows.Add(Point("CP1", "Total", 4) with { CarparkNo = 2, SnapshotTime = to.AddMinutes(1) });

        var res = await c.GetAsync("/api/occupancy/history?carParkCode=CP1&carparkNo=2&from=2026-01-01T02:00:00Z&to=2026-01-01T03:00:00Z");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var json = await Body(res);
        Assert.Equal(2, json.GetArrayLength());
        Assert.Equal(2, json[0].GetProperty("currentLevel").GetInt32());
        Assert.Equal(3, json[1].GetProperty("currentLevel").GetInt32());
    }

    [Fact]
    public async Task History_NonTotalCategory_BadRequest()
    {
        var (c, _, _) = Create();
        var res = await c.GetAsync("/api/occupancy/history?carParkCode=CP1&countingCategory=EV&hoursBack=1");
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        Assert.Equal("countingCategory must be Total.", (await Body(res)).GetProperty("error").GetString());
    }

    [Theory]
    [InlineData("?hoursBack=1")]
    [InlineData("?carParkCode=%20&hoursBack=1")]
    [InlineData("?carParkCode=this-code-is-longer-than-fifty-characters-so-it-fails&hoursBack=1")]
    [InlineData("?carParkCode=CP1")]
    [InlineData("?carParkCode=CP1&from=2026-01-01T00:00:00Z")]
    [InlineData("?carParkCode=CP1&to=2026-01-01T00:00:00Z")]
    [InlineData("?carParkCode=CP1&hoursBack=0")]
    [InlineData("?carParkCode=CP1&hoursBack=-1")]
    [InlineData("?carParkCode=CP1&hoursBack=1&from=2026-01-01T00:00:00Z&to=2026-01-01T01:00:00Z")]
    [InlineData("?carParkCode=CP1&from=2026-01-02T00:00:00Z&to=2026-01-01T00:00:00Z")]
    public async Task History_BadInput_BadRequest(string query)
    {
        var (c, _, _) = Create();
        Assert.Equal(HttpStatusCode.BadRequest, (await c.GetAsync("/api/occupancy/history" + query)).StatusCode);
    }

    [Fact]
    public void SampleWindow_ExtendsPriorUntil_ThroughSameWeekdayEmptying()
    {
        var hk = TimeSpan.FromHours(8);
        var noon = new DateTimeOffset(2026, 11, 15, 12, 0, 0, hk);
        var noonWindow = OccupancyForecast.SampleWindow(noon);
        Assert.Equal(noon.AddHours(-OccupancyForecast.RecentHours), noonWindow.RecentSince);
        Assert.Equal(noon.AddHours(-(OccupancyForecast.WeekHours + OccupancyForecast.RecentHours)), noonWindow.PriorSince);
        Assert.Equal(new DateTimeOffset(2026, 11, 9, 8, 0, 0, hk), noonWindow.PriorUntil);
        Assert.True(noonWindow.PriorUntil > noon.AddHours(-OccupancyForecast.WeekHours).AddHours(OccupancyForecast.HorizonHours));
        Assert.True(new DateTimeOffset(2026, 11, 9, 5, 0, 0, hk) <= noonWindow.PriorUntil);
        Assert.True(new DateTimeOffset(2026, 11, 9, 9, 0, 0, hk) > noonWindow.PriorUntil);
        Assert.True((noonWindow.PriorUntil - new DateTimeOffset(2026, 11, 8, 17, 0, 0, hk)).TotalHours * 4 <= OccupancyForecast.WindowPoints);

        var late = new DateTimeOffset(2026, 11, 15, 22, 0, 0, hk);
        var lateWindow = OccupancyForecast.SampleWindow(late);
        var lateWeekAgo = late.AddHours(-OccupancyForecast.WeekHours);
        Assert.Equal(late.AddHours(-OccupancyForecast.RecentHours), lateWindow.RecentSince);
        Assert.Equal(lateWeekAgo.AddHours(-OccupancyForecast.RecentHours), lateWindow.PriorSince);
        Assert.True(lateWindow.PriorUntil > lateWeekAgo.AddHours(OccupancyForecast.HorizonHours));
        Assert.Equal(new DateTimeOffset(2026, 11, 9, 8, 0, 0, hk), lateWindow.PriorUntil);

        var early = new DateTimeOffset(2026, 11, 16, 1, 0, 0, hk);
        var earlyWindow = OccupancyForecast.SampleWindow(early);
        Assert.Equal(early.AddHours(-OccupancyForecast.RecentHours), earlyWindow.RecentSince);
        Assert.Equal(early.AddHours(-(OccupancyForecast.WeekHours + OccupancyForecast.RecentHours)), earlyWindow.PriorSince);
        Assert.Equal(new DateTimeOffset(2026, 11, 10, 8, 0, 0, hk), earlyWindow.PriorUntil);

        var noonUtc = new DateTimeOffset(2026, 11, 15, 4, 0, 0, TimeSpan.Zero);
        Assert.Equal(noonWindow.PriorUntil, OccupancyForecast.SampleWindow(noonUtc).PriorUntil);
    }

    [Fact]
    public void BuildPrompt_LabelsLastWeekCurve_AndOmitsWhenThosePointsAreMissing()
    {
        var hk = TimeSpan.FromHours(8);
        var latest = new DateTimeOffset(2026, 11, 15, 12, 7, 0, hk);
        var weekAgo = latest.AddHours(-OccupancyForecast.WeekHours);
        OccupancyPoint At(DateTimeOffset t, int level) => new()
        {
            SnapshotTime = t,
            CountingCategory = "Total",
            CurrentLevel = level,
            Capacity = 400
        };

        var points = new List<OccupancyPoint>
        {
            At(weekAgo, 200),
            At(weekAgo.AddHours(4), 250),
            At(new DateTimeOffset(2026, 11, 8, 17, 0, 0, hk), 380),
            At(new DateTimeOffset(2026, 11, 8, 20, 0, 0, hk), 140),
            At(new DateTimeOffset(2026, 11, 9, 2, 0, 0, hk), 45),
            At(latest.AddMinutes(-15), 205),
            At(latest, 210)
        };

        var prompt = OccupancyForecast.BuildPrompt("CP1", "Total", points);
        Assert.Contains("through the later of 6 hours after it and 02:00 the next morning", prompt);
        Assert.Contains("last 48 hours at about 15-minute cadence", prompt);
        Assert.Contains("Do not predict a currentLevel above 400.", prompt);
        Assert.Contains("null marks a missing slot", prompt);
        Assert.Contains("History (Asia/Hong_Kong, 15-minute step, oldest-first; null = missing slot):", prompt);
        Assert.Contains("start Sun 2026-11-15 11:52: [205,210]", prompt);
        Assert.DoesNotContain("\"cap\":400", prompt);
        Assert.DoesNotContain("\"t\":", prompt);
        // Week-earlier points are a separate series from the recent 48h window.
        Assert.Contains("start Sun 2026-11-08 12:07:", prompt);
        var weekStart = prompt.IndexOf("start Sun 2026-11-08 12:07:", StringComparison.Ordinal);
        var recentStart = prompt.IndexOf("start Sun 2026-11-15 11:52: [205,210]", StringComparison.Ordinal);
        Assert.True(weekStart >= 0 && recentStart > weekStart);

        Assert.Contains("Last week's same-weekday emptying curve (hourly actuals, Asia/Hong_Kong, 17:00 through 02:00 the next morning):", prompt);
        Assert.Contains("Sunday 2026-11-08 17:00 level 380 cap 400", prompt);
        Assert.Contains("Sunday 2026-11-08 20:00 level 140 cap 400", prompt);
        Assert.Contains("Monday 2026-11-09 02:00 level 45 cap 400", prompt);
        Assert.Contains("Use this curve for emptying: when the drop starts, how fast it falls, and how much occupancy remains after it bottoms out. Do not predict 0 at an hour offset where last week still had residual cars. Do not smooth away the evening drop.", prompt);
        Assert.Contains("On weekday mornings about 08:00-10:00 HKT, if the recent 15-minute slope is up, hourOffset 1 must not revert toward a lower historical average or median. On weekday evenings about 17:00-19:00 HKT, if the recent slope is down, hourOffset 1 must not revert toward a higher historical average or median.", prompt);
        Assert.Contains("On weekday evenings about 17:00-19:00 HKT, if last week's same-weekday curve shows occupancy rising sharply into the next hour (an evening arrival surge), hourOffset 1 must follow that fill and must not stay pinned to a still-low pre-surge level.", prompt);
        Assert.Contains("Without a clear recent upward slope, and when the latest level is not already high or rising toward capacity, do not forecast near-full or 100% of capacity.", prompt);
        Assert.DoesNotContain("Hard rule:", prompt);

        Assert.Contains("Last week at this clock time and the next 6 hours (Asia/Hong_Kong):", prompt);
        Assert.Contains("Sunday 2026-11-08 12:07 level 200 cap 400", prompt);
        Assert.Contains("Sunday 2026-11-08 16:07 level 250 cap 400", prompt);

        var recentOnly = OccupancyForecast.BuildPrompt("CP1", "Total", [At(latest, 210)]);
        Assert.Contains("start Sun 2026-11-15 12:07: [210]", recentOnly);
        Assert.Contains("15-minute cadence", recentOnly);
        Assert.DoesNotContain("emptying curve", recentOnly);
        Assert.DoesNotContain("this clock time and the next 6 hours", recentOnly);
        Assert.DoesNotContain("Do not predict 0", recentOnly);
    }

    [Fact]
    public void FormatCompactHistory_InsertsNullForMissingQuarterHour_AndStartsNewSeriesAfterLongGap()
    {
        var hk = TimeSpan.FromHours(8);
        OccupancyPoint At(DateTimeOffset t, int level) => new()
        {
            SnapshotTime = t,
            CountingCategory = "Total",
            CurrentLevel = level,
            Capacity = 400
        };

        var t0 = new DateTimeOffset(2026, 11, 15, 12, 0, 0, hk);
        // One missing 15-minute slot inside the recent window.
        var withGap = OccupancyForecast.FormatCompactHistory(
        [
            At(t0, 100),
            At(t0.AddMinutes(30), 120),
            At(t0.AddMinutes(45), 130)
        ]);
        Assert.Equal(
            "History (Asia/Hong_Kong, 15-minute step, oldest-first; null = missing slot):\n"
            + "start Sun 2026-11-15 12:00: [100,null,120,130]",
            withGap);

        // Multi-day gap between week-earlier and recent windows → two series, not hundreds of nulls.
        var twoWindows = OccupancyForecast.FormatCompactHistory(
        [
            At(t0.AddHours(-168), 50),
            At(t0.AddHours(-168).AddMinutes(15), 55),
            At(t0, 100),
            At(t0.AddMinutes(15), 110)
        ]);
        Assert.Contains("start Sun 2026-11-08 12:00: [50,55]", twoWindows);
        Assert.Contains("start Sun 2026-11-15 12:00: [100,110]", twoWindows);
        Assert.DoesNotContain(",null", twoWindows);
        Assert.DoesNotContain("null,", twoWindows);
    }

    [Fact]
    public async Task Predict_WithHistory_ReturnsSixHours()
    {
        var (c, store, gemini) = Create();
        store.Rows.Add(Point("CP1", "Total", 10, hoursAgo: 3));
        store.Rows.Add(Point("CP1", "Total", 40, capacity: 82, hoursAgo: 1));
        store.Rows.Add(Point("CP1", "Total", 77, hoursAgo: 0.1, carparkNo: 1));

        var res = await c.GetAsync("/api/occupancy/predict?carParkCode=CP1");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var json = await Body(res);
        Assert.Equal("CP1", json.GetProperty("carParkCode").GetString());
        Assert.Equal("Total", json.GetProperty("countingCategory").GetString());
        Assert.Equal("fake-model", json.GetProperty("model").GetString());

        var forecasts = json.GetProperty("forecasts");
        Assert.Equal(6, forecasts.GetArrayLength());
        Assert.Equal(1, forecasts[0].GetProperty("hourOffset").GetInt32());
        Assert.Equal(41, forecasts[0].GetProperty("currentLevel").GetInt32());
        Assert.Equal(50, forecasts[0].GetProperty("occupancyPercent").GetDouble(), 1);
        Assert.Equal(6, forecasts[5].GetProperty("hourOffset").GetInt32());
        Assert.Equal(46, forecasts[5].GetProperty("currentLevel").GetInt32());

        // Sparse store rows ~2h apart stay one series with null placeholders for missing slots.
        Assert.Matches(@"\[10(,null)+,40\]", gemini.LastPrompt!);
        Assert.DoesNotContain("77", gemini.LastPrompt);
    }

    [Fact]
    public async Task Predict_SteepRecentSlope_IsEnforced_StableIsNotRamped()
    {
        var (c, store, gemini) = Create();
        var now = DateTimeOffset.UtcNow;

        void Quarters(string code, params int[] levelsOldestFirst)
        {
            for (var i = 0; i < levelsOldestFirst.Length; i++)
            {
                store.Rows.Add(Point(code, "Total", levelsOldestFirst[i], capacity: 500) with
                {
                    SnapshotTime = now.AddMinutes(-15 * (levelsOldestFirst.Length - 1 - i))
                });
            }
        }

        Quarters("CLIMB", 100, 130, 160, 190);
        Quarters("DROP", 300, 275, 250, 225);
        Quarters("STABLE", 40, 41, 41, 42);

        gemini.Text = """
            {"forecasts":[
              {"hourOffset":1,"currentLevel":200},
              {"hourOffset":2,"currentLevel":210},
              {"hourOffset":3,"currentLevel":220},
              {"hourOffset":4,"currentLevel":230},
              {"hourOffset":5,"currentLevel":240},
              {"hourOffset":6,"currentLevel":250}
            ]}
            """;
        var climbRes = await c.GetAsync("/api/occupancy/predict?carParkCode=CLIMB");
        Assert.Equal(HttpStatusCode.OK, climbRes.StatusCode);
        var climb = ForecastLevels(await Body(climbRes));
        Assert.Equal(new[] { 310, 430, 500, 500, 500, 500 }, climb);
        Assert.Contains("must be 310,430,500,500,500,500", gemini.LastPrompt);

        gemini.Text = """
            {"forecasts":[
              {"hourOffset":1,"currentLevel":210},
              {"hourOffset":2,"currentLevel":200},
              {"hourOffset":3,"currentLevel":190},
              {"hourOffset":4,"currentLevel":180},
              {"hourOffset":5,"currentLevel":170},
              {"hourOffset":6,"currentLevel":160}
            ]}
            """;
        var dropRes = await c.GetAsync("/api/occupancy/predict?carParkCode=DROP");
        Assert.Equal(HttpStatusCode.OK, dropRes.StatusCode);
        var drop = ForecastLevels(await Body(dropRes));
        Assert.Equal(new[] { 125, 25, 0, 0, 0, 0 }, drop);
        Assert.Contains("must be 125,25,0,0,0,0", gemini.LastPrompt);

        gemini.Text = SixHours;
        var stableRes = await c.GetAsync("/api/occupancy/predict?carParkCode=STABLE");
        Assert.Equal(HttpStatusCode.OK, stableRes.StatusCode);
        var stable = ForecastLevels(await Body(stableRes));
        Assert.Equal(new[] { 41, 42, 43, 44, 45, 46 }, stable);
        Assert.DoesNotContain("must be", gemini.LastPrompt);
    }

    [Fact]
    public async Task Predict_ResidualFloor_LiftsSlopeZeros_AndDoesNotRebound()
    {
        var (c, store, gemini) = Create();
        gemini.Text = SixHours;
        var now = DateTimeOffset.UtcNow;
        var hk = now.ToOffset(TimeSpan.FromHours(8));
        var weekAgo = hk.AddHours(-OccupancyForecast.WeekHours);
        var start = new DateTimeOffset(weekAgo.Year, weekAgo.Month, weekAgo.Day, 17, 0, 0, hk.Offset);
        var low = start.AddHours(12);

        void Row(string code, DateTimeOffset t, int level, int capacity) =>
            store.Rows.Add(Point(code, "Total", level, capacity) with { SnapshotTime = t });

        void Quarters(string code, int capacity, params int[] levelsOldestFirst)
        {
            for (var i = 0; i < levelsOldestFirst.Length; i++)
                Row(code, now.AddMinutes(-15 * (levelsOldestFirst.Length - 1 - i)), levelsOldestFirst[i], capacity);
        }

        void Overnight(string code, int capacity, int evening, int bottom)
        {
            Row(code, start, evening, capacity);
            Row(code, start.AddHours(2), evening - 10, capacity);
            Row(code, low, bottom, capacity);
            Row(code, start.AddHours(15), bottom + 1, capacity);
        }

        Quarters("LIFT", 85, 79, 70, 60, 50);
        Overnight("LIFT", 85, 70, 8);
        Quarters("ABOVE", 100, 40, 40, 40, 40);
        Overnight("ABOVE", 100, 90, 8);
        Quarters("BELOW", 100, 34, 24, 15, 5);
        Overnight("BELOW", 100, 80, 14);
        Quarters("MISS", 85, 79, 70, 60, 50);
        Row("MISS", start.AddHours(-2), 1, 85);
        Row("MISS", start.AddHours(16), 1, 85);

        var liftRes = await c.GetAsync("/api/occupancy/predict?carParkCode=LIFT");
        Assert.Equal(HttpStatusCode.OK, liftRes.StatusCode);
        var liftJson = await Body(liftRes);
        Assert.Equal(new[] { 11, 8, 8, 8, 8, 8 }, ForecastLevels(liftJson));
        var liftHours = liftJson.GetProperty("forecasts");
        Assert.Equal(Math.Round(100.0 * 11 / 85, 1), liftHours[0].GetProperty("occupancyPercent").GetDouble(), 3);
        Assert.Equal(Math.Round(100.0 * 8 / 85, 1), liftHours[1].GetProperty("occupancyPercent").GetDouble(), 3);

        var aboveRes = await c.GetAsync("/api/occupancy/predict?carParkCode=ABOVE");
        Assert.Equal(HttpStatusCode.OK, aboveRes.StatusCode);
        var aboveJson = await Body(aboveRes);
        Assert.Equal(new[] { 41, 42, 43, 44, 45, 46 }, ForecastLevels(aboveJson));
        Assert.Equal(41.0, aboveJson.GetProperty("forecasts")[0].GetProperty("occupancyPercent").GetDouble(), 3);

        var belowRes = await c.GetAsync("/api/occupancy/predict?carParkCode=BELOW");
        Assert.Equal(HttpStatusCode.OK, belowRes.StatusCode);
        Assert.Equal(new[] { 5, 5, 5, 5, 5, 5 }, ForecastLevels(await Body(belowRes)));

        var missRes = await c.GetAsync("/api/occupancy/predict?carParkCode=MISS");
        Assert.Equal(HttpStatusCode.OK, missRes.StatusCode);
        Assert.Equal(new[] { 11, 0, 0, 0, 0, 0 }, ForecastLevels(await Body(missRes)));
    }

    [Fact]
    public void ApplyTransitionHold_WeekdayMorningEvening_HoldSlope_NightUnchanged()
    {
        var hk = TimeSpan.FromHours(8);
        HourForecast[] RevertLow() =>
        [
            new(1, 150), new(2, 150), new(3, 150), new(4, 150), new(5, 150), new(6, 150)
        ];
        HourForecast[] RevertHigh() =>
        [
            new(1, 400), new(2, 400), new(3, 400), new(4, 400), new(5, 400), new(6, 400)
        ];

        OccupancyPoint[] Quarters(DateTimeOffset tip, params int[] levelsOldestFirst) =>
            levelsOldestFirst.Select((level, i) => new OccupancyPoint
            {
                SnapshotTime = tip.AddMinutes(-15 * (levelsOldestFirst.Length - 1 - i)),
                CountingCategory = "Total",
                CurrentLevel = level,
                Capacity = 500
            }).ToArray();

        // Mild up (~4%/h): not steep, so method-1 leave-alone; morning hold must still block revert-low.
        var morning = Quarters(new DateTimeOffset(2026, 11, 16, 8, 0, 0, hk), 200, 205, 210, 215);
        var morningHeld = OccupancyForecast.ApplyTransitionHold(morning, RevertLow());
        Assert.Equal(235, morningHeld[0].CurrentLevel);
        Assert.Equal(150, morningHeld[1].CurrentLevel);

        // Mild down (~4%/h) at 18:00: evening hold must block revert-high.
        var evening = Quarters(new DateTimeOffset(2026, 11, 16, 18, 0, 0, hk), 300, 295, 290, 285);
        var eveningHeld = OccupancyForecast.ApplyTransitionHold(evening, RevertHigh());
        Assert.Equal(265, eveningHeld[0].CurrentLevel);
        Assert.Equal(400, eveningHeld[1].CurrentLevel);

        // Night: same mild up + revert-low stays untouched.
        var night = Quarters(new DateTimeOffset(2026, 11, 16, 2, 0, 0, hk), 200, 205, 210, 215);
        var nightHeld = OccupancyForecast.ApplyTransitionHold(night, RevertLow());
        Assert.Equal(new[] { 150, 150, 150, 150, 150, 150 }, nightHeld.Select(h => h.CurrentLevel).ToArray());
    }

    [Fact]
    public void ApplyNoUnjustifiedFull_StableLow_NotNearCapacity()
    {
        var tip = new DateTimeOffset(2026, 11, 19, 5, 0, 0, TimeSpan.FromHours(8));
        var points = new[] { 4, 4, 4, 4 }.Select((level, i) => new OccupancyPoint
        {
            SnapshotTime = tip.AddMinutes(-15 * (3 - i)),
            CountingCategory = "Total",
            CurrentLevel = level,
            Capacity = 22
        }).ToArray();
        HourForecast[] full =
        [
            new(1, 22), new(2, 22), new(3, 22), new(4, 22), new(5, 22), new(6, 22)
        ];

        var clamped = OccupancyForecast.ApplyNoUnjustifiedFull(points, full);
        Assert.Equal(new[] { 4, 4, 4, 4, 4, 4 }, clamped.Select(h => h.CurrentLevel).ToArray());
    }

    [Fact]
    public void ApplyWeekdayEveningFill_FillEvidence_FloorsOffset1_AndSkipsNoUnjustifiedFullSnap()
    {
        var hk = TimeSpan.FromHours(8);
        // Monday 17:00 tip still low; last week Monday 18:00 was a clear arrival fill.
        var tip = new DateTimeOffset(2026, 11, 16, 17, 0, 0, hk);
        var weekAgoPlus1 = tip.AddHours(-OccupancyForecast.WeekHours + 1);
        OccupancyPoint At(DateTimeOffset t, int level) => new()
        {
            SnapshotTime = t,
            CountingCategory = "Total",
            CurrentLevel = level,
            Capacity = 33
        };
        var points = new[]
        {
            At(weekAgoPlus1, 33),
            At(tip.AddMinutes(-45), 10),
            At(tip.AddMinutes(-30), 10),
            At(tip.AddMinutes(-15), 10),
            At(tip, 10)
        };
        HourForecast[] nearFull =
        [
            new(1, 33), new(2, 33), new(3, 33), new(4, 33), new(5, 33), new(6, 33)
        ];

        var afterSnap = OccupancyForecast.ApplyNoUnjustifiedFull(points, nearFull);
        Assert.Equal(10, afterSnap[0].CurrentLevel);

        var filled = OccupancyForecast.ApplyWeekdayEveningFill(points, afterSnap);
        // Midpoint floor (10 + 33) / 2 = 21; capacity cap still applies.
        Assert.Equal(21, filled[0].CurrentLevel);
        Assert.Equal(10, filled[1].CurrentLevel);

        // Already-high offset 1 stays; floor only raises, does not lower.
        HourForecast[] alreadyHigh =
        [
            new(1, 28), new(2, 30), new(3, 30), new(4, 30), new(5, 30), new(6, 30)
        ];
        var kept = OccupancyForecast.ApplyWeekdayEveningFill(points, alreadyHigh);
        Assert.Equal(28, kept[0].CurrentLevel);
    }

    [Fact]
    public void ApplyWeekdayEveningFill_MissingLastWeekPlus1_OrOutOfScope_LeavesUnchanged()
    {
        var hk = TimeSpan.FromHours(8);
        OccupancyPoint At(DateTimeOffset t, int level, int cap = 33) => new()
        {
            SnapshotTime = t,
            CountingCategory = "Total",
            CurrentLevel = level,
            Capacity = cap
        };
        HourForecast[] low =
        [
            new(1, 5), new(2, 5), new(3, 5), new(4, 5), new(5, 5), new(6, 5)
        ];

        // Weekday 17:00 but no last-week +1h sample → unchanged (existing rules alone).
        var tip = new DateTimeOffset(2026, 11, 16, 17, 0, 0, hk);
        var recentOnly = new[]
        {
            At(tip.AddMinutes(-45), 10),
            At(tip.AddMinutes(-30), 10),
            At(tip.AddMinutes(-15), 10),
            At(tip, 10)
        };
        Assert.Equal(new[] { 5, 5, 5, 5, 5, 5 },
            OccupancyForecast.ApplyWeekdayEveningFill(recentOnly, low).Select(h => h.CurrentLevel).ToArray());

        // 1-vehicle bump is not substantially above → unchanged.
        var tinyBump = new[]
        {
            At(tip.AddHours(-OccupancyForecast.WeekHours + 1), 11),
            At(tip, 10)
        };
        Assert.Equal(new[] { 5, 5, 5, 5, 5, 5 },
            OccupancyForecast.ApplyWeekdayEveningFill(tinyBump, low).Select(h => h.CurrentLevel).ToArray());

        // Saturday evening with clear last-week fill → unchanged (weekend out of scope).
        var saturday = new DateTimeOffset(2026, 11, 14, 17, 0, 0, hk);
        var weekend = new[]
        {
            At(saturday.AddHours(-OccupancyForecast.WeekHours + 1), 33),
            At(saturday, 10)
        };
        Assert.Equal(new[] { 5, 5, 5, 5, 5, 5 },
            OccupancyForecast.ApplyWeekdayEveningFill(weekend, low).Select(h => h.CurrentLevel).ToArray());

        // Night tip → unchanged.
        var night = new DateTimeOffset(2026, 11, 16, 2, 0, 0, hk);
        var nightPts = new[]
        {
            At(night.AddHours(-OccupancyForecast.WeekHours + 1), 33),
            At(night, 10)
        };
        Assert.Equal(new[] { 5, 5, 5, 5, 5, 5 },
            OccupancyForecast.ApplyWeekdayEveningFill(nightPts, low).Select(h => h.CurrentLevel).ToArray());

        // Official 19:00 tip stays outside the 17:00–18:59 window → unchanged.
        var at19 = new DateTimeOffset(2026, 11, 16, 19, 0, 0, hk);
        var evening19 = new[]
        {
            At(at19.AddHours(-OccupancyForecast.WeekHours + 1), 33),
            At(at19, 10)
        };
        Assert.Equal(new[] { 5, 5, 5, 5, 5, 5 },
            OccupancyForecast.ApplyWeekdayEveningFill(evening19, low).Select(h => h.CurrentLevel).ToArray());
    }

    [Fact]
    public void ApplyWeekdayEveningFill_DownwardEveningSlope_NoFillEvidence_StillHoldsOutflow()
    {
        var hk = TimeSpan.FromHours(8);
        // Mild down at 18:00; last week +1h is not substantially above current → no fill floor.
        var tip = new DateTimeOffset(2026, 11, 16, 18, 0, 0, hk);
        OccupancyPoint At(DateTimeOffset t, int level) => new()
        {
            SnapshotTime = t,
            CountingCategory = "Total",
            CurrentLevel = level,
            Capacity = 500
        };
        var points = new[]
        {
            At(tip.AddHours(-OccupancyForecast.WeekHours + 1), 280),
            At(tip.AddMinutes(-45), 300),
            At(tip.AddMinutes(-30), 295),
            At(tip.AddMinutes(-15), 290),
            At(tip, 285)
        };
        HourForecast[] revertHigh =
        [
            new(1, 400), new(2, 400), new(3, 400), new(4, 400), new(5, 400), new(6, 400)
        ];

        var held = OccupancyForecast.ApplyTransitionHold(points, revertHigh);
        Assert.Equal(265, held[0].CurrentLevel);

        var afterFill = OccupancyForecast.ApplyWeekdayEveningFill(points, held);
        Assert.Equal(265, afterFill[0].CurrentLevel);
        Assert.Equal(400, afterFill[1].CurrentLevel);
    }

    [Fact]
    public async Task Predict_StableLow_DoesNotForecastFull()
    {
        var (c, store, gemini) = Create();
        var now = DateTimeOffset.UtcNow;
        for (var i = 0; i < 4; i++)
        {
            store.Rows.Add(Point("P926", "Total", 4, capacity: 22) with
            {
                SnapshotTime = now.AddMinutes(-15 * (3 - i))
            });
        }

        gemini.Text = """
            {"forecasts":[
              {"hourOffset":1,"currentLevel":22},
              {"hourOffset":2,"currentLevel":22},
              {"hourOffset":3,"currentLevel":22},
              {"hourOffset":4,"currentLevel":22},
              {"hourOffset":5,"currentLevel":22},
              {"hourOffset":6,"currentLevel":22}
            ]}
            """;
        var res = await c.GetAsync("/api/occupancy/predict?carParkCode=P926");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Equal(new[] { 4, 4, 4, 4, 4, 4 }, ForecastLevels(await Body(res)));
        Assert.Contains("do not forecast near-full or 100% of capacity", gemini.LastPrompt);
    }

    [Fact]
    public async Task Predict_FencedJson_AndZeroCapacity()
    {
        var (c, store, gemini) = Create();
        store.Rows.Add(Point("CP1", "Total", 5, capacity: 0));
        gemini.Text = "```json\n" + SixHours + "\n```";

        var res = await c.GetAsync("/api/occupancy/predict?carParkCode=CP1");
        var json = await Body(res);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Equal(JsonValueKind.Null, json.GetProperty("forecasts")[0].GetProperty("occupancyPercent").ValueKind);
    }

    [Theory]
    [InlineData("")]
    [InlineData("?carParkCode=%20")]
    [InlineData("?carParkCode=this-code-is-longer-than-fifty-characters-so-it-fails")]
    public async Task Predict_BadCarParkCode_BadRequest(string query)
    {
        var (c, _, gemini) = Create();
        var res = await c.GetAsync("/api/occupancy/predict" + query);
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        Assert.Null(gemini.LastPrompt);
    }

    [Fact]
    public async Task Predict_NoHistory_NotFound()
    {
        var (c, store, _) = Create();
        store.Rows.Add(Point("CP1", "Total", 10, hoursAgo: 100));
        store.Rows.Add(Point("OTHER", "Total", 10));
        var res = await c.GetAsync("/api/occupancy/predict?carParkCode=CP1");
        Assert.Equal(HttpStatusCode.NotFound, res.StatusCode);
    }

    [Fact]
    public async Task Predict_DefaultsToTotal_AndRejectsOtherCategories()
    {
        var (c, store, gemini) = Create();
        store.Rows.Add(Point("CP1", "Total", 10));
        store.Rows.Add(Point("CP1", "EV", 90));

        var ev = await c.GetAsync("/api/occupancy/predict?carParkCode=CP1&countingCategory=EV");
        Assert.Equal(HttpStatusCode.BadRequest, ev.StatusCode);
        Assert.Equal("countingCategory must be Total.", (await Body(ev)).GetProperty("error").GetString());
        Assert.Null(gemini.LastPrompt);

        var otherCase = await c.GetAsync("/api/occupancy/predict?carParkCode=CP1&countingCategory=total");
        Assert.Equal(HttpStatusCode.BadRequest, otherCase.StatusCode);
        Assert.Null(gemini.LastPrompt);

        var res = await c.GetAsync("/api/occupancy/predict?carParkCode=CP1");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var json = await Body(res);
        Assert.Equal("Total", json.GetProperty("countingCategory").GetString());
        Assert.Contains("[10]", gemini.LastPrompt);
        Assert.DoesNotContain("[90]", gemini.LastPrompt);

        var explicitTotal = await c.GetAsync("/api/occupancy/predict?carParkCode=CP1&countingCategory=Total");
        Assert.Equal(HttpStatusCode.OK, explicitTotal.StatusCode);
        Assert.Equal("Total", (await Body(explicitTotal)).GetProperty("countingCategory").GetString());
    }

    [Fact]
    public async Task Predict_NoTotalHistory_NotFound()
    {
        var (c, store, gemini) = Create();
        store.Rows.Add(Point("CP1", "EV", 10));
        store.Rows.Add(Point("CP1", "Total", 50, carparkNo: 1));

        var omitted = await c.GetAsync("/api/occupancy/predict?carParkCode=CP1");
        Assert.Equal(HttpStatusCode.NotFound, omitted.StatusCode);
        Assert.Null(gemini.LastPrompt);

        var explicitTotal = await c.GetAsync("/api/occupancy/predict?carParkCode=CP1&countingCategory=Total");
        Assert.Equal(HttpStatusCode.NotFound, explicitTotal.StatusCode);
    }

    [Theory]
    [InlineData("nope")]
    [InlineData("""{"forecasts":[{"hourOffset":1,"currentLevel":1}]}""")]
    public async Task Predict_UnreadableForecast_BadGateway(string text)
    {
        var (c, store, gemini) = Create();
        store.Rows.Add(Point("CP1", "Total", 10));
        gemini.Text = text;
        var res = await c.GetAsync("/api/occupancy/predict?carParkCode=CP1");
        Assert.Equal(HttpStatusCode.BadGateway, res.StatusCode);
    }

    [Fact]
    public async Task Predict_GeminiFailure_BadGateway()
    {
        var (c, store, gemini) = Create();
        store.Rows.Add(Point("CP1", "Total", 10));
        gemini.Error = new GeminiException((int)HttpStatusCode.BadGateway, "Gemini request failed.");
        var res = await c.GetAsync("/api/occupancy/predict?carParkCode=CP1");
        Assert.Equal(HttpStatusCode.BadGateway, res.StatusCode);
        Assert.Contains("Gemini request failed.", await res.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Predict_MissingApiKey_ServiceUnavailable()
    {
        var previousPrimary = Environment.GetEnvironmentVariable("Gemini__ApiKey");
        var previousGemini = Environment.GetEnvironmentVariable("GEMINI_API_KEY");
        var previousAlias = Environment.GetEnvironmentVariable("Vertex__ApiKey");
        Environment.SetEnvironmentVariable("Gemini__ApiKey", "present-but-cleared-by-config");
        Environment.SetEnvironmentVariable("GEMINI_API_KEY", "present-but-cleared-by-config");
        Environment.SetEnvironmentVariable("Vertex__ApiKey", "present-but-cleared-by-config");
        try
        {
            var store = new FakeStore();
            store.Rows.Add(Point("CP1", "Total", 40));
            var client = new WebApplicationFactory<Program>()
                .WithWebHostBuilder(b =>
                {
                    b.ConfigureAppConfiguration((_, cfg) =>
                    {
                        cfg.AddInMemoryCollection(new Dictionary<string, string?>
                        {
                            ["Gemini:ApiKey"] = "",
                            ["GEMINI_API_KEY"] = "",
                            ["Vertex:ApiKey"] = "",
                            ["ApiKey"] = TestApiKey
                        });
                    });
                    b.ConfigureServices(s => s.AddSingleton<IOccupancyStore>(store));
                })
                .CreateClient();
            client.DefaultRequestHeaders.TryAddWithoutValidation("X-Api-Key", TestApiKey);

            var res = await client.GetAsync("/api/occupancy/predict?carParkCode=CP1");
            Assert.Equal(HttpStatusCode.ServiceUnavailable, res.StatusCode);
            Assert.Contains("Gemini__ApiKey", await res.Content.ReadAsStringAsync());
        }
        finally
        {
            Environment.SetEnvironmentVariable("Gemini__ApiKey", previousPrimary);
            Environment.SetEnvironmentVariable("GEMINI_API_KEY", previousGemini);
            Environment.SetEnvironmentVariable("Vertex__ApiKey", previousAlias);
        }
    }

    static OfficialHourlyRow Official(
        DateTimeOffset hour, string code, int level, int capacity,
        int? forecastLevel = null, decimal? occupancyPercent = null, decimal? forecastPercent = null) => new()
    {
        OfficialHourHk = hour,
        CarParkCode = code,
        SnapshotTime = hour.AddSeconds(2),
        CurrentLevel = level,
        Capacity = capacity,
        OccupancyPercent = occupancyPercent ?? (capacity > 0 ? (decimal?)Math.Round(100.0 * level / capacity, 1) : null),
        ForecastLevel = forecastLevel,
        ForecastPercent = forecastPercent ?? (forecastLevel is { } fl && capacity > 0
            ? (decimal?)Math.Round(100.0 * fl / capacity, 1) : null)
    };

    [Fact]
    public async Task OfficialHourlyGet_ChartAlignsForecastFromPriorHour()
    {
        var (c, store, _) = Create();
        var hk = TimeSpan.FromHours(8);
        var h16 = new DateTimeOffset(2026, 3, 1, 16, 0, 0, hk);
        var h17 = new DateTimeOffset(2026, 3, 1, 17, 0, 0, hk);
        store.OfficialHourly.Add(Official(h16, "CP1", 40, 80, forecastLevel: 45));
        store.OfficialHourly.Add(Official(h17, "CP1", 50, 80, forecastLevel: 55));

        var res = await c.GetAsync(
            "/api/occupancy/official-hourly?carParkCode=CP1&from=2026-03-01T16:00:00%2B08:00&to=2026-03-01T17:00:00%2B08:00");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var json = await Body(res);
        Assert.Equal(2, json.GetArrayLength());

        Assert.Equal("CP1", json[0].GetProperty("carParkCode").GetString());
        Assert.Equal(h16, json[0].GetProperty("officialHourHk").GetDateTimeOffset());
        Assert.Equal(hk, json[0].GetProperty("officialHourHk").GetDateTimeOffset().Offset);
        Assert.Equal(40, json[0].GetProperty("currentLevel").GetInt32());
        Assert.Equal(50.0, json[0].GetProperty("occupancyPercent").GetDouble(), 1);
        Assert.Equal(JsonValueKind.Null, json[0].GetProperty("forecastLevel").ValueKind);
        Assert.Equal(JsonValueKind.Null, json[0].GetProperty("forecastPercent").ValueKind);

        Assert.Equal(h17, json[1].GetProperty("officialHourHk").GetDateTimeOffset());
        Assert.Equal(hk, json[1].GetProperty("officialHourHk").GetDateTimeOffset().Offset);
        Assert.Equal(50, json[1].GetProperty("currentLevel").GetInt32());
        Assert.Equal(45, json[1].GetProperty("forecastLevel").GetInt32());
        Assert.Equal(56.2, json[1].GetProperty("forecastPercent").GetDouble(), 1);
    }

    [Fact]
    public async Task OfficialHourlyGet_LookbackHourNotEmitted_UnlessInsideWindow()
    {
        var (c, store, _) = Create();
        var hk = TimeSpan.FromHours(8);
        var h16 = new DateTimeOffset(2026, 3, 1, 16, 0, 0, hk);
        var h17 = new DateTimeOffset(2026, 3, 1, 17, 0, 0, hk);
        store.OfficialHourly.Add(Official(h16, "CP1", 40, 80, forecastLevel: 45));
        store.OfficialHourly.Add(Official(h17, "CP1", 50, 80, forecastLevel: 55));

        var res = await c.GetAsync(
            "/api/occupancy/official-hourly?carParkCode=CP1&from=2026-03-01T17:00:00%2B08:00&to=2026-03-01T17:00:00%2B08:00");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var json = await Body(res);
        var item = Assert.Single(json.EnumerateArray());
        Assert.Equal(h17, item.GetProperty("officialHourHk").GetDateTimeOffset());
        Assert.Equal(50, item.GetProperty("currentLevel").GetInt32());
        Assert.Equal(45, item.GetProperty("forecastLevel").GetInt32());
    }

    [Fact]
    public async Task OfficialHourlyGet_MissingRowStillIncluded_WhenPriorHasForecast()
    {
        var (c, store, _) = Create();
        var hk = TimeSpan.FromHours(8);
        var h16 = new DateTimeOffset(2026, 3, 1, 16, 0, 0, hk);
        var h17 = new DateTimeOffset(2026, 3, 1, 17, 0, 0, hk);
        store.OfficialHourly.Add(Official(h16, "CP1", 40, 80, forecastLevel: 45));

        var res = await c.GetAsync(
            "/api/occupancy/official-hourly?carParkCode=CP1&from=2026-03-01T16:00:00%2B08:00&to=2026-03-01T17:00:00%2B08:00");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var json = await Body(res);
        Assert.Equal(2, json.GetArrayLength());

        Assert.Equal(h16, json[0].GetProperty("officialHourHk").GetDateTimeOffset());
        Assert.Equal(40, json[0].GetProperty("currentLevel").GetInt32());
        Assert.Equal(JsonValueKind.Null, json[0].GetProperty("forecastLevel").ValueKind);

        Assert.Equal(h17, json[1].GetProperty("officialHourHk").GetDateTimeOffset());
        Assert.Equal(hk, json[1].GetProperty("officialHourHk").GetDateTimeOffset().Offset);
        Assert.Equal(JsonValueKind.Null, json[1].GetProperty("snapshotTime").ValueKind);
        Assert.Equal(JsonValueKind.Null, json[1].GetProperty("currentLevel").ValueKind);
        Assert.Equal(JsonValueKind.Null, json[1].GetProperty("capacity").ValueKind);
        Assert.Equal(JsonValueKind.Null, json[1].GetProperty("occupancyPercent").ValueKind);
        Assert.Equal(45, json[1].GetProperty("forecastLevel").GetInt32());
        Assert.Equal(56.2, json[1].GetProperty("forecastPercent").GetDouble(), 1);
    }

    [Fact]
    public async Task OfficialHourlyGet_Empty_Returns200EmptyArray_Not404()
    {
        var (c, _, _) = Create();
        var res = await c.GetAsync(
            "/api/occupancy/official-hourly?carParkCode=NONE&from=2026-03-01T16:00:00%2B08:00&to=2026-03-01T17:00:00%2B08:00");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Equal(0, (await Body(res)).GetArrayLength());
    }

    [Theory]
    [InlineData("?from=2026-03-01T16:00:00%2B08:00&to=2026-03-01T17:00:00%2B08:00")]
    [InlineData("?carParkCode=%20&from=2026-03-01T16:00:00%2B08:00&to=2026-03-01T17:00:00%2B08:00")]
    [InlineData("?carParkCode=this-code-is-longer-than-fifty-characters-so-it-fails&from=2026-03-01T16:00:00%2B08:00&to=2026-03-01T17:00:00%2B08:00")]
    [InlineData("?carParkCode=CP1")]
    [InlineData("?carParkCode=CP1&from=2026-03-01T16:00:00%2B08:00")]
    [InlineData("?carParkCode=CP1&to=2026-03-01T17:00:00%2B08:00")]
    [InlineData("?carParkCode=CP1&from=2026-03-01T18:00:00%2B08:00&to=2026-03-01T17:00:00%2B08:00")]
    public async Task OfficialHourlyGet_BadInput_BadRequest(string query)
    {
        var (c, _, _) = Create();
        Assert.Equal(HttpStatusCode.BadRequest, (await c.GetAsync("/api/occupancy/official-hourly" + query)).StatusCode);
    }

    [Fact]
    public async Task OfficialHourly_FromLatest_UpsertsOfficial00AndPlusOneForecast()
    {
        var (c, store, _) = Create();
        var hour = OfficialHour.CurrentHongKongHour();
        store.CatalogIsClosed["CP1"] = false;
        store.Rows.Add(Point("CP1", "Total", 40, capacity: 80) with { SnapshotTime = hour.AddSeconds(2) });

        var res = await c.PostAsync("/api/occupancy/official-hourly", content: null);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var json = await Body(res);
        Assert.Equal(hour, json.GetProperty("officialHourHk").GetDateTimeOffset());
        Assert.Equal(TimeSpan.FromHours(8), json.GetProperty("officialHourHk").GetDateTimeOffset().Offset);
        Assert.Equal(0, json.GetProperty("officialHourHk").GetDateTimeOffset().Minute);
        Assert.Equal(0, json.GetProperty("officialHourHk").GetDateTimeOffset().Second);
        Assert.Equal(1, json.GetProperty("upserted").GetInt32());
        Assert.Equal(0, json.GetProperty("skippedMissingOfficial").GetInt32());
        Assert.Equal(0, json.GetProperty("forecastFailed").GetInt32());

        var row = Assert.Single(store.OfficialHourly);
        Assert.Equal(hour, row.OfficialHourHk);
        Assert.Equal(TimeSpan.FromHours(8), row.OfficialHourHk.Offset);
        Assert.Equal(0, row.OfficialHourHk.Minute);
        Assert.Equal(hour.AddSeconds(2), row.SnapshotTime);
        Assert.Equal(40, row.CurrentLevel);
        Assert.Equal(80, row.Capacity);
        Assert.Equal(50.0m, row.OccupancyPercent);
        Assert.Equal(41, row.ForecastLevel);
        Assert.Equal(51.2m, row.ForecastPercent);
    }

    [Fact]
    public async Task OfficialHourly_WhenLatestMidHour_UsesHistoryOfficial00()
    {
        var (c, store, _) = Create();
        var hour = OfficialHour.CurrentHongKongHour();
        store.CatalogIsClosed["CP1"] = false;
        store.Rows.Add(Point("CP1", "Total", 35, capacity: 100) with { SnapshotTime = hour.AddSeconds(1) });
        store.Rows.Add(Point("CP1", "Total", 50, capacity: 100) with { SnapshotTime = hour.AddMinutes(15) });

        var res = await c.PostAsync("/api/occupancy/official-hourly", content: null);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var json = await Body(res);
        Assert.Equal(1, json.GetProperty("upserted").GetInt32());
        Assert.Equal(0, json.GetProperty("skippedMissingOfficial").GetInt32());

        var row = Assert.Single(store.OfficialHourly);
        Assert.Equal(hour.AddSeconds(1), row.SnapshotTime);
        Assert.Equal(35, row.CurrentLevel);
        Assert.Equal(41, row.ForecastLevel);
    }

    [Fact]
    public async Task OfficialHourly_MissingOfficial00_SkipsPark_NoRow()
    {
        var (c, store, _) = Create();
        var hour = OfficialHour.CurrentHongKongHour();
        store.CatalogIsClosed["CP1"] = false;
        store.Rows.Add(Point("CP1", "Total", 50, capacity: 100) with { SnapshotTime = hour.AddMinutes(15) });

        var res = await c.PostAsync("/api/occupancy/official-hourly", content: null);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var json = await Body(res);
        Assert.Equal(0, json.GetProperty("upserted").GetInt32());
        Assert.Equal(1, json.GetProperty("skippedMissingOfficial").GetInt32());
        Assert.Equal(0, json.GetProperty("forecastFailed").GetInt32());
        Assert.Empty(store.OfficialHourly);
    }

    [Fact]
    public async Task OfficialHourly_PredictFailure_StillUpsertsLatestWithNullForecast()
    {
        var (c, store, gemini) = Create();
        var hour = OfficialHour.CurrentHongKongHour();
        store.CatalogIsClosed["CP1"] = false;
        store.Rows.Add(Point("CP1", "Total", 40, capacity: 80) with { SnapshotTime = hour });
        gemini.Error = new GeminiException((int)HttpStatusCode.BadGateway, "Gemini request failed.");

        var res = await c.PostAsync("/api/occupancy/official-hourly", content: null);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var json = await Body(res);
        Assert.Equal(1, json.GetProperty("upserted").GetInt32());
        Assert.Equal(1, json.GetProperty("forecastFailed").GetInt32());

        var row = Assert.Single(store.OfficialHourly);
        Assert.Equal(40, row.CurrentLevel);
        Assert.Equal(50.0m, row.OccupancyPercent);
        Assert.Null(row.ForecastLevel);
        Assert.Null(row.ForecastPercent);
    }

    [Fact]
    public async Task OfficialHourly_IdempotentUpsert_SameParkAndHour()
    {
        var (c, store, gemini) = Create();
        var hour = OfficialHour.CurrentHongKongHour();
        store.CatalogIsClosed["CP1"] = false;
        store.Rows.Add(Point("CP1", "Total", 40, capacity: 100) with { SnapshotTime = hour });

        Assert.Equal(HttpStatusCode.OK, (await c.PostAsync("/api/occupancy/official-hourly", content: null)).StatusCode);
        Assert.Equal(41, Assert.Single(store.OfficialHourly).ForecastLevel);

        gemini.Text = """
            {"forecasts":[
              {"hourOffset":1,"currentLevel":55},
              {"hourOffset":2,"currentLevel":56},
              {"hourOffset":3,"currentLevel":57},
              {"hourOffset":4,"currentLevel":58},
              {"hourOffset":5,"currentLevel":59},
              {"hourOffset":6,"currentLevel":60}
            ]}
            """;
        store.Rows[0] = Point("CP1", "Total", 42, capacity: 100) with { SnapshotTime = hour.AddSeconds(3) };

        Assert.Equal(HttpStatusCode.OK, (await c.PostAsync("/api/occupancy/official-hourly", content: null)).StatusCode);
        var row = Assert.Single(store.OfficialHourly);
        Assert.Equal(hour, row.OfficialHourHk);
        Assert.Equal("CP1", row.CarParkCode);
        Assert.Equal(42, row.CurrentLevel);
        Assert.Equal(55, row.ForecastLevel);
        Assert.Equal(55.0m, row.ForecastPercent);
    }

    [Fact]
    public async Task OfficialHourly_PredictTransientFailure_RetriesAndFillsForecast()
    {
        var (c, store, gemini) = Create();
        var hour = OfficialHour.CurrentHongKongHour();
        store.CatalogIsClosed["CP1"] = false;
        store.Rows.Add(Point("CP1", "Total", 40, capacity: 80) with { SnapshotTime = hour });
        gemini.TransientFailures = 2;

        var res = await c.PostAsync("/api/occupancy/official-hourly", content: null);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var json = await Body(res);
        Assert.Equal(1, json.GetProperty("upserted").GetInt32());
        Assert.Equal(0, json.GetProperty("forecastFailed").GetInt32());
        Assert.Equal(3, gemini.CallCount);

        var row = Assert.Single(store.OfficialHourly);
        Assert.Equal(41, row.ForecastLevel);
        Assert.Equal(51.2m, row.ForecastPercent);
    }

    [Fact]
    public async Task OfficialHourly_LaterUpsert_FillsNullForecastFromPriorAttempt()
    {
        var (c, store, gemini) = Create();
        var hour = OfficialHour.CurrentHongKongHour();
        store.CatalogIsClosed["CP1"] = false;
        store.Rows.Add(Point("CP1", "Total", 40, capacity: 80) with { SnapshotTime = hour });
        gemini.Error = new GeminiException((int)HttpStatusCode.BadGateway, "Gemini request failed.");

        Assert.Equal(HttpStatusCode.OK, (await c.PostAsync("/api/occupancy/official-hourly", content: null)).StatusCode);
        Assert.Null(Assert.Single(store.OfficialHourly).ForecastLevel);

        gemini.Error = null;
        gemini.TransientFailures = null;
        Assert.Equal(HttpStatusCode.OK, (await c.PostAsync("/api/occupancy/official-hourly", content: null)).StatusCode);
        var row = Assert.Single(store.OfficialHourly);
        Assert.Equal(41, row.ForecastLevel);
        Assert.Equal(51.2m, row.ForecastPercent);
    }

    [Fact]
    public async Task OfficialHourly_LaterUpsert_PreservesForecastWhenRetryPredictFails()
    {
        var (c, store, gemini) = Create();
        var hour = OfficialHour.CurrentHongKongHour();
        store.CatalogIsClosed["CP1"] = false;
        store.Rows.Add(Point("CP1", "Total", 40, capacity: 100) with { SnapshotTime = hour });

        Assert.Equal(HttpStatusCode.OK, (await c.PostAsync("/api/occupancy/official-hourly", content: null)).StatusCode);
        Assert.Equal(41, Assert.Single(store.OfficialHourly).ForecastLevel);

        gemini.Error = new GeminiException((int)HttpStatusCode.BadGateway, "Gemini request failed.");
        Assert.Equal(HttpStatusCode.OK, (await c.PostAsync("/api/occupancy/official-hourly", content: null)).StatusCode);
        var row = Assert.Single(store.OfficialHourly);
        Assert.Equal(41, row.ForecastLevel);
        Assert.Equal(41.0m, row.ForecastPercent);
    }

    [Fact]
    public async Task OfficialHourly_ClosedPark_NotCountedInSkippedMissingOfficial()
    {
        var (c, store, _) = Create();
        var hour = OfficialHour.CurrentHongKongHour();
        store.CatalogIsClosed["CP1"] = false;
        store.CatalogIsClosed["CP_CLOSED"] = true;
        // Open park missing official :00 → skipped. Closed park is omitted from latest (IsClosed), not a miss.
        store.Rows.Add(Point("CP1", "Total", 50, capacity: 100) with { SnapshotTime = hour.AddMinutes(15) });
        store.Rows.Add(Point("CP_CLOSED", "Total", 10, capacity: 100) with { SnapshotTime = hour.AddMinutes(15) });

        var res = await c.PostAsync("/api/occupancy/official-hourly", content: null);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var json = await Body(res);
        Assert.Equal(0, json.GetProperty("upserted").GetInt32());
        Assert.Equal(1, json.GetProperty("skippedMissingOfficial").GetInt32());
        Assert.Empty(store.OfficialHourly);
    }

    [Fact]
    public async Task GeminiClient_UsesPublisherApiKeyQuery()
    {
        HttpRequestMessage? captured = null;
        string? requestBody = null;
        var handler = new StubHandler(async (req, ct) =>
        {
            captured = req;
            requestBody = await req.Content!.ReadAsStringAsync(ct);
            var json = """{"candidates":[{"content":{"parts":[{"text":"thinking"},{"text":"{\"ok\":true}"}]}}]}""";
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) };
        });
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Gemini:ApiKey"] = "publisher-key",
            ["GEMINI_API_KEY"] = "studio-key",
            ["Vertex:ApiKey"] = "alias-key"
        }).Build();

        using var http = new HttpClient(handler);
        var reply = await new GeminiClient(http, config).GenerateAsync("history", CancellationToken.None);

        Assert.Equal("gemini-3.5-flash-lite", reply.Model);
        Assert.Equal("{\"ok\":true}", reply.Text);
        Assert.Equal("publisher-key", Assert.Single(captured!.Headers.GetValues("x-goog-api-key")));
        Assert.DoesNotContain("studio-key", captured.RequestUri!.ToString());
        Assert.DoesNotContain("alias-key", captured.RequestUri.ToString());
        Assert.DoesNotContain("publisher-key", captured.RequestUri.ToString());
        Assert.Equal("https://aiplatform.googleapis.com/v1/publishers/google/models/gemini-3.5-flash-lite:generateContent", captured.RequestUri.AbsoluteUri);
        Assert.DoesNotContain("publisher-key", requestBody);
        Assert.Contains("\"text\":\"history\"", requestBody);
        Assert.Contains("application/json", requestBody);
    }

    [Fact]
    public async Task GeminiClient_AliasKey_AndConfiguredModel()
    {
        HttpRequestMessage? captured = null;
        var handler = new StubHandler((req, _) =>
        {
            captured = req;
            var json = """{"candidates":[{"content":{"parts":[{"text":"[]"}]}}]}""";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) });
        });
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Vertex:ApiKey"] = "alias-key",
            ["Vertex:Model"] = "gemini-3.8-flash-lite"
        }).Build();

        using var http = new HttpClient(handler);
        var reply = await new GeminiClient(http, config).GenerateAsync("history", CancellationToken.None);
        Assert.Equal("gemini-3.8-flash-lite", reply.Model);
        Assert.Equal("alias-key", Assert.Single(captured!.Headers.GetValues("x-goog-api-key")));
        Assert.DoesNotContain("alias-key", captured.RequestUri!.ToString());
        Assert.Equal("https://aiplatform.googleapis.com/v1/publishers/google/models/gemini-3.8-flash-lite:generateContent", captured.RequestUri.AbsoluteUri);
    }

    [Fact]
    public async Task GeminiClient_HttpError_AndMissingKey()
    {
        HttpRequestMessage? captured = null;
        var handler = new StubHandler((req, _) =>
        {
            captured = req;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Content = new StringContent("nope") });
        });
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["GEMINI_API_KEY"] = "k"
        }).Build();

        using var http = new HttpClient(handler);
        var failed = await Assert.ThrowsAsync<GeminiException>(() => new GeminiClient(http, config).GenerateAsync("p", CancellationToken.None));
        Assert.Equal((int)HttpStatusCode.BadGateway, failed.StatusCode);
        Assert.Contains("429", failed.Message);
        Assert.DoesNotContain("nope", failed.Message);
        Assert.Equal("k", Assert.Single(captured!.Headers.GetValues("x-goog-api-key")));
        Assert.Equal("https://aiplatform.googleapis.com/v1/publishers/google/models/gemini-3.5-flash-lite:generateContent", captured.RequestUri!.AbsoluteUri);

        var missing = await Assert.ThrowsAsync<GeminiException>(() =>
            new GeminiClient(http, new ConfigurationBuilder().Build()).GenerateAsync("p", CancellationToken.None));
        Assert.Equal((int)HttpStatusCode.ServiceUnavailable, missing.StatusCode);
        Assert.Contains("Gemini__ApiKey", missing.Message);
    }

    [Fact]
    public async Task Predict_LogsAdHocPredictVertexTokenRow()
    {
        var (c, store, gemini) = Create();
        store.Rows.Add(Point("CP1", "Total", 40));
        gemini.PromptTokenCount = 11;
        gemini.CandidatesTokenCount = 7;
        gemini.TotalTokenCount = 18;

        Assert.Equal(HttpStatusCode.OK, (await c.GetAsync("/api/occupancy/predict?carParkCode=CP1")).StatusCode);

        var log = Assert.Single(store.VertexTokenLogs);
        Assert.Equal(TimeSpan.FromHours(8), log.CallTimeHk.Offset);
        Assert.Equal("CP1", log.CarParkCode);
        Assert.Equal("AdHocPredict", log.CallPurpose);
        Assert.Equal("fake-model", log.ModelName);
        Assert.True(log.Succeeded);
        Assert.Equal(1, log.AttemptNumber);
        Assert.Equal(11, log.PromptTokenCount);
        Assert.Equal(7, log.CandidatesTokenCount);
        Assert.Equal(18, log.TotalTokenCount);
        // Prompt/completion text is not a VertexTokenLog column; only counts and call metadata are stored.
        Assert.False(string.IsNullOrEmpty(gemini.LastPrompt));
        Assert.DoesNotContain(gemini.LastPrompt!, log.ModelName);
        Assert.DoesNotContain(SixHours, log.ModelName);
    }

    [Fact]
    public async Task Predict_GeminiFailure_StillLogsVertexTokenRow()
    {
        var (c, store, gemini) = Create();
        store.Rows.Add(Point("CP1", "Total", 40));
        gemini.Error = new GeminiException((int)HttpStatusCode.BadGateway, "Gemini request failed.", "fake-model", 9, null, 9);

        Assert.Equal(HttpStatusCode.BadGateway, (await c.GetAsync("/api/occupancy/predict?carParkCode=CP1")).StatusCode);

        var log = Assert.Single(store.VertexTokenLogs);
        Assert.Equal("AdHocPredict", log.CallPurpose);
        Assert.False(log.Succeeded);
        Assert.Equal(1, log.AttemptNumber);
        Assert.Equal(9, log.PromptTokenCount);
        Assert.Null(log.CandidatesTokenCount);
        Assert.Equal(9, log.TotalTokenCount);
    }

    [Fact]
    public async Task OfficialHourly_LogsEveryRetryAttempt_NotOnlyLastSuccess()
    {
        var (c, store, gemini) = Create();
        var hour = OfficialHour.CurrentHongKongHour();
        store.CatalogIsClosed["CP1"] = false;
        store.Rows.Add(Point("CP1", "Total", 40, capacity: 80) with { SnapshotTime = hour });
        gemini.TransientFailures = 2;
        gemini.PromptTokenCount = 5;
        gemini.CandidatesTokenCount = 3;
        gemini.TotalTokenCount = 8;

        Assert.Equal(HttpStatusCode.OK, (await c.PostAsync("/api/occupancy/official-hourly", content: null)).StatusCode);
        Assert.Equal(3, gemini.CallCount);
        Assert.Equal(3, store.VertexTokenLogs.Count);

        Assert.Equal(1, store.VertexTokenLogs[0].AttemptNumber);
        Assert.Equal(2, store.VertexTokenLogs[1].AttemptNumber);
        Assert.Equal(3, store.VertexTokenLogs[2].AttemptNumber);
        Assert.All(store.VertexTokenLogs, r =>
        {
            Assert.Equal("OfficialHourly", r.CallPurpose);
            Assert.Equal("CP1", r.CarParkCode);
            Assert.Equal(TimeSpan.FromHours(8), r.CallTimeHk.Offset);
            Assert.Equal("fake-model", r.ModelName);
        });
        Assert.False(store.VertexTokenLogs[0].Succeeded);
        Assert.False(store.VertexTokenLogs[1].Succeeded);
        Assert.True(store.VertexTokenLogs[2].Succeeded);
        Assert.Null(store.VertexTokenLogs[0].PromptTokenCount);
        Assert.Null(store.VertexTokenLogs[0].CandidatesTokenCount);
        Assert.Null(store.VertexTokenLogs[0].TotalTokenCount);
        Assert.Equal(5, store.VertexTokenLogs[2].PromptTokenCount);
        Assert.Equal(3, store.VertexTokenLogs[2].CandidatesTokenCount);
        Assert.Equal(8, store.VertexTokenLogs[2].TotalTokenCount);
    }

    [Fact]
    public async Task OfficialHourly_AllAttemptsFail_StillLogsEachAttempt()
    {
        var (c, store, gemini) = Create();
        var hour = OfficialHour.CurrentHongKongHour();
        store.CatalogIsClosed["CP1"] = false;
        store.Rows.Add(Point("CP1", "Total", 40, capacity: 80) with { SnapshotTime = hour });
        gemini.Error = new GeminiException((int)HttpStatusCode.BadGateway, "Gemini request failed.", "fake-model");

        Assert.Equal(HttpStatusCode.OK, (await c.PostAsync("/api/occupancy/official-hourly", content: null)).StatusCode);
        Assert.Equal(3, gemini.CallCount);
        Assert.Equal(3, store.VertexTokenLogs.Count);
        Assert.All(store.VertexTokenLogs, r =>
        {
            Assert.Equal("OfficialHourly", r.CallPurpose);
            Assert.False(r.Succeeded);
            Assert.Null(r.PromptTokenCount);
            Assert.Null(r.CandidatesTokenCount);
            Assert.Null(r.TotalTokenCount);
        });
        Assert.Equal(1, store.VertexTokenLogs[0].AttemptNumber);
        Assert.Equal(2, store.VertexTokenLogs[1].AttemptNumber);
        Assert.Equal(3, store.VertexTokenLogs[2].AttemptNumber);
    }

    [Fact]
    public async Task Predict_VertexTokenLogInsertFailure_DoesNotFailForecast()
    {
        var (c, store, _) = Create();
        store.Rows.Add(Point("CP1", "Total", 40));
        store.VertexTokenLogError = new InvalidOperationException("log unavailable");

        var res = await c.GetAsync("/api/occupancy/predict?carParkCode=CP1");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Empty(store.VertexTokenLogs);
    }

    [Fact]
    public async Task GeminiClient_ParsesUsageMetadata_MissingFieldsStayNull()
    {
        var handler = new StubHandler((_, _) =>
        {
            var json = """{"candidates":[{"content":{"parts":[{"text":"{\"ok\":true}"}]}}],"usageMetadata":{"promptTokenCount":12,"totalTokenCount":20}}""";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) });
        });
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Gemini:ApiKey"] = "k"
        }).Build();

        using var http = new HttpClient(handler);
        var reply = await new GeminiClient(http, config).GenerateAsync("history", CancellationToken.None);
        Assert.Equal("{\"ok\":true}", reply.Text);
        Assert.Equal(12, reply.PromptTokenCount);
        Assert.Null(reply.CandidatesTokenCount);
        Assert.Equal(20, reply.TotalTokenCount);
    }

    [Fact]
    public async Task GeminiClient_EmptyForecast_StillSurfacesUsageMetadataOnException()
    {
        var handler = new StubHandler((_, _) =>
        {
            var json = """{"candidates":[{"content":{"parts":[{"text":"   "}]}}],"usageMetadata":{"promptTokenCount":4,"candidatesTokenCount":0,"totalTokenCount":4}}""";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) });
        });
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Gemini:ApiKey"] = "k"
        }).Build();

        using var http = new HttpClient(handler);
        var ex = await Assert.ThrowsAsync<GeminiException>(() => new GeminiClient(http, config).GenerateAsync("p", CancellationToken.None));
        Assert.Equal(4, ex.PromptTokenCount);
        Assert.Equal(0, ex.CandidatesTokenCount);
        Assert.Equal(4, ex.TotalTokenCount);
        Assert.Equal("gemini-3.5-flash-lite", ex.Model);
    }
}
