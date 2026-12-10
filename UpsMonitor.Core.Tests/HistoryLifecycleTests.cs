using System.Text.RegularExpressions;
using System.Xml.Linq;
using UpsMonitor.App;
using UpsMonitor.Core;
using static HistoryViewModelTests;

internal static class HistoryLifecycleTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 19, 12, 0, 0, TimeSpan.FromHours(9));
    private static UpsSnapshot Snapshot => new() { Device = Device, Timestamp = Now };
    private static TelemetryHistoryResult Result(DateTimeOffset from, DateTimeOffset to, int value = 1) => new()
    {
        From = from, To = to, Metrics = new Dictionary<TelemetryMetric, TelemetryMetricHistory>(),
        BatteryHealth = [], Events = [], StateChanges = [], SourceSampleCount = value,
        Summary = new() { MinInputVoltage = value, AvgInputVoltage = value, MaxInputVoltage = value, TotalEnergyKwh = value },
    };
    private static EnergyReportItem Row(int i = 1) => new(EnergyReportPeriod.Day, Now.AddDays(-1), Now, i, i * 30, i, i, 0);
    private static HistoryQueries Queries() => new()
    {
        History = (_, from, to, _, _) => Task.FromResult(Result(from, to)),
        Statistics = _ => Task.FromResult(new TelemetryDatabaseStatistics { SampleCount = 1, RawValueCount = 1, EventCount = 0 }),
        Energy = (_, _, _, _, _, _) => Task.FromResult<IReadOnlyList<EnergyReportItem>>([Row()]),
        Trouble = (_, _, _, _, _, _) => Task.FromResult(new PowerTroubleSummary { TroubleEvents = [] }),
    };

    public static void ActivationLanguageAndSnapshots()
    {
        var now = Now;
        var calls = new List<(DateTimeOffset From, DateTimeOffset To)>();
        var energyCalls = new List<(DateTimeOffset From, EnergyReportPeriod Period)>();
        var queries = Queries() with
        {
            History = (device, from, to, metrics, _) =>
            {
                Check(device == UpsDeviceIdentity.Create(Device) && metrics.Count == Enum.GetValues<TelemetryMetric>().Length, "device and metrics");
                calls.Add((from, to)); return Task.FromResult(Result(from, to));
            },
            Energy = (_, from, _, period, _, _) =>
            { energyCalls.Add((from, period)); return Task.FromResult<IReadOnlyList<EnergyReportItem>>([]); },
        };
        using var vm = new HistoryViewModel(queries, new(), e => throw e, () => now);
        vm.SetActive(true); Check(calls.Count == 0, "no snapshot");
        vm.SetActive(false); vm.SetSnapshot(Snapshot); vm.RefreshForSnapshot(); vm.RefreshLanguage();
        Check(calls.Count == 0, "hidden snapshot and hidden language do not query");
        vm.SetActive(true); Check(calls.Count == 1 && calls[0] == (now.AddHours(-1), now), "active initial query");
        vm.SetActive(false); now = now.AddTicks(TimeSpan.FromSeconds(5).Ticks - 1); vm.SetActive(true);
        Check(calls.Count == 1, "five second throttle");
        vm.SetActive(false); now = now.AddTicks(1); vm.SetActive(true); Check(calls.Count == 2, "re-entry at five seconds");
        vm.SetSnapshot(Snapshot with { Timestamp = now.AddSeconds(9) }); vm.RefreshForSnapshot();
        Check(calls.Count == 2, "snapshot interval below ten seconds");
        now = now.AddSeconds(10); vm.SetSnapshot(Snapshot with { Timestamp = now }); vm.RefreshForSnapshot();
        Check(calls.Count == 3, "snapshot refresh at ten seconds");
        vm.RefreshLanguage(); Check(calls.Count == 4, "language bypasses throttle");
        vm.IsEnergyReportMonth = true;
        Check(calls.Count == 5 && energyCalls[^1] == (new DateTimeOffset(now.Year, now.Month, 1, 0, 0, 0, now.Offset).AddMonths(-11), EnergyReportPeriod.Month), "monthly active switch");
        vm.IsEnergyReportDay = true;
        Check(calls.Count == 6 && energyCalls[^1] == (new DateTimeOffset(now.Year, now.Month, now.Day, 0, 0, 0, now.Offset).AddDays(-29), EnergyReportPeriod.Day), "daily active switch");
        vm.SetActive(false); vm.IsEnergyReportMonth = true; Check(calls.Count == 6, "hidden granularity change does not query");
        vm.SelectedHistoryRange = vm.HistoryRangeOptions[4];
        Check(calls.Count == 7 && calls[^1].From == now.AddDays(-30), "explicit range change bypasses active test as before");
        vm.RefreshHistoryCommand.Execute(null); Check(calls.Count == 8, "manual refresh");
    }

    public static void RecoveryRefreshesActiveHistory()
    {
        var ranges = new List<DateTimeOffset>();
        var queries = Queries() with
        {
            History = (_, from, to, _, _) =>
            {
                ranges.Add(from);
                return Task.FromResult(Result(from, to));
            },
        };
        using var vm = new HistoryViewModel(queries, new(), e => throw e, () => Now);
        vm.SelectedHistoryRange = vm.HistoryRangeOptions[4];
        vm.SetSnapshot(Snapshot);
        vm.RefreshAfterStorageRecovery();
        Check(ranges.Count == 0, "a hidden History view should not reload.");
        vm.SetActive(true);
        vm.RefreshAfterStorageRecovery();
        Check(ranges.SequenceEqual([Now.AddDays(-30), Now.AddDays(-30)]), "recovery reloads the selected range without a language change.");
        Check(ReferenceEquals(vm.SelectedHistoryRange, vm.HistoryRangeOptions[4]), "recovery preserves the selected range.");
    }

    // 設定タブで言語を切り替えて 5 秒以内に履歴へ戻ると、以前は次の定期更新まで旧言語の凡例と要約が残った。
    public static void HiddenLanguageSwitchRelocalizesOnReturn()
    {
        var now = Now;
        var calls = 0;
        var queries = Queries() with
        {
            History = (_, from, to, _, _) => { calls++; return Task.FromResult(Result(from, to)); },
            Trouble = (_, _, _, _, _, _) => Task.FromResult(new PowerTroubleSummary { TotalOutages = 2, VoltageSagCount = 1, TroubleEvents = [] }),
        };
        var language = LocalizationManager.Language;
        try
        {
            LocalizationManager.Language = "en-US";
            using var vm = new HistoryViewModel(queries, new(), e => throw e, () => now);
            vm.SetSnapshot(Snapshot);
            vm.SetActive(true);
            Check(calls == 1 && vm.VoltageHistory!.Series[0].DisplayName == "Input voltage", "english legend");
            Check(vm.PeriodOutageSummaryText.Contains(" times ") && vm.TroubleSummaryText.Contains("Sags: 1"), "english summaries");

            vm.SetActive(false);
            LocalizationManager.Language = "ja-JP";
            OnLanguageChanged(vm);
            Check(calls == 1, "hidden language switch does not query");
            Check(vm.VoltageHistory!.Series[0].DisplayName == "入力電圧" && vm.PeriodOutageSummaryText.Contains(" 回 ") &&
                vm.TroubleSummaryText.Contains("電圧低下(サグ): 1"), "legend and summaries are relocalized immediately without a query");

            now = now.AddSeconds(1);
            vm.SetActive(true);
            Check(calls == 2 && vm.VoltageHistory!.Series[0].DisplayName == "入力電圧" &&
                vm.VoltageHistory.Series[1].DisplayName == LocalizationManager.Get("HistorySeriesOutputVoltage"),
                "returning within the five second throttle reloads once in the new language");
            vm.SetActive(false); now = now.AddSeconds(1); vm.SetActive(true);
            vm.RefreshIfActive();
            Check(calls == 2, "throttle applies again and RefreshIfActive does not repeat the language reload");
        }
        finally { LocalizationManager.Language = language; }
    }

    // MainViewModel.OnLanguageChanged と同じ順序（RefreshLanguage → スナップショット再適用 → RefreshIfActive）。
    private static void OnLanguageChanged(HistoryViewModel vm)
    {
        vm.RefreshLanguage(refresh: false);
        vm.RefreshForSnapshot();
        vm.RefreshIfActive();
    }

    public static void ActiveLanguageSwitchQueriesOnce()
    {
        var now = Now;
        var tokens = new List<CancellationToken>();
        var queries = Queries() with
        {
            History = (_, from, to, _, token) => { tokens.Add(token); return Task.FromResult(Result(from, to)); },
        };
        var language = LocalizationManager.Language;
        try
        {
            LocalizationManager.Language = "en-US";
            using var vm = new HistoryViewModel(queries, new(), e => throw e, () => now);
            vm.SetSnapshot(Snapshot); vm.SetActive(true);
            Check(tokens.Count == 1, "initial query");
            // 定期取得の条件（10 秒）を満たすスナップショットが、言語の通知と同時に再適用される場合も1回だけ。
            now = now.AddSeconds(20); vm.SetSnapshot(Snapshot with { Timestamp = now });
            LocalizationManager.Language = "ja-JP"; OnLanguageChanged(vm);
            Check(tokens.Count == 2 && !tokens[1].IsCancellationRequested, "visible language switch queries exactly once");
            Check(vm.VoltageHistory!.Series[0].DisplayName == "入力電圧", "visible switch publishes the new language");
            vm.RefreshForSnapshot(); vm.RefreshIfActive();
            Check(tokens.Count == 2, "no follow-up duplicate after the language reload");
        }
        finally { LocalizationManager.Language = language; }
    }

    public static void SlowOrFailedReloadKeepsNewLanguage() => SlowOrFailedReloadKeepsNewLanguageAsync().GetAwaiter().GetResult();
    private static async Task SlowOrFailedReloadKeepsNewLanguageAsync()
    {
        var now = Now;
        var calls = 0;
        var pending = new TaskCompletionSource<TelemetryHistoryResult>();
        var queries = Queries() with
        {
            History = (_, from, to, _, _) => ++calls == 1 ? Task.FromResult(Result(from, to)) : pending.Task,
            Trouble = (_, _, _, _, _, _) => Task.FromResult(new PowerTroubleSummary { TotalOutages = 2, VoltageSagCount = 1, TroubleEvents = [] }),
        };
        var errors = new List<Exception>();
        var language = LocalizationManager.Language;
        try
        {
            LocalizationManager.Language = "en-US";
            using (var empty = new HistoryViewModel(queries, new(), e => throw e, () => now))
            {
                LocalizationManager.Language = "ja-JP"; empty.RefreshLanguage(refresh: false);
                Check(empty.VoltageHistory is null && empty.StateHistory is null && empty.PeriodOutageSummaryText == "-" &&
                    empty.PeriodVoltageSummaryText == "-" && empty.TroubleSummaryText == "-", "no data keeps the initial dashes");
                LocalizationManager.Language = "en-US";
            }

            using var vm = new HistoryViewModel(queries, new(), errors.Add, () => now);
            vm.SetSnapshot(Snapshot); vm.SetActive(true);
            Check(calls == 1 && vm.VoltageHistory!.Series[0].DisplayName == "Input voltage" && vm.StateHistory is not null, "english initial");

            vm.SetActive(false);
            LocalizationManager.Language = "ja-JP"; OnLanguageChanged(vm);
            now = now.AddSeconds(1); vm.SetActive(true);
            Check(calls == 2 && vm.IsHistoryLoading, "slow reload in flight");
            Check(vm.VoltageHistory!.Series[0].DisplayName == "入力電圧" &&
                vm.HealthHistory!.Series[0].DisplayName == LocalizationManager.Get("HistorySeriesVendorHealth") &&
                vm.FrequencyHistory!.ReferenceLines[0].DisplayName == LocalizationManager.Get("HistoryReference50Hz") &&
                vm.PeriodOutageSummaryText.Contains(" 回 ") && vm.TroubleSummaryText.Contains("電圧低下(サグ): 1"),
                "legend, reference lines and summaries are new while the reload is slow");

            pending.SetException(new IOException("synthetic failure"));
            await Task.Yield();
            Check(errors.Count == 1 && !vm.IsHistoryLoading, "failure reported");
            Check(vm.VoltageHistory!.Series[0].DisplayName == "入力電圧" && vm.TroubleSummaryText.Contains("電圧低下(サグ): 1"),
                "failed reload keeps the new language");
        }
        finally { LocalizationManager.Language = language; }
    }

    public static void PartialReloadKeepsGenerationsSeparate() => PartialReloadKeepsGenerationsSeparateAsync().GetAwaiter().GetResult();
    private static async Task PartialReloadKeepsGenerationsSeparateAsync()
    {
        var now = Now;
        var generation = 0;
        var errors = new List<Exception>();
        var queries = Queries() with
        {
            // 世代ごとに日英で名前が変わるイベントを持たせ、グラフと状態タイムラインのどちらの世代かをラベルで区別する。
            History = (_, from, to, _, _) =>
            {
                var type = ++generation == 1 ? UpsEventType.PowerLost : UpsEventType.PowerRestored;
                return Task.FromResult(Result(from, to, generation) with
                {
                    Events = [new UpsEvent(from.AddMinutes(1), type, "synthetic", UpsPowerState.Online, UpsPowerState.OnBattery)],
                });
            },
            Trouble = (_, _, _, _, _, _) => generation == 1
                ? Task.FromResult(new PowerTroubleSummary { TotalOutages = 1, TroubleEvents = [] })
                : Task.FromException<PowerTroubleSummary>(new IOException("synthetic trouble failure")),
        };
        var language = LocalizationManager.Language;
        try
        {
            LocalizationManager.Language = "en-US";
            using var vm = new HistoryViewModel(queries, new(), errors.Add, () => now);
            vm.SetSnapshot(Snapshot);
            await vm.RefreshHistoryAsync();
            var firstFrom = vm.StateHistory!.From;
            now = now.AddMinutes(1);
            await vm.RefreshHistoryAsync();
            Check(errors.Count == 1 && vm.VoltageHistory!.From == firstFrom.AddMinutes(1) && vm.StateHistory!.From == firstFrom &&
                vm.TroubleSummary!.TotalOutages == 1, "partial failure: charts are new, timeline and trouble stay from the first fetch");
            Check(vm.VoltageHistory!.Events[0].DisplayName == "Power restored" && vm.StateHistory!.Events[0].DisplayName == "Power lost",
                "english event labels of each generation");

            LocalizationManager.Language = "ja-JP"; vm.RefreshLanguage(refresh: false);
            Check(vm.VoltageHistory!.From == firstFrom.AddMinutes(1) && vm.VoltageHistory.Series[0].DisplayName == "入力電圧" &&
                vm.PeriodVoltageSummaryText.Contains("Min 2V") && vm.StateHistory!.From == firstFrom &&
                vm.TroubleSummaryText.StartsWith("1 回 "), "relocalizing keeps each displayed generation");
            Check(vm.VoltageHistory.Events[0].DisplayName == LocalizationManager.Get("EventPowerRestored") &&
                vm.StateHistory.Events[0].DisplayName == "停電" && vm.StateHistory.Events.Count == 1,
                "chart and state timeline event labels are relocalized from their own generation");
        }
        finally { LocalizationManager.Language = language; }
    }

    public static void RapidLanguageSwitchesLatestWins() => RapidLanguageSwitchesLatestWinsAsync().GetAwaiter().GetResult();
    private static async Task RapidLanguageSwitchesLatestWinsAsync()
    {
        var now = Now;
        var pending = new List<(TaskCompletionSource<TelemetryHistoryResult> Completion, DateTimeOffset From, DateTimeOffset To)>();
        var initial = true;
        var queries = Queries() with
        {
            History = (_, from, to, _, _) =>
            {
                if (initial) { initial = false; return Task.FromResult(Result(from, to)); }
                var completion = new TaskCompletionSource<TelemetryHistoryResult>();
                pending.Add((completion, from, to));
                return completion.Task;
            },
        };
        var errors = new List<Exception>();
        var language = LocalizationManager.Language;
        try
        {
            LocalizationManager.Language = "en-US";
            using var vm = new HistoryViewModel(queries, new(), errors.Add, () => now);
            vm.SetSnapshot(Snapshot); vm.SetActive(true);
            foreach (var (code, legend) in new[] { ("ja-JP", "入力電圧"), ("en-US", "Input voltage"), ("ja-JP", "入力電圧") })
            {
                LocalizationManager.Language = code; OnLanguageChanged(vm);
                Check(vm.VoltageHistory!.Series[0].DisplayName == legend, "immediate legend " + code);
            }
            Check(pending.Count == 3, "one request per switch");
            pending[2].Completion.SetResult(Result(pending[2].From, pending[2].To, 3));
            await Task.Yield();
            pending[0].Completion.SetResult(Result(pending[0].From, pending[0].To, 1));
            pending[1].Completion.SetResult(Result(pending[1].From, pending[1].To, 2));
            await Task.Yield();
            Check(errors.Count == 0 && !vm.IsHistoryLoading && vm.VoltageHistory!.Series[0].DisplayName == "入力電圧" &&
                vm.PeriodVoltageSummaryText.Contains("Min 3V"), "only the latest request is published");
        }
        finally { LocalizationManager.Language = language; }
    }

    public static void MainNavigationAutomationNames()
    {
        // TabItem の見出しは StackPanel なので、名前を明示しないと UIA 名が TabItem.ToString() になる。
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../.."));
        XNamespace presentation = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        var window = XDocument.Load(Path.Combine(root, "UpsMonitor.App/MainWindow.xaml"));
        var navigation = window.Descendants(presentation + "TabControl")
            .Single(e => (string?)e.Attribute("Style") == "{StaticResource MainNavigationStyle}");
        var tabs = navigation.Elements(presentation + "TabItem").ToArray();
        Check(tabs.Length == 8, "eight main navigation tabs");
        var names = tabs.Select(tab => Regex.Match((string?)tab.Attribute("AutomationProperties.Name") ?? "", @"^\{DynamicResource (\w+)\}$").Groups[1].Value).ToArray();
        Check(names.SequenceEqual(["Dashboard", "History", "Ups", "Analytics", "Devices", "Actions", "Logs", "Settings"]),
            "every main tab has its localized automation name");
        foreach (var language in new[] { "ja-JP", "en-US" })
        {
            var resources = XDocument.Load(Path.Combine(root, "UpsMonitor.App/Resources", $"Strings.{language}.xaml"))
                .Root!.Elements().Select(e => e.Attribute(XName.Get("Key", "http://schemas.microsoft.com/winfx/2006/xaml"))?.Value).ToHashSet();
            foreach (var name in names) Check(resources.Contains(name), $"automation name key exists {language} {name}");
        }
    }

    public static void LatestWinsEveryAwait() => LatestWinsEveryAwaitAsync().GetAwaiter().GetResult();
    private static async Task LatestWinsEveryAwaitAsync()
    {
        foreach (var stage in new[] { "history", "statistics", "energy", "trouble" })
        {
            var pending = new TaskCompletionSource();
            var oldToken = default(CancellationToken);
            var errors = new List<Exception>();
            var ids = new Dictionary<CancellationToken, int>();
            async Task Wait(string current, CancellationToken token)
            { if (stage == current && ids[token] == 1) { oldToken = token; await pending.Task; } }
            var baseline = Queries();
            var queries = baseline with
            {
                History = async (_, from, to, _, token) => { ids[token] = ids.Count + 1; await Wait("history", token); return Result(from, to, ids[token]); },
                Statistics = async token => { await Wait("statistics", token); return await baseline.Statistics(token); },
                Energy = async (_, _, _, _, _, token) => { await Wait("energy", token); return new[] { Row(ids[token]) }; },
                Trouble = async (_, _, _, _, _, token) => { await Wait("trouble", token); return new PowerTroubleSummary { TotalOutages = ids[token], TroubleEvents = [] }; },
            };
            using var vm = new HistoryViewModel(queries, new(), errors.Add);
            vm.SetSnapshot(Snapshot);
            var old = vm.RefreshHistoryAsync();
            await vm.RefreshHistoryAsync();
            Check(oldToken.IsCancellationRequested, "new request cancels old " + stage);
            var voltage = vm.VoltageHistory;
            var reports = vm.EnergyReports;
            var trouble = vm.TroubleSummary;
            var status = vm.HistoryStatus;
            pending.SetResult(); await old;
            Check(ReferenceEquals(voltage, vm.VoltageHistory) && ReferenceEquals(reports, vm.EnergyReports) &&
                ReferenceEquals(trouble, vm.TroubleSummary) && status == vm.HistoryStatus && !vm.IsHistoryLoading && errors.Count == 0,
                "late completion must not publish at " + stage);
        }
    }

    public static void ReportNotificationsAndCosts() => ReportNotificationsAndCostsAsync().GetAwaiter().GetResult();
    private static async Task ReportNotificationsAndCostsAsync()
    {
        IReadOnlyList<EnergyReportItem> rows = [Row()];
        var config = new UpsMonitor.Infrastructure.AppConfiguration();
        config.Monitoring.ElectricityRatePerKwh = 30;
        var queries = Queries() with { Energy = (_, _, _, _, _, _) => Task.FromResult(rows) };
        using var vm = new HistoryViewModel(queries, config, e => throw e);
        vm.SetSnapshot(Snapshot);
        var changes = 0;
        vm.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(vm.EnergyReports)) changes++; };
        await vm.RefreshHistoryAsync();
        Check(changes == 1, "changed rows notify once");
        var original = vm.EnergyReports;
        rows = rows.Select(r => r with { }).ToArray();
        await vm.RefreshHistoryAsync();
        Check(changes == 1 && ReferenceEquals(original, vm.EnergyReports), "equal rows preserve identity without notification");
        rows = Enumerable.Range(0, 30).Select(i => Row(i) with { PeriodStart = Now.AddDays(-i) }).ToArray();
        await vm.RefreshHistoryAsync(); Check(changes == 2 && vm.EnergyReports.Count == 30, "thirty rows one notification");
        rows = Enumerable.Range(0, 12).Select(i => Row(i) with { Period = EnergyReportPeriod.Month, PeriodStart = Now.AddMonths(-i) }).ToArray();
        vm.IsEnergyReportMonth = true; await vm.RefreshHistoryAsync();
        Check(changes == 3 && vm.EnergyReports.Count == 12, "monthly rows one notification");
        config.Monitoring.ElectricityRatePerKwh = 40; vm.RefreshPeriodCost();
        Check(vm.PeriodCostSummaryText == UiTextFormatting.PeriodCost(40, 40), "edited rate updates displayed cost without saving");
        var language = LocalizationManager.Language;
        try
        {
            LocalizationManager.Language = "ja-JP"; vm.RefreshLanguage(refresh: false); await vm.RefreshHistoryAsync();
            Check(changes == 3 && vm.IsEnergyReportMonth, "language does not replace equal report rows or reset granularity");
        }
        finally { LocalizationManager.Language = language; }
    }

    public static void ChartProjectionsAndHealthFallback() => ChartProjectionsAndHealthFallbackAsync().GetAwaiter().GetResult();
    private static async Task ChartProjectionsAndHealthFallbackAsync()
    {
        var from = Now.AddHours(-4);
        var times = new[] { from, from.AddMinutes(30), Now };
        static TelemetryHistoryPoint Point(DateTimeOffset time, double value) => new(time, value, value, value, value);
        var health = new BatteryHealthObservation
        {
            DeviceId = UpsDeviceIdentity.Create(Device), Timestamp = from, HealthPercent = 70, RelativePerformancePercent = 80,
            Status = BatteryHealthStatus.Unknown, Method = BatteryHealthMethod.None,
            Confidence = BatteryHealthConfidence.Unknown, VendorCategory = VendorBatteryHealthCategory.Unknown,
            ReplacementStatus = BatteryReplacementStatus.Unknown,
        };
        var result = Result(from, Now) with
        {
            Metrics = new Dictionary<TelemetryMetric, TelemetryMetricHistory>
            {
                [TelemetryMetric.ActivePowerWatts] = new(TelemetryMetric.ActivePowerWatts, times.Select((time, i) => Point(time, i == 1 ? 300 : 100)).ToArray()),
                [TelemetryMetric.ApparentPowerVoltAmperes] = new(TelemetryMetric.ApparentPowerVoltAmperes, times.Select((time, i) => Point(time, i == 0 ? 200 : i == 1 ? 150 : 0)).ToArray()),
            },
            BatteryHealth = [health],
            CumulativeEnergyKwh = [Point(from, 0.02), Point(Now, 0.05)],
        };
        var queries = Queries() with { History = (_, _, _, _, _) => Task.FromResult(result) };
        using var vm = new HistoryViewModel(queries, new(), e => throw e);
        vm.SetSnapshot(Snapshot with { LowVoltageTransfer = 90, HighVoltageTransfer = 110, ConfigActivePower = 400,
            WarningCapacityLimit = 20, RemainingCapacityLimit = 10 });
        await vm.RefreshHistoryAsync();
        Check(vm.HealthHistory!.Series[0].Points.Single().Average == 70 && vm.HealthHistory.Series[1].Points.Single().Average == 80, "raw health fallback");
        Check(vm.PowerFactorHistory!.Series.Single().Points.Select(x => x.Average).SequenceEqual(new double[] { 50, 100 }), "power factor clamp and invalid VA omission");
        Check(vm.EnergyHistory!.Series.Single().Points.Select(x => x.Average).SequenceEqual(new double[] { 0.02, 0.05 }), "energy chart shows the observed cumulative series, not a re-integration of downsampled power");
        Check(vm.EnergyHistory.Series.Single().IsStep && vm.EnergyHistory.ValueFormat == "0.####", "cumulative energy is a step series with fine value format");
        Check(vm.PowerHistory!.Series.All(x => !x.IsStep) && vm.VoltageHistory!.Series.All(x => !x.IsStep), "other charts keep line drawing");
        // ツールチップ: 階段（累積）は 12 時と 18 時の観測の間の 16 時で、18 時ではなく 12 時の値を指す。他の系列は最近傍のまま。
        var noon = Now.Date.AddHours(12); var noonTime = new DateTimeOffset(noon, Now.Offset);
        var stepSeries = new HistoryChartSeries("e", "#000000", [Point(noonTime, 0.02), Point(noonTime.AddHours(6), 0.05)], IsStep: true);
        var lineSeries = stepSeries with { IsStep = false };
        Check(HistoryChartLookup.Find(stepSeries, noonTime.AddHours(4))!.Average == 0.02, "step tooltip uses the point at or before the cursor");
        Check(HistoryChartLookup.Find(stepSeries, noonTime.AddHours(6))!.Average == 0.05 && HistoryChartLookup.Find(stepSeries, noonTime)!.Average == 0.02, "step tooltip includes the same instant");
        Check(HistoryChartLookup.Find(stepSeries, noonTime.AddHours(5))!.Average == 0.02 && HistoryChartLookup.Find(stepSeries, noonTime.AddHours(24))!.Average == 0.05, "step tooltip holds the last value");
        Check(HistoryChartLookup.Find(stepSeries, noonTime.AddTicks(-1)) is null, "step tooltip has no value before the first point");
        Check(HistoryChartLookup.Find(lineSeries, noonTime.AddHours(1))!.Average == 0.02 && HistoryChartLookup.Find(lineSeries, noonTime.AddHours(4))!.Average == 0.05, "line series keeps nearest-point tooltip");
        // 1 W を 1 分観測した約 0.0000167 kWh は、ツールチップで 0 にならない。
        Check(vm.EnergyHistory.TooltipValueFormatter!(1.0 / 60000.0) == "<0.001" && vm.EnergyHistory.TooltipValueFormatter(0.002) == "0.002", "tooltip keeps tiny positive energy visible");
        // 閾値の「<0.001」も同じカルチャーで書式化する。
        var german = System.Globalization.CultureInfo.GetCultureInfo("de-DE");
        Check(UiTextFormatting.Amount(0.0004, german) == "<0,001" && UiTextFormatting.Amount(0.002, german) == "0,002" && UiTextFormatting.Amount(1.234, german) == "1,23", "amount threshold uses the same culture");
        Check(UiTextFormatting.Amount(0.0004, System.Globalization.CultureInfo.InvariantCulture) == "<0.001", "invariant threshold");
        // 小さな電力量は 0 と表示しない（日英で同じ書式）。
        foreach (var lang in new[] { "ja-JP", "en-US" })
        {
            LocalizationManager.Language = lang;
            Check(UiTextFormatting.Amount(0.002) == "0.002" && UiTextFormatting.Amount(0.0004) == "<0.001" && UiTextFormatting.Amount(0) == "0"
                && UiTextFormatting.Amount(0.5) == "0.500" && UiTextFormatting.Amount(1.234) == "1.23" && UiTextFormatting.Amount(12) == "12", "small amounts keep three digits " + lang);
        }

        var tinyVm = new HistoryViewModel(Queries() with { History = (_, from, to, _, _) => Task.FromResult(Result(from, to) with
            { Summary = new() { TotalEnergyKwh = 0.002 } }) }, new(), e => throw e);
        tinyVm.SetSnapshot(Snapshot); await tinyVm.RefreshHistoryAsync();
        Check(tinyVm.PeriodEnergySummaryText == "0.002 kWh" && tinyVm.PeriodCo2SummaryText == "0.001 kg-CO₂", "tiny energy and CO2 are not shown as zero: " + tinyVm.PeriodCo2SummaryText);
        tinyVm.Dispose();
        // 要約の電力量行は日英のリソースから作り、最低バッテリー残量が無いときは付けない（0% と誤表示しない）。
        var language = LocalizationManager.Language;
        try
        {
            foreach (var (lang, expected) in new[] { ("en-US", "0.050 kWh  (Min battery 42.5%)"), ("ja-JP", "0.050 kWh  (最低バッテリー 42.5%)") })
            {
                LocalizationManager.Language = lang;
                var energyVm = new HistoryViewModel(Queries() with { History = (_, from, to, _, _) => Task.FromResult(Result(from, to) with
                    { Summary = new() { TotalEnergyKwh = 0.05, MinBatteryPercent = 42.5 } }) }, new(), e => throw e);
                energyVm.SetSnapshot(Snapshot); await energyVm.RefreshHistoryAsync();
                Check(energyVm.PeriodEnergySummaryText == expected && !energyVm.PeriodEnergySummaryText.Contains("Min Bat"), $"energy summary {lang}: {energyVm.PeriodEnergySummaryText}");
                var otherLang = lang == "en-US" ? "ja-JP" : "en-US";
                LocalizationManager.Language = otherLang; energyVm.RefreshLanguage(refresh: false);
                Check(energyVm.PeriodEnergySummaryText.Contains(otherLang == "en-US" ? "Min battery" : "最低バッテリー"), "energy summary rebuilt from held summary on language switch");
                energyVm.Dispose();
            }

            var noBattery = new HistoryViewModel(Queries() with { History = (_, from, to, _, _) => Task.FromResult(Result(from, to) with
                { Summary = new() { TotalEnergyKwh = 0.05 } }) }, new(), e => throw e);
            noBattery.SetSnapshot(Snapshot); await noBattery.RefreshHistoryAsync();
            Check(noBattery.PeriodEnergySummaryText == "0.050 kWh", "no minimum battery omitted");
            noBattery.Dispose();
        }
        finally { LocalizationManager.Language = language; }
        Check(vm.VoltageHistory!.ReferenceLines.Select(x => x.Value).SequenceEqual(new double[] { 90, 110 }) &&
            vm.PowerHistory!.ReferenceLines.Single().Value == 400 && vm.BatteryChargeHistory!.ReferenceLines.Count == 2, "snapshot reference lines");
        Check(vm.FrequencyEmptyText == LocalizationManager.Get("SensorUnsupported"), "missing sensor hint");
        vm.SetSnapshot(Snapshot with { Frequency = 50 });
        Check(vm.FrequencyEmptyText == LocalizationManager.Get("HistoryNoData"), "supported sensor hint");
    }

    public static void FailureCancellationDisposal() => FailureCancellationDisposalAsync().GetAwaiter().GetResult();
    private static async Task FailureCancellationDisposalAsync()
    {
        var requests = new List<(TaskCompletionSource<TelemetryHistoryResult> Completion, CancellationToken Token)>();
        var errors = new List<Exception>();
        var queries = Queries() with { History = (_, _, _, _, token) =>
        { var completion = new TaskCompletionSource<TelemetryHistoryResult>(); requests.Add((completion, token)); return completion.Task; } };
        using var vm = new HistoryViewModel(queries, new(), errors.Add);
        vm.SetSnapshot(Snapshot);
        var old = vm.RefreshHistoryAsync(); var current = vm.RefreshHistoryAsync();
        requests[0].Completion.SetException(new IOException("stale")); await old;
        Check(errors.Count == 0 && vm.IsHistoryLoading, "stale error ignored while current loads");
        requests[1].Completion.SetException(new IOException("synthetic failure")); await current;
        Check(errors.Count == 1 && errors[0].Message == vm.HistoryStatus && !vm.IsHistoryLoading, "current failure reported");
        old = vm.RefreshHistoryAsync(); current = vm.RefreshHistoryAsync();
        requests[2].Completion.SetCanceled(requests[2].Token); await old;
        Check(vm.IsHistoryLoading, "cooperative old cancellation leaves current loading");
        var notifications = 0; vm.PropertyChanged += (_, _) => notifications++;
        vm.Dispose(); Check(requests[3].Token.IsCancellationRequested, "dispose cancels current");
        requests[3].Completion.SetResult(Result(Now.AddHours(-1), Now)); await current;
        vm.SetActive(true); vm.RefreshLanguage(); vm.RefreshForSnapshot(); await vm.RefreshHistoryAsync(); vm.Dispose();
        Check(notifications == 0 && requests.Count == 4, "no late completion or query after disposal");
    }

    public static void BindingsAndMainIntegration()
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../.."));
        var xaml = File.ReadAllText(Path.Combine(root, "UpsMonitor.App/MainWindow.xaml"));
        foreach (var (prefix, type) in new[] { ("History", typeof(HistoryViewModel)), ("Exports", typeof(ExportViewModel)) })
        {
            var bindings = Regex.Matches(xaml, @"\{Binding " + prefix + @"\.([\w.]+)");
            Check(bindings.Count > 0, "nested binding found");
            foreach (Match binding in bindings)
            {
                var current = type;
                foreach (var segment in binding.Groups[1].Value.Split('.'))
                { var property = current.GetProperty(segment); Check(property is not null, "binding exists " + binding.Value); current = property!.PropertyType; }
            }
            foreach (var property in type.GetProperties())
                Check(!Regex.IsMatch(xaml, @"\{Binding " + property.Name + @"(?=[,}.])"), "no stale root binding " + property.Name);
        }
        var vmSources = File.ReadAllText(Path.Combine(root, "UpsMonitor.App/HistoryViewModel.cs")) +
            File.ReadAllText(Path.Combine(root, "UpsMonitor.App/ExportViewModel.cs"));
        foreach (var language in new[] { "ja-JP", "en-US" })
        {
            var resources = System.Xml.Linq.XDocument.Load(Path.Combine(root, "UpsMonitor.App/Resources", $"Strings.{language}.xaml"))
                .Root!.Elements().Select(e => e.Attribute(System.Xml.Linq.XName.Get("Key", "http://schemas.microsoft.com/winfx/2006/xaml"))?.Value).ToHashSet();
            foreach (Match key in Regex.Matches(vmSources, "\"((?:History|Export|Event|Sensor|Times|Sag|Surge)\\w+)\""))
                Check(resources.Contains(key.Groups[1].Value), "localized key exists " + key.Groups[1].Value);
        }
        var source = File.ReadAllText(Path.Combine(root, "UpsMonitor.App/MainViewModel.cs"));
        Check(source.Contains("index is DashboardIndex or HistoryIndex"), "Dashboard and History both target History");
        Check(source.Contains("History.SetActive(value && IsHistoryRefreshTarget(_selectedNavigationIndex))") &&
            source.Contains("History.SetActive(_isWindowVisible && IsHistoryRefreshTarget(value))"), "visible/selected routing integration");
        Check(source.Contains("History.SetSnapshot(snapshot)") && source.Contains("History.RefreshForSnapshot()") && source.Contains("History.Dispose()"), "snapshot and lifecycle integration");
        var document = System.Xml.Linq.XDocument.Parse(xaml);
        var grid = document.Descendants().Single(e => e.Name.LocalName == "DataGrid" && e.Attribute("ItemsSource")?.Value == "{Binding History.EnergyReports}");
        Check(grid.Attribute("IsReadOnly")?.Value == "True" && grid.Attribute("SelectedItem") is null, "report has no bound selection or editing workflow");
    }
}
