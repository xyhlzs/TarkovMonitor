using System.Globalization;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Xunit;

namespace TarkovMonitor.Tests;

public class GoonsAlertTests
{
    private static readonly Profile Player = new()
    {
        Type = ProfileType.Regular, SessionMode = EftSessionMode.Regular, Id = "p", AccountId = "1"
    };

    private readonly DateTimeOffset now = DateTimeOffset.FromUnixTimeMilliseconds(
        DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

    private static TarkovDev.Map Map(string name) => new()
    {
        id = "id-" + name, normalizedName = name, nameId = "location-" + name,
        bosses = [new() { mob = "bossKnight" }]
    };

    private RaidInfoEventArgs Entry(string name = "customs", DateTimeOffset? loadedAt = null) => new(
        new() { RaidId = "ABC123", Online = true, Map = Map(name) }, Player)
        { IsFirstLiveLoad = true, LoadTime = loadedAt ?? now };

    private TarkovDev.ApiDataSnapshot Snapshot(params (string Name, int SecondsAgo)[] sightings)
    {
        var reports = new JArray();
        var response = new TarkovDev.MapsResponse { goonReports = reports };
        foreach (var (name, age) in sightings)
        {
            var map = Map(name);
            response.maps[map.id] = map;
            reports.Add(new JObject { ["map"] = map.id, ["timestamp"] = now.AddSeconds(-age).ToUnixTimeMilliseconds() });
        }
        return new(ProfileType.Regular, [], response, [], [], [], [], 0);
    }

    [Theory]
    [InlineData("customs", true)]
    [InlineData("woods", true)]
    [InlineData("shoreline", true)]
    [InlineData("lighthouse", true)]
    [InlineData("icebreaker", false)]
    [InlineData("event", false)]
    public void OnlySupportedMapsCanTrigger(string name, bool expected)
    {
        var data = Snapshot((name, 60), ("icebreaker", 10));
        Assert.Equal(expected, GoonsAlert.ShouldPlay(Entry(name), data, now));
        Assert.DoesNotContain("id-icebreaker", data.GoonsReports.Keys);
    }

    [Theory]
    [InlineData(59, false)]
    [InlineData(60, false)]
    [InlineData(659, false)]
    [InlineData(660, true)]
    [InlineData(1800, true)]
    public void OtherMapMustBeOlderByAtLeastTenMinutes(int otherAge, bool expected)
    {
        var data = Snapshot(("woods", otherAge), ("customs", 60), ("customs", 900));
        Assert.Equal(expected, GoonsAlert.ShouldPlay(Entry(), data, now));
    }

    [Theory]
    [InlineData(1_800_000, true)]
    [InlineData(3_599_999, true)]
    [InlineData(3_600_000, false)]
    [InlineData(3_600_001, false)]
    public void ReportsAreAcceptedOnlyUntilOneHourOld(int ageMilliseconds, bool expected)
    {
        var map = Map("shoreline");
        var response = new TarkovDev.MapsResponse
        {
            maps = { [map.id] = map },
            goonReports = new JArray(new JObject
            {
                ["map"] = map.id,
                ["timestamp"] = now.ToUnixTimeMilliseconds() - ageMilliseconds
            })
        };
        Assert.Equal(expected, GoonsAlert.ReadReports(response, now).ContainsKey(map.id));
    }

    [Theory]
    [InlineData(49, false)]
    [InlineData(50, true)]
    public void OlderReportsStillUseTheTenMinuteConflictWindow(int otherMinutes, bool expected)
    {
        var data = Snapshot(("shoreline", 40 * 60), ("woods", otherMinutes * 60));
        Assert.Equal(expected, GoonsAlert.ShouldPlay(Entry("shoreline"), data, now));
    }

    [Fact]
    public void CachedReportsAgeEvenWithoutAnotherRefresh()
    {
        var data = Snapshot(("customs", 60), ("woods", 120));
        var expiry = now.AddMinutes(59);
        var entry = Entry(loadedAt: expiry.AddMilliseconds(-1));
        Assert.True(GoonsAlert.ShouldPlay(entry, data, expiry.AddMilliseconds(-1)));
        Assert.False(GoonsAlert.ShouldPlay(entry, data, expiry));
        Assert.False(GoonsAlert.ShouldPlay(Entry("shoreline"), data, now));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("123")]
    [InlineData("[null,1,{},false,{\"map\":[]}]")]
    [InlineData("[{\"map\":\"id-customs\",\"timestamp\":9223372036854775808}]")]
    [InlineData("[{\"map\":\"id-customs\",\"timestamp\":-1}]")]
    [InlineData("[{\"map\":\"id-customs\",\"timestamp\":{}}]")]
    public void InvalidReportsLeaveMapsUsable(string json)
    {
        var response = JsonConvert.DeserializeObject<TarkovDev.MapsResponse>(
            """{"maps":{"id-customs":{"id":"id-customs","normalizedName":"customs","bosses":[{"mob":"bossKnight"}]}},"goonReports":"""
            + json + "}")!;
        Assert.True(response.maps["id-customs"].HasGoons());
        Assert.Empty(GoonsAlert.ReadReports(response, now));
    }

    [Fact]
    public void TranslationPreservesStringTimestampsAndRequiresBossOrEscort()
    {
        var map = Map("woods");
        map.name = "nameKey";
        map.bosses = [new() { mob = "other", escorts = [new() { mob = "followerBirdEye" }] }];
        var response = new TarkovDev.MapsResponse
        {
            maps = { [map.id] = map },
            goonReports = new JArray(
                new JObject { ["map"] = map.id, ["timestamp"] = now.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture) },
                new JObject { ["map"] = map.id, ["timestamp"] = now.AddSeconds(1).ToUnixTimeMilliseconds() })
        };
        var translated = TarkovDev.ApplyTranslations(response, ["$.data.maps.*.name"],
            new() { ["nameKey"] = "森林" }, new());
        Assert.Equal("森林", translated.maps[map.id].name);
        Assert.Equal(now, GoonsAlert.ReadReports(translated, now)[map.id]);
        translated.maps[map.id].bosses.Clear();
        Assert.Empty(GoonsAlert.ReadReports(translated, now));
    }

    [Fact]
    public void IncompleteBossDataCannotBreakSnapshotOrEnableAlerts()
    {
        var map = Map("customs");
        map.bosses = [null!, new() { escorts = [null!] }];
        var response = new TarkovDev.MapsResponse
        {
            maps = { [map.id] = map },
            goonReports = new JArray(new JObject { ["map"] = map.id, ["timestamp"] = now.ToUnixTimeMilliseconds() })
        };
        Assert.Empty(GoonsAlert.ReadReports(response, now));
    }

    [Theory]
    [InlineData(ProfileType.PVE, EftSessionMode.PVE)]
    [InlineData(ProfileType.PvpSeason, EftSessionMode.Seasonal)]
    public void MatchingGameModeCanUseItsOwnReports(ProfileType type, EftSessionMode mode)
    {
        var entry = Entry();
        entry.Profile.Type = type;
        entry.Profile.SessionMode = mode;
        var map = entry.RaidInfo.Map;
        var response = new TarkovDev.MapsResponse
        {
            maps = { [map.id] = map },
            goonReports = new JArray(new JObject { ["map"] = map.id, ["timestamp"] = now.ToUnixTimeMilliseconds() })
        };
        var snapshot = new TarkovDev.ApiDataSnapshot(type, [], response, [], [], [], [], 0);
        Assert.True(GoonsAlert.ShouldPlay(entry, snapshot, now));
        Assert.False(GoonsAlert.ShouldPlay(Entry(), snapshot, now));
    }

    [Fact]
    public void UnknownOfflineStartedAndCrossModeRaidsStaySilent()
    {
        var data = Snapshot(("customs", 10));
        foreach (var change in new Action<RaidInfoEventArgs>[]
        {
            e => e.RaidInfo.Online = false, e => e.RaidInfo.EndedTime = DateTime.Now,
            e => e.RaidInfo.RaidId = "", e => e.RaidInfo.Map = null!,
            e => e.RaidInfo.StartingTime = DateTime.Now, e => e.RaidInfo.StartedTime = DateTime.Now,
            e => e.Profile.Type = ProfileType.PVE, e => e.Profile.Type = ProfileType.PvpSeason,
            e => e.Profile.Id = ""
        })
        {
            var entry = Entry();
            change(entry);
            Assert.False(GoonsAlert.ShouldPlay(entry, data, now));
        }
    }

    [Fact]
    public void LiveLogSequenceSkipsCancelReconnectInitialReadAndCustomInput()
    {
        using var logs = CreateRaidLogs();
        var alerts = new List<string>();
        logs.Watcher.MapLoaded += (_, e) =>
        {
            if (GoonsAlert.ShouldPlay(e, TarkovDev.CurrentApiData, now))
                alerts.Add(e.RaidInfo.RaidId);
        };

        logs.Create("OLD001", initial: true);
        logs.Create("FAKE01", source: logs.Watcher);
        logs.Write("LocationLoaded:1 real:2");
        logs.Write("Network game matching cancelled");
        logs.Write("MatchingCompleted:1 real:2");
        logs.Create("ABC001");
        logs.Write("scene preset path:maps/customs.bundle");
        logs.Create("ABC001");
        logs.Write("scene preset path:maps/customs.bundle");
        logs.Create("ABC002");
        Assert.Equal(["ABC001", "ABC002"], alerts);
    }

    [Fact]
    public void ReconnectAfterInitialScanIsSilentButTheNextRaidIsEligible()
    {
        using var logs = CreateRaidLogs();
        logs.Create("OLD001", initial: true);
        Assert.Empty(logs.Loads);

        logs.Write("scene preset path:maps/customs.bundle");
        logs.Create("OLD001");
        logs.Write("scene preset path:maps/customs.bundle");
        logs.Create("NEW001");

        Assert.Collection(logs.Loads,
            reentry => Assert.False(GoonsAlert.ShouldPlay(reentry, TarkovDev.CurrentApiData, now)),
            next => Assert.True(GoonsAlert.ShouldPlay(next, TarkovDev.CurrentApiData, now)));
    }

    [Fact]
    public void CompleteInitialProfileDoesNotWaitForANewline()
    {
        using var logs = CreateRaidLogs();
        GameWatcher.CurrentProfile = new();
        var ready = new List<bool>();
        logs.Monitor.InitialReadComplete += (_, _) => ready.Add(GameWatcher.CurrentProfile.HasTarkovDevPlayerRoute);
        var stamp = now.ToString("yyyy-MM-dd HH:mm:ss.fff zzz", CultureInfo.InvariantCulture);
        logs.Read($"Session mode: Regular\n{stamp}|application|SelectedProfile ProfileId:p AccountId:1", initial: true);
        Assert.Equal([true], ready);
        Assert.True(GameWatcher.CurrentProfile.HasTarkovDevPlayerRoute);
        Assert.Equal("p", GameWatcher.CurrentProfile.Id);
    }

    [Fact]
    public void UnfinishedRaidAfterProfileCannotBlockStartupOrBecomeALiveAlert()
    {
        using var logs = CreateRaidLogs();
        int ready = 0;
        logs.Monitor.InitialReadComplete += (_, _) => ready++;
        var stamp = now.ToString("yyyy-MM-dd HH:mm:ss.fff zzz", CultureInfo.InvariantCulture);
        logs.Read($"SelectedProfile ProfileId:p AccountId:1\n{stamp}|application|TRACE-NetworkGameCreate profileStatus Location: location-customs, RaidMode: Online, shortId: AB", initial: true);
        Assert.Equal(1, ready);
        logs.ReadRaw("C001\r\n");
        Assert.Empty(logs.Loads);
        logs.Create("ABC001");
        Assert.False(Assert.Single(logs.Loads).IsFirstLiveLoad);
        Assert.Equal(1, ready);
    }

    [Fact]
    public void PartialProfileCompletesBeforeTheFirstLiveEvent()
    {
        using var logs = CreateRaidLogs();
        GameWatcher.CurrentProfile = new() { SessionMode = EftSessionMode.Regular };
        var events = new List<string>();
        logs.Monitor.InitialReadComplete += (_, _) => events.Add("ready:" + GameWatcher.CurrentProfile.Id);
        logs.Watcher.MapLoaded += (_, _) => events.Add("map");
        logs.Read("SelectedProfile ProfileId:p Acc", initial: true);
        Assert.Empty(events);
        var stamp = now.ToString("yyyy-MM-dd HH:mm:ss.fff zzz", CultureInfo.InvariantCulture);
        logs.ReadRaw($"ountId:1\r\n{stamp}|application|TRACE-NetworkGameCreate profileStatus Location: location-customs, RaidMode: Online, shortId: ABC001\n");
        Assert.Equal(["ready:p", "map"], events);
    }

    [Fact]
    public void SplitControlSettingsAndSubsequentLiveEventAreDeliveredInOrder()
    {
        using var logs = CreateRaidLogs();
        var events = new List<string>();
        logs.Watcher.ControlSettings += (_, _) => events.Add("settings");
        logs.Watcher.RaidStarted += (_, _) => events.Add("started");
        logs.Read("Control settings:\r\n{\r\n \"keyBind", initial: true);
        var stamp = now.ToString("yyyy-MM-dd HH:mm:ss.fff zzz", CultureInfo.InvariantCulture);
        logs.ReadRaw($"ings\": []\r\n}}\r\n{stamp}|application|GameStarted");
        Assert.Equal(["settings", "started"], events);
    }

    [Fact]
    public void CompleteGameStartedAtEndOfFileStartsTheTimerAndRecordsOneRaid()
    {
        using var logs = CreateRaidLogs();
        var timers = new TimersManager(logs.Watcher, new MessageLog());
        using var db = new StatsDatabase(":memory:");
        logs.Watcher.RaidStarted += (_, e) => db.AddRaid(e);
        logs.Create("ABC001");
        logs.Read("GameStarted");
        Assert.True(timers.IsRaidActive);
        logs.ReadRaw("\r\n");
        Assert.Equal(1, db.GetTotalRaids("location-customs"));
        logs.Write("SelectedProfile ProfileId:p AccountId:1");
        Assert.False(timers.IsRaidActive);
    }

    [Fact]
    public void ControlSettingsAtEndOfFileReachTheOriginalHandlerExactlyOnce()
    {
        using var logs = CreateRaidLogs();
        int count = 0;
        logs.Watcher.ControlSettings += (_, e) =>
        {
            Assert.NotNull(e.ControlSettings["keyBindings"]);
            count++;
        };
        logs.Read("Control settings:\r\n{\r\n \"keyBindings\": []\r\n}", initial: true);
        Assert.Equal(1, count);
        logs.ReadRaw("\r\n");
        Assert.Equal(1, count);
    }

    [Theory]
    [InlineData("profileStatus: Free RaidMode: Online, Location: location-customs, shortId: ABC001")]
    [InlineData("profileStatus Location: location-customs, RaidMode: Online, shortId: ABC001 Time: 0")]
    public void LegacyFormatsStillRaiseMatchFoundWithoutAuthorizingGoons(string fields)
    {
        using var logs = CreateRaidLogs();
        int matches = 0;
        logs.Watcher.MatchFound += (_, _) => matches++;
        logs.Write("MatchingCompleted:1 real:2");
        logs.Write("TRACE-NetworkGameCreate " + fields);
        var load = Assert.Single(logs.Loads);
        Assert.Equal(1, matches);
        Assert.Equal("ABC001", load.RaidInfo.RaidId);
        Assert.True(load.RaidInfo.Online);
        Assert.False(GoonsAlert.ShouldPlay(load, TarkovDev.CurrentApiData, now));
    }

    [Theory]
    [InlineData(true, "Online", "ABC001", 1)]
    [InlineData(false, "Offline", "ABC001", 0)]
    [InlineData(false, "Online", "", 1)]
    [InlineData(false, "Online", "ABC0012", 1)]
    public void LegacyReentryStillSuppressesRepeatedMatchAndTimerEvents(bool manual, string mode, string id, int expectedMatches)
    {
        using var logs = CreateRaidLogs();
        var timers = new TimersManager(logs.Watcher, new MessageLog());
        int matches = 0, timerStarts = 0;
        logs.Watcher.MatchFound += (_, _) => matches++;
        timers.RaidActiveChanged += (_, _) => { if (timers.IsRaidActive) timerStarts++; };
        var source = manual ? logs.Watcher : null;
        for (int i = 0; i < 2; i++)
        {
            logs.Write("scene preset path:maps/customs.bundle", source: source);
            logs.Write("MatchingCompleted:1 real:2", source: source);
            logs.Write($"TRACE-NetworkGameCreate profileStatus Location: location-customs, RaidMode: {mode}, shortId: {id}", source: source);
            logs.Write("GameStarted", source: source);
        }
        logs.Write("SelectedProfile ProfileId:p AccountId:1");
        Assert.Equal(expectedMatches, matches);
        Assert.Equal(1, timerStarts);
        Assert.True(logs.Loads[1].RaidInfo.Reconnected);
        Assert.All(logs.Loads, e => Assert.False(e.IsFirstLiveLoad));
    }

    [Fact]
    public void SplitCreateIsParsedOnceOnlyAfterTheLineEnds()
    {
        using var logs = CreateRaidLogs();
        var monitor = new LogMonitor("unused", GameLogType.Application);
        monitor.NewLogData += logs.Watcher.GameWatcher_NewLogData;
        var message = $"{now:yyyy-MM-dd HH:mm:ss.fff zzz}|application|TRACE-NetworkGameCreate profileStatus Location: location-customs, RaidMode: Online, shortId: AB";
        monitor.ReadAvailable(new MemoryStream(Encoding.UTF8.GetBytes(message)), false);
        monitor.ReadAvailable(new MemoryStream("C001\r"u8.ToArray()), false);
        Assert.Empty(logs.Loads);
        monitor.ReadAvailable(new MemoryStream("\n"u8.ToArray()), false);
        var load = Assert.Single(logs.Loads);
        Assert.Equal("ABC001", load.RaidInfo.RaidId);
        Assert.True(GoonsAlert.ShouldPlay(load, TarkovDev.CurrentApiData, now));
    }

    [Fact]
    public void SplitUtf8AndInitialHistoryDoNotLeakIntoFirstLiveLine()
    {
        var monitor = new LogMonitor("unused", GameLogType.Application);
        var batches = new List<(bool, string)>();
        monitor.NewLogData += (_, e) => batches.Add((e.InitialRead, e.Data));
        var bytes = Encoding.UTF8.GetBytes("first\n海岸线\nlive\n");
        monitor.ReadAvailable(new MemoryStream(bytes[..7]), true);
        monitor.ReadAvailable(new MemoryStream(bytes[7..8]), false);
        monitor.ReadAvailable(new MemoryStream(bytes[8..]), false);
        Assert.Equal([(true, "first\n"), (true, "海岸线\n"), (false, "live\n")], batches);
    }

    [Fact]
    public void OversizeUnterminatedLineIsSkippedAndReadingRecovers()
    {
        var monitor = new LogMonitor("unused", GameLogType.Application);
        var batches = new List<string>();
        monitor.NewLogData += (_, e) => batches.Add(e.Data);
        monitor.ReadAvailable(new MemoryStream(new byte[65537]), false);
        monitor.ReadAvailable(new MemoryStream("tail\nvalid\n"u8.ToArray()), false);
        Assert.Equal(["valid\n"], batches);
    }

    [Theory]
    [InlineData(GameLogType.Notifications)]
    [InlineData(GameLogType.Output)]
    public void OtherLogTypesStillDeliverWithoutANewline(GameLogType type)
    {
        var monitor = new LogMonitor("unused", type);
        var batches = new List<string>();
        monitor.NewLogData += (_, e) => batches.Add(e.Data);
        monitor.ReadAvailable(new MemoryStream("fragment"u8.ToArray()), false);
        Assert.Equal(["fragment"], batches);
    }

    [Fact]
    public void RaidHistoryEvictsOnlyTheOldestEntryAtCapacity()
    {
        using var logs = CreateRaidLogs();
        for (int i = 0; i < 129; ++i)
            logs.Create(i.ToString("D6", CultureInfo.InvariantCulture), initial: true);
        logs.Create("000001");
        logs.Write("scene preset path:maps/customs.bundle");
        logs.Create("000000");
        Assert.False(logs.Loads[0].IsFirstLiveLoad);
        Assert.True(logs.Loads[1].IsFirstLiveLoad);
    }

    [Fact]
    public void ChangingModesDoesNotReuseLiveRaidState()
    {
        using var logs = CreateRaidLogs();
        logs.Create("ABC001");
        GameWatcher.CurrentProfile.Type = ProfileType.PVE;
        GameWatcher.CurrentProfile.SessionMode = EftSessionMode.PVE;
        logs.Write("scene preset path:maps/customs.bundle");
        logs.Create("ABC001");
        Assert.True(logs.Loads[1].IsFirstLiveLoad);
        Assert.False(logs.Loads[1].RaidInfo.Reconnected);
    }

    [Fact]
    public void InitialHistorySurvivesChangingApplicationLogs()
    {
        using var logs = CreateRaidLogs();
        logs.Create("OLD001", initial: true);
        var next = new LogMonitor("second", GameLogType.Application);
        logs.Write("SelectedProfile ProfileId:p AccountId:1", initial: true, source: next);
        logs.Create("OLD001", source: next);
        Assert.False(GoonsAlert.ShouldPlay(Assert.Single(logs.Loads), TarkovDev.CurrentApiData, now));
    }

    [Theory]
    [InlineData("other", "1")]
    [InlineData("p", "2")]
    public void LiveHistoryIsScopedToProfileAndAccount(string profile, string account)
    {
        using var logs = CreateRaidLogs();
        logs.Create("ABC001");
        logs.Write($"SelectedProfile ProfileId:{profile} AccountId:{account}");
        logs.Write("scene preset path:maps/customs.bundle");
        logs.Create("ABC001");
        Assert.True(GoonsAlert.ShouldPlay(logs.Loads[1], TarkovDev.CurrentApiData, now));
    }

    [Fact]
    public void TruncatedLegacyIdCannotSubstituteAnotherMapForTheAlert()
    {
        using var logs = new RaidLogs(Snapshot(("customs", 10), ("icebreaker", 5)), now);
        logs.Write("TRACE-NetworkGameCreate profileStatus Location: location-icebreaker, RaidMode: Online, shortId: ABC0017");
        logs.Write("scene preset path:maps/customs.bundle");
        logs.Create("ABC001");
        var actual = logs.Loads[1];
        Assert.Equal("icebreaker", actual.RaidInfo.Map.normalizedName);
        Assert.Equal("customs", actual.LoadedRaid.Map.normalizedName);
        Assert.True(GoonsAlert.ShouldPlay(actual, TarkovDev.CurrentApiData, now));
    }

    [Fact]
    public void ManualInputCannotConsumeALiveRaidId()
    {
        using var logs = CreateRaidLogs();
        logs.Create("ABC001", source: logs.Watcher);
        logs.Write("scene preset path:maps/customs.bundle");
        logs.Create("ABC001");
        Assert.False(logs.Loads[0].IsFirstLiveLoad);
        Assert.True(GoonsAlert.ShouldPlay(logs.Loads[1], TarkovDev.CurrentApiData, now));
    }

    [Theory]
    [InlineData("OnlineTest", "ABC001")]
    [InlineData("Online", "ABC0012")]
    [InlineData("Online", "ABC001-")]
    [InlineData("Online", "ABC00")]
    [InlineData("Online", "")]
    [InlineData("Offline", "ABC001")]
    public void InvalidCreateCannotTriggerOrConsumeTheNextValidId(string mode, string id)
    {
        using var logs = CreateRaidLogs();
        logs.Write($"TRACE-NetworkGameCreate profileStatus Location: location-customs, RaidMode: {mode}, shortId: {id}, Time: 0");
        Assert.False(GoonsAlert.ShouldPlay(Assert.Single(logs.Loads), TarkovDev.CurrentApiData, now));
        logs.Write("scene preset path:maps/customs.bundle");
        logs.Create("ABC001");
        Assert.True(GoonsAlert.ShouldPlay(logs.Loads[1], TarkovDev.CurrentApiData, now));
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(30000, true)]
    [InlineData(30001, false)]
    [InlineData(2400000, false)]
    [InlineData(-60000, false)]
    public void EntryTimeUsesLogOffsetAndIsRecheckedBeforePlayback(int ageMs, bool expected)
    {
        using var logs = CreateRaidLogs();
        var time = now.AddMilliseconds(-ageMs).ToOffset(TimeSpan.FromHours(-5));
        logs.Write("TRACE-NetworkGameCreate profileStatus Location: location-customs, RaidMode: Online, shortId: ABC001",
            timestamp: time.ToString("yyyy-MM-dd HH:mm:ss.fff zzz", CultureInfo.InvariantCulture));
        var entry = Assert.Single(logs.Loads);
        Assert.Equal(expected, GoonsAlert.ShouldPlay(entry, TarkovDev.CurrentApiData, now));
        Assert.False(GoonsAlert.ShouldPlay(entry, TarkovDev.CurrentApiData, now.AddMinutes(2)));
    }

    [Fact]
    public void InitialScanDoesNotSuppressAnotherProfilesRaidWithTheSameId()
    {
        using var logs = CreateRaidLogs();
        logs.Create("OLD001", initial: true);
        logs.Write("SelectedProfile ProfileId:other AccountId:1");
        logs.Create("OLD001");
        Assert.True(GoonsAlert.ShouldPlay(Assert.Single(logs.Loads), TarkovDev.CurrentApiData, now));
    }

    [Fact]
    public async Task DuplicateCreateWhileMatchSoundPlaysPreservesExactlyOneAlert()
    {
        using var logs = CreateRaidLogs();
        var match = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var alert = new GoonsAlert();
        var played = new List<string>();
        var pending = new List<Task>();
        logs.Watcher.MapLoaded += (_, e) =>
        {
            bool Eligible() => GoonsAlert.ShouldPlay(e, TarkovDev.CurrentApiData, now);
            if (Eligible())
                pending.Add(alert.PlayAfterMatchAsync(match.Task, Eligible, (key, canStart) =>
                {
                    if (canStart()) played.Add(key);
                    return Task.CompletedTask;
                }));
        };

        logs.Write("MatchingCompleted:1 real:2");
        logs.Create("ABC001");
        logs.Create("ABC001");
        Assert.Empty(played);
        match.SetResult();
        await Assert.Single(pending);
        Assert.Equal(["goons_alert"], played);
    }

    [Fact]
    public async Task FaultedMatchSoundDoesNotSuppressGoons()
    {
        var played = new List<string>();
        var reported = new List<Exception>();
        var failure = new InvalidDataException("Invalid match MP3");
        await new GoonsAlert(reported.Add).PlayAfterMatchAsync(
            Task.FromException(failure), () => true, (key, canStart) =>
            {
                if (canStart()) played.Add(key);
                return Task.CompletedTask;
            });
        Assert.Same(failure, Assert.Single(reported));
        Assert.Equal(["goons_alert"], played);
    }

    [Fact]
    public async Task FailedMatchSoundCannotReviveACancelledAlert()
    {
        var alert = new GoonsAlert();
        var match = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = alert.PlayAfterMatchAsync(match.Task, () => true,
            (_, _) => throw new InvalidOperationException("Cancelled alert reached audio output."));
        alert.Cancel(null, EventArgs.Empty);
        match.SetException(new FileNotFoundException("Missing match MP3"));
        await pending;
    }

    private RaidLogs CreateRaidLogs() => new(Snapshot(("customs", 120)), now);

    private sealed class RaidLogs : IDisposable
    {
        private readonly Profile previous = GameWatcher.CurrentProfile;
        private readonly TarkovDev.ApiDataSnapshot previousData = TarkovDev.CurrentApiData;
        internal LogMonitor Monitor { get; } = new("unused", GameLogType.Application);
        internal GameWatcher Watcher { get; } = new();
        internal List<RaidInfoEventArgs> Loads { get; } = [];

        private readonly string localTime;

        internal RaidLogs(TarkovDev.ApiDataSnapshot data, DateTimeOffset time)
        {
            localTime = time.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture);
            GameWatcher.CurrentProfile = Player.Snapshot();
            TarkovDev.PublishApiData(data);
            Monitor.NewLogData += Watcher.GameWatcher_NewLogData;
            Watcher.ExceptionThrown += (_, e) => throw e.Exception;
            Watcher.MapLoaded += (_, e) => Loads.Add(e);
        }

        internal void ReadRaw(string data, bool initial = false) =>
            Monitor.ReadAvailable(new MemoryStream(Encoding.UTF8.GetBytes(data)), initial);

        internal void Read(string message, bool initial = false) => ReadRaw($"{localTime}|application|{message}", initial);

        internal void Write(string message, bool initial = false, object? source = null, string? timestamp = null) =>
            Watcher.GameWatcher_NewLogData(source ?? Monitor, new()
            {
                Type = GameLogType.Application, InitialRead = initial,
                Data = $"{timestamp ?? localTime}|application|{message}\n"
            });

        internal void Create(string id, bool initial = false, object? source = null) =>
            Write($"TRACE-NetworkGameCreate profileStatus Location: location-customs, RaidMode: Online, shortId: {id}", initial, source);

        public void Dispose()
        {
            GameWatcher.CurrentProfile = previous;
            TarkovDev.PublishApiData(previousData);
        }
    }

    [Fact]
    public async Task MatchSoundHasPriorityAndEligibilityIsCheckedAgain()
    {
        var alert = new GoonsAlert();
        var match = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool enabled = true;
        var played = new List<string>();
        Task Play(string key, Func<bool> canStart)
        {
            if (canStart()) played.Add(key);
            return Task.CompletedTask;
        }

        var pending = alert.PlayAfterMatchAsync(match.Task, () => enabled, Play);
        Assert.Empty(played);
        enabled = false;
        match.SetResult();
        await pending;
        Assert.Empty(played);

        enabled = true;
        await alert.PlayAfterMatchAsync(match.Task, () => enabled, Play);
        Assert.Equal(["goons_alert"], played);
    }

    [Fact]
    public async Task CancellationSuppressesPendingAndAlreadyDispatchedSounds()
    {
        var alert = new GoonsAlert();
        var match = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = alert.PlayAfterMatchAsync(match.Task, () => true,
            (_, _) => throw new InvalidOperationException("Cancelled alert reached audio output."));
        alert.Cancel(null, EventArgs.Empty);
        match.SetResult();
        await pending;

        await alert.PlayAfterMatchAsync(Task.CompletedTask, () => true, (_, canStart) =>
        {
            Assert.True(canStart());
            alert.Cancel(null, EventArgs.Empty);
            Assert.False(canStart());
            return Task.CompletedTask;
        });
    }

    [Fact]
    public async Task LongMatchSoundDoesNotCauseLateAlert()
    {
        var match = new TaskCompletionSource();
        await new GoonsAlert().PlayAfterMatchAsync(match.Task, () => true,
            (_, _) => throw new InvalidOperationException("Match sound is still playing."));
        match.SetResult();
    }

    [Fact]
    public void EmbeddedVoiceAlertAndBothLabelsResolve()
    {
        using var stream = new MemoryStream(Properties.Resources.goons_alert);
        using var reader = new NAudio.Wave.Mp3FileReader(stream);
        Assert.InRange(reader.TotalTime.TotalSeconds, 3.0, 4.0);
        foreach (var culture in new[] { "en", "zh-CN" })
        {
            var label = Properties.Strings.ResourceManager.GetString("GoonsAudioNotification", CultureInfo.GetCultureInfo(culture));
            Assert.Equal(culture == "en" ? "Goons alert on raid entry" : "Goons 进图提示音", label);
        }
    }
}
