using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using PhoneBox.Agent;
using Xunit;

public sealed class TrelloMonitorTests : IDisposable
{
    private const string Key = "0123456789abcdef0123456789abcdef";
    private const string Token = "ATTA0123456789abcdefABCDEF0123456789abcdefABCDEF0123456789";
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pb-trello-" + Guid.NewGuid().ToString("N"));
    private readonly FakeTime _time = new(DateTimeOffset.Parse("2026-12-08T12:00:00Z"));
    private readonly FakeTrello _trello = new();
    private readonly ListLogger<TrelloMonitor> _log = new();

    public TrelloMonitorTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    // ---------------------------------------------------------------- set-up

    private static string Json(bool enabled = true, string? key = Key, string? token = Token, bool widget = true, bool pageEnabled = true,
        bool open = false, bool rule = false, string? ruleMatch = null) =>
        JsonSerializer.Serialize(new
        {
            trello = new { enabled, key, token },
            // the agent keeps one page on, so the widget's page is the second one
            pages = new[]
            {
                new { id = "home", title = "Home", enabled = true, widgets = Array.Empty<object>() },
                new { id = "p", title = "P", enabled = pageEnabled, widgets = widget ? new object[] { new { id = "t", type = "trello", x = 0, y = 0, w = 4, h = 4, options = new { open } } } : [] },
            },
            rules = rule ? new object[] { new { id = "r", name = "Due", enabled = true, when = "trello-due", match = ruleMatch, then = "notify" } } : [],
        });

    private (ConfigStore Store, TrelloMonitor Monitor, List<Uri> Opened) Start(string json)
    {
        var path = Path.Combine(_dir, Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(path, json);
        var store = new ConfigStore(path);
        var opened = new List<Uri>();
        return (store, new TrelloMonitor(store, _log, _trello, _time) { Opener = opened.Add }, opened);
    }

    private static void Save(ConfigStore store, string json)
    {
        File.WriteAllText(store.Path, json);
        File.SetLastWriteTimeUtc(store.Path, DateTime.UtcNow.AddSeconds(5)); // a new stamp, so the store reads it again
    }

    // ---------------------------------------------------------------- when it asks

    [Theory]
    [InlineData(false, Key, Token, true, true)]          // Trello off
    [InlineData(true, null, Token, true, true)]          // no key
    [InlineData(true, Key, null, true, true)]            // no token
    [InlineData(true, Key, Token, false, true)]          // no widget and no rule
    [InlineData(true, Key, Token, true, false)]          // the widget's page is off
    [InlineData(true, "not-a-key", Token, true, true)]   // a key that is not one: never sent
    [InlineData(true, Key, "with\"quote", true, true)]   // a token that could end the header early: never sent
    public async Task NoRequestWithoutTrelloKeyTokenOrUse(bool enabled, string? key, string? token, bool widget, bool pageEnabled)
    {
        var (_, monitor, _) = Start(Json(enabled, key, token, widget, pageEnabled));
        await monitor.Tick(CancellationToken.None);
        Assert.Empty(_trello.Calls);
        Assert.Empty(monitor.Snapshot().Cards);
    }

    [Fact]
    public async Task AnEnabledRuleAloneReadsTheCards()
    {
        var (_, monitor, _) = Start(Json(widget: false, rule: true));
        await monitor.Tick(CancellationToken.None);
        Assert.Equal(2, _trello.Calls.Count);
        Assert.NotEmpty(monitor.Snapshot().Cards);
    }

    [Fact]
    public async Task OnlyGetRequestsToTrelloWithTheSecretsInAHeaderNeverInTheAddress()
    {
        var (_, monitor, _) = Start(Json());
        await monitor.Tick(CancellationToken.None);
        Assert.Equal(2, _trello.Calls.Count);
        foreach (var call in _trello.Calls)
        {
            Assert.Equal(HttpMethod.Get, call.Method);
            Assert.Equal("https", call.Uri.Scheme);
            Assert.Equal("api.trello.com", call.Uri.Host);
            Assert.DoesNotContain(Key, call.Uri.AbsoluteUri);
            Assert.DoesNotContain(Token, call.Uri.AbsoluteUri);
            Assert.Equal($"OAuth oauth_consumer_key=\"{Key}\", oauth_token=\"{Token}\"", call.Auth);
        }
    }

    [Fact]
    public async Task OneReadingEveryFiveMinutesHoweverManyAsk()
    {
        var (_, monitor, _) = Start(Json());
        await monitor.Tick(CancellationToken.None);
        for (var i = 0; i < 5; i++) { monitor.Snapshot(); await monitor.Tick(CancellationToken.None); }
        Assert.Equal(2, _trello.Calls.Count);
        _time.Now += TrelloMonitor.PollEvery;
        await monitor.Tick(CancellationToken.None);
        Assert.Equal(4, _trello.Calls.Count);
    }

    // ---------------------------------------------------------------- what the phone gets

    [Fact]
    public async Task CardsBySoonestDueWithNamesAndLabelsOnly()
    {
        var (_, monitor, _) = Start(Json());
        await monitor.Tick(CancellationToken.None);
        var s = monitor.Snapshot();
        Assert.True(s.Connected);
        Assert.Null(s.Error);
        // the card on a board the user is no longer on is left out; no due date goes last
        Assert.Equal(["Pagar la factura de diciembre", "Ya hecha", "Revisar el PR", "La semana que viene", "Sin fecha"], s.Cards.Select(c => c.Name));
        var first = s.Cards[0];
        Assert.Equal(("Wandu", "En curso", false), (first.Board, first.List, first.Done));
        Assert.Equal(DateTimeOffset.Parse("2026-12-07T10:00:00Z").ToUnixTimeMilliseconds(), first.Due);
        Assert.Equal([new TrelloLabel("Urgente", "red"), new TrelloLabel("", "green_dark")], first.Labels);
        Assert.True(s.Cards[1].Done);
        Assert.Null(s.Cards[4].Due);
        Assert.Null(s.Cards.Single(c => c.Name == "La semana que viene").Labels[0].Color); // not one of Trello's colour names

        var json = JsonSerializer.Serialize(s);
        Assert.DoesNotContain("secreto", json);         // never the description
        Assert.DoesNotContain("trello.com/c/", json);   // never the link
        Assert.DoesNotContain("evil.example", json);
        Assert.DoesNotContain("b0000000", json);        // never board or list ids
    }

    [Fact]
    public async Task TheKeyAndTokenNeverReachThePhoneTheSettingsPageOrTheLog()
    {
        var (store, monitor, _) = Start(Json());
        await monitor.Tick(CancellationToken.None);
        var cfg = store.Get();
        Assert.Equal(Key, cfg.Trello.Key);

        var pub = JsonSerializer.Serialize(cfg.ToPublic());
        Assert.DoesNotContain(Key, pub);
        Assert.DoesNotContain(Token, pub);

        var settings = JsonSerializer.SerializeToNode(cfg, ConfigStore.WriteOpts)!.AsObject();
        TrelloConfig.Redact(settings);
        var page = settings.ToJsonString();
        Assert.DoesNotContain(Key, page);
        Assert.DoesNotContain(Token, page);
        Assert.True(settings["trello"]!["keySet"]!.GetValue<bool>());
        Assert.True(settings["trello"]!["tokenSet"]!.GetValue<bool>());

        _trello.Status = HttpStatusCode.Unauthorized;
        _time.Now += TrelloMonitor.PollEvery;
        await monitor.Tick(CancellationToken.None);
        Assert.All(_log.Lines, l => { Assert.DoesNotContain(Key, l); Assert.DoesNotContain(Token, l); });
        Assert.DoesNotContain(Token, monitor.Snapshot().Error ?? "");
    }

    [Fact]
    public void ASaveWithoutTheSecretsKeepsThemAndAnEmptyOneRemovesIt()
    {
        var stored = new TrelloConfig { Enabled = true, Key = Key, Token = Token };
        var proposed = new AgentConfig { Trello = new TrelloConfig { Enabled = true } };
        Assert.True(TrelloConfig.KeepSecrets(proposed, stored));
        Assert.Equal((Key, Token), (proposed.Trello.Key, proposed.Trello.Token));

        var removed = new AgentConfig { Trello = new TrelloConfig { Enabled = true, Key = Key, Token = "" } };
        TrelloConfig.KeepSecrets(removed, stored);
        Assert.Null(TrelloConfig.Normalized(removed.Trello).Token);
    }

    [Fact]
    public async Task ARefusedTokenClearsTheCardsAndStopsAskingUntilItChanges()
    {
        var (store, monitor, _) = Start(Json());
        await monitor.Tick(CancellationToken.None);
        Assert.NotEmpty(monitor.Snapshot().Cards);

        _trello.Status = HttpStatusCode.Unauthorized;
        _time.Now += TrelloMonitor.PollEvery;
        await monitor.Tick(CancellationToken.None);
        var s = monitor.Snapshot();
        Assert.Empty(s.Cards);
        Assert.False(s.Connected);
        Assert.Contains("refused", s.Error);

        var calls = _trello.Calls.Count;
        _time.Now += TimeSpan.FromHours(2);
        await monitor.Tick(CancellationToken.None);
        Assert.Equal(calls, _trello.Calls.Count);

        _trello.Status = HttpStatusCode.OK;
        Save(store, Json(token: Token + "new"));
        await monitor.Tick(CancellationToken.None);
        Assert.True(_trello.Calls.Count > calls);
        Assert.NotEmpty(monitor.Snapshot().Cards);
    }

    [Fact]
    public async Task AnOtherFailureKeepsTheLastCardsAndBacksOff()
    {
        var (_, monitor, _) = Start(Json());
        await monitor.Tick(CancellationToken.None);
        _trello.Status = HttpStatusCode.BadGateway;
        _time.Now += TrelloMonitor.PollEvery;
        await monitor.Tick(CancellationToken.None);
        var s = monitor.Snapshot();
        Assert.False(s.Connected);
        Assert.Equal(5, s.Cards.Count);
        Assert.Contains("HTTP 502", s.Error);
    }

    [Fact]
    public async Task TurningTrelloOffEmptiesTheList()
    {
        var (store, monitor, _) = Start(Json());
        await monitor.Tick(CancellationToken.None);
        Save(store, Json(enabled: false));
        Assert.Empty(monitor.Snapshot().Cards);
        await monitor.Tick(CancellationToken.None);
        Save(store, Json());
        Assert.Empty(monitor.Snapshot().Cards); // until the next reading
    }

    // ---------------------------------------------------------------- the rule

    [Fact]
    public async Task DueListsNotDoneCardsDueBeforeTheEndOfTodayOverdueIncluded()
    {
        var (_, monitor, _) = Start(Json());
        await monitor.Tick(CancellationToken.None);
        Assert.Equal(["Pagar la factura de diciembre", "Revisar el PR"], monitor.Due([]).Select(c => c.Name));
        Assert.Equal(["Revisar el PR"], monitor.Due(["perso"]).Select(c => c.Name)); // part of a board's name, any case
        Assert.Empty(monitor.Due(["otro"]));
    }

    // ---------------------------------------------------------------- opening a card

    [Fact]
    public async Task OpeningIsOffByDefault()
    {
        var (_, monitor, opened) = Start(Json());
        await monitor.Tick(CancellationToken.None);
        Assert.Contains("off", monitor.Open("aaaaaaaaaaaaaaaaaaaaaaaa", "p", "t"));
        Assert.Empty(opened);
    }

    [Fact]
    public async Task OpensOnlyTheTrelloLinkItReadItselfForThatCard()
    {
        var (_, monitor, opened) = Start(Json(open: true));
        await monitor.Tick(CancellationToken.None);
        Assert.Null(monitor.Open("aaaaaaaaaaaaaaaaaaaaaaaa", "p", "t"));
        Assert.Equal([new Uri("https://trello.com/c/AbCd1234")], opened);

        Assert.NotNull(monitor.Open("eeeeeeeeeeeeeeeeeeeeeeee", "p", "t")); // its link is not on trello.com
        Assert.NotNull(monitor.Open("https://trello.com/c/AbCd1234", "p", "t"));
        Assert.NotNull(monitor.Open("ffffffffffffffffffffffff", "p", "t")); // not in the list
        Assert.NotNull(monitor.Open(null, "p", "t"));
        Assert.NotNull(monitor.Open("aaaaaaaaaaaaaaaaaaaaaaaa", "p", null));
        Assert.Single(opened);
    }

    [Fact]
    public async Task OnlyTheAskingWidgetsOwnOptionAllowsOpening()
    {
        // two widgets: "on" allows opening, "off" does not; a Smart Stack card is named "stack-id:card-id"
        var json = JsonSerializer.Serialize(new
        {
            trello = new { enabled = true, key = Key, token = Token },
            pages = new[]
            {
                new { id = "home", title = "Home", enabled = true, widgets = new object[]
                {
                    new { id = "on", type = "trello", x = 0, y = 0, w = 4, h = 4, options = (object)new { open = false } },
                } },
                new { id = "p", title = "P", enabled = true, widgets = new object[]
                {
                    new { id = "on", type = "trello", x = 0, y = 0, w = 4, h = 4, options = (object)new { open = true } },
                    new { id = "off", type = "trello", x = 4, y = 0, w = 4, h = 4, options = (object)new { open = false } },
                    new { id = "st", type = "stack", x = 8, y = 0, w = 4, h = 4, options = (object)new { widgets = new object[]
                    {
                        new { id = "a", type = "trello", options = new { open = true } },
                        new { id = "b", type = "trello", options = new { open = false } },
                    } } },
                } },
            },
        });
        var (_, monitor, opened) = Start(json);
        await monitor.Tick(CancellationToken.None);
        Assert.NotNull(monitor.Open("aaaaaaaaaaaaaaaaaaaaaaaa", "p", "off"));
        Assert.NotNull(monitor.Open("aaaaaaaaaaaaaaaaaaaaaaaa", "p", "st:b"));
        Assert.NotNull(monitor.Open("aaaaaaaaaaaaaaaaaaaaaaaa", "p", "st"));
        Assert.Empty(opened);
        Assert.Null(monitor.Open("aaaaaaaaaaaaaaaaaaaaaaaa", "p", "on"));
        Assert.Null(monitor.Open("aaaaaaaaaaaaaaaaaaaaaaaa", "p", "st:a"));
        Assert.Equal(2, opened.Count);
        // a widget id is unique on its page only: "on" asked for from another page is not this one
        Assert.NotNull(monitor.Open("aaaaaaaaaaaaaaaaaaaaaaaa", "home", "on"));
        Assert.NotNull(monitor.Open("aaaaaaaaaaaaaaaaaaaaaaaa", null, "on"));
        Assert.Equal(2, opened.Count);
    }

    [Fact]
    public async Task NoSecondRequestOnceTrelloIsTurnedOffDuringTheFirst()
    {
        var (store, monitor, _) = Start(Json());
        _trello.OnCards = () => Save(store, Json(enabled: false));
        await monitor.Tick(CancellationToken.None);
        Assert.Single(_trello.Calls);
        Assert.Empty(monitor.Snapshot().Cards);
    }

    [Fact]
    public async Task TheCapNeverDropsACardTheRuleCanMatch()
    {
        // 250 done cards due long ago, then the cards of the recorded answer: the not-done ones due today must stay
        _trello.ExtraCards = Enumerable.Range(0, 250).Select(i => new JsonObject
        {
            ["id"] = i.ToString("x24"), ["name"] = $"old {i}", ["due"] = "2026-01-01T00:00:00.000Z", ["dueComplete"] = true,
            ["idBoard"] = "b00000000000000000000001", ["idList"] = "l00000000000000000000002", ["labels"] = new JsonArray(),
            ["shortUrl"] = "https://trello.com/c/x" + i,
        }).ToList();
        var (_, monitor, _) = Start(Json());
        await monitor.Tick(CancellationToken.None);
        Assert.Equal(TrelloMonitor.MaxCards, monitor.Snapshot().Cards.Count);
        Assert.Equal(["Pagar la factura de diciembre", "Revisar el PR"], monitor.Due([]).Select(c => c.Name));
    }

    [Fact]
    public async Task ThePhoneGetsAtMost200CardsButTheRuleSeesEveryDueOne()
    {
        // 1200 not-done cards due long ago on the first board, then the recorded answer: "Revisar el PR", due today on the
        // other board, is past the 200 the phone gets, and the rule still sees it
        _trello.ExtraCards = Enumerable.Range(0, 1200).Select(i => new JsonObject
        {
            ["id"] = i.ToString("x24"), ["name"] = $"old {i}", ["due"] = "2026-01-01T00:00:00.000Z", ["dueComplete"] = false,
            ["idBoard"] = "b00000000000000000000001", ["idList"] = "l00000000000000000000002", ["labels"] = new JsonArray(),
            ["shortUrl"] = "https://trello.com/c/x" + i,
        }).ToList();
        var (_, monitor, _) = Start(Json());
        await monitor.Tick(CancellationToken.None);
        Assert.Equal(TrelloMonitor.MaxCards, monitor.Snapshot().Cards.Count);
        Assert.Equal(1202, monitor.Due([]).Count);
        Assert.Equal(["Revisar el PR"], monitor.Due(["perso"]).Select(c => c.Name)); // a board with no old card, past the cap
    }

    [Fact]
    public void TheEndOfTodayUsesTheOffsetInForceAtMidnight()
    {
        // New York, the evening before the clocks go forward (8 March 2026, 02:00 EST → 03:00 EDT): midnight is still EST,
        // and the evening before they go back (1 November 2026, 02:00 EDT → 01:00 EST), midnight is still EDT
        var ny = TimeZoneInfo.FindSystemTimeZoneById(OperatingSystem.IsWindows() ? "Eastern Standard Time" : "America/New_York");
        var (_, monitor, _) = Start(Json());
        _time.Zone = ny;
        _time.Now = DateTimeOffset.Parse("2026-03-07T22:00:00-05:00");
        Assert.Equal(DateTimeOffset.Parse("2026-03-08T00:00:00-05:00").ToUnixTimeMilliseconds(), monitor.EndOfToday());
        _time.Now = DateTimeOffset.Parse("2026-03-08T22:00:00-04:00");
        Assert.Equal(DateTimeOffset.Parse("2026-03-09T00:00:00-04:00").ToUnixTimeMilliseconds(), monitor.EndOfToday());
        _time.Now = DateTimeOffset.Parse("2026-10-31T22:00:00-04:00");
        Assert.Equal(DateTimeOffset.Parse("2026-11-01T00:00:00-04:00").ToUnixTimeMilliseconds(), monitor.EndOfToday());
        // the day the clocks change: it starts with one offset and ends with the other
        _time.Now = DateTimeOffset.Parse("2026-03-08T00:30:00-05:00");
        Assert.Equal(DateTimeOffset.Parse("2026-03-09T00:00:00-04:00").ToUnixTimeMilliseconds(), monitor.EndOfToday());
        _time.Now = DateTimeOffset.Parse("2026-11-01T00:30:00-04:00");
        Assert.Equal(DateTimeOffset.Parse("2026-11-02T00:00:00-05:00").ToUnixTimeMilliseconds(), monitor.EndOfToday());
    }

    [Fact]
    public void AMidnightThatComesTwiceEndsTheDayTheFirstTime()
    {
        // Havana put its clocks back at 01:00 → 00:00 on 2 November 2025: midnight came twice, at 04:00Z and at 05:00Z
        var havana = TimeZoneInfo.FindSystemTimeZoneById(OperatingSystem.IsWindows() ? "Cuba Standard Time" : "America/Havana");
        var (_, monitor, _) = Start(Json());
        _time.Zone = havana;
        _time.Now = DateTimeOffset.Parse("2025-11-01T22:00:00-04:00");
        Assert.Equal(DateTimeOffset.Parse("2025-11-02T04:00:00Z").ToUnixTimeMilliseconds(), monitor.EndOfToday());
    }

    [Theory]
    [InlineData("https://trello.com/c/AbCd1234", true)]
    [InlineData("http://trello.com/c/AbCd1234", false)]
    [InlineData("https://trello.com.evil.example/c/AbCd1234", false)]
    [InlineData("https://user@trello.com/c/AbCd1234", false)]
    [InlineData("https://trello.com:8443/c/AbCd1234", false)]
    [InlineData("https://trello.com/b/AbCd1234", false)]
    [InlineData("javascript:alert(1)", false)]
    public void CardLinkIsAnHttpsTrelloCardOnly(string url, bool ok) => Assert.Equal(ok, TrelloMonitor.CardLink(url) is not null);

    [Fact]
    public void ThePhoneMayReadTheCardsAndAskToOpenOneOverWiFi()
    {
        Assert.True(Lan.AllowedOverLan(new PathString("/api/trello")));
        Assert.True(Lan.AllowedOverLan(new PathString("/api/trello/open")));
    }

    // ---------------------------------------------------------------- fakes

    private sealed class FakeTime(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
        public TimeZoneInfo Zone { get; set; } = TimeZoneInfo.Utc;
        public override TimeZoneInfo LocalTimeZone => Zone;
    }

    /// <summary>Trello's REST API as far as the monitor uses it, answering with the recorded answers in Fixtures.</summary>
    private sealed class FakeTrello : HttpMessageHandler
    {
        public readonly List<(HttpMethod Method, Uri Uri, string? Auth)> Calls = [];
        public HttpStatusCode Status = HttpStatusCode.OK;
        /// <summary>Runs as the cards are answered, before the boards are asked for.</summary>
        public Action? OnCards;
        /// <summary>More cards before those of the recorded answer.</summary>
        public List<JsonObject> ExtraCards = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            lock (Calls) Calls.Add((request.Method, uri, request.Headers.TryGetValues("Authorization", out var a) ? a.Single() : null));
            if (Status != HttpStatusCode.OK)
                return Task.FromResult(new HttpResponseMessage(Status) { Content = new StringContent(Status == HttpStatusCode.Unauthorized ? $"invalid token {Token}" : "") });
            var file = uri.AbsolutePath switch
            {
                "/1/members/me/cards" => "trello-cards.json",
                "/1/members/me/boards" => "trello-boards.json",
                _ => throw new InvalidOperationException("unexpected call " + uri.AbsolutePath),
            };
            var body = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", file));
            if (file == "trello-cards.json")
            {
                OnCards?.Invoke();
                if (ExtraCards.Count > 0)
                {
                    var all = new JsonArray(ExtraCards.Select(c => (JsonNode)c.DeepClone()).ToArray());
                    foreach (var c in JsonNode.Parse(body)!.AsArray()) all.Add(c!.DeepClone());
                    body = all.ToJsonString();
                }
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }
}
