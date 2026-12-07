using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using MongoDB.Driver;
using ScottPlot;
using ScottPlot.Plottables;
using ScottPlot.Plottables.Interactive;
using SysPwrMon.Models;
using SysPwrMon.Services;

namespace SysPwrMon.Pages;

/// MongoDB history view: loads the requested local-time window of
/// PowerSample docs, plots total power on a ScottPlot line graph, and
/// summarizes the visible range and the user's draggable selection band
/// (energy, average power, and cost from the $/kWh tiers).
///
/// Threading contract (WinUI): the Mongo query runs on a pool thread and
/// returns plain immutable arrays (DTOs); the plot and the header are
/// touched only on the UI thread, so INPC-style updates never fire off
/// the UI thread (the 0x8001010E failure mode).
public sealed partial class HistoryPage : Page
{
    // 1 Hz sampling ⇒ the default window (requirement) is ~259,000
    // samples; capping the fetch keeps a very long window from OOMing
    // the page. The cap is hit only if the user asks for an absurd
    // window.
    private const int MaxSamples = 500_000;

    // Read failure is acceptable here (this page is display-only; the
    // sink keeps logging regardless) — hard timeout + a friendly message
    // instead of an unhandled exception.
    private static readonly TimeSpan QueryTimeout = TimeSpan.FromSeconds(60);

    // A sample past the end of a range has no next neighbor to measure
    // the gap from — count it as one sample-second (1 Hz).
    private static readonly TimeSpan LastSampleSpan = TimeSpan.FromSeconds(1);

    // Requirement: default to the last 72 hours.
    private static readonly TimeSpan DefaultWindow = TimeSpan.FromHours(72);

    private static readonly Color AccentBlue = Color.FromHex("#4FC3F7");
    private static readonly Color AccentAmber = Color.FromHex("#FFB74D");

    private const string NoRateText = "— (no rates saved)";

    private readonly ISettingsStore _store;

    // Data, UI-thread-owned, replaced wholesale per load:
    // x = local wall-clock time as ToOADate (ScottPlot's date axis),
    // y = watts (null samples excluded).
    private double[] _xs = [];
    private double[] _ys = [];

    private List<EnergyRateTier> _tiers = [];

    private InteractiveHorizontalSpan? _span;
    private bool _dataLoaded;

    // Cache of the last view/selection actually applied: RenderFinished
    // fires on every render, including renders where nothing moved —
    // re-scanning 250k samples on a no-op render is wasted work.
    private double _lastViewLeft = double.NegativeInfinity;
    private double _lastViewRight = double.NegativeInfinity;
    private double _lastSelectionLeft = double.NegativeInfinity;
    private double _lastSelectionRight = double.NegativeInfinity;

    // Last values written back to the range pickers (autoscale mode):
    // setting SelectedDate on a render where the view didn't move would
    // just needlessly dirty the pickers.
    private DateTime _lastSyncedStart = DateTime.MinValue;
    private DateTime _lastSyncedEnd = DateTime.MinValue;

    // WinUI's DatePicker has no IsFocused property either — track it via
    // events so the autoscale sync never stomps a date the user is
    // mid-picking.
    private bool _startPickerFocused;
    private bool _endPickerFocused;

    // Guards programmatic SelectedDate writes (OnNavigatedTo, autoscale
    // sync): SelectedDateChanged would otherwise auto-load on every
    // render-synced view update while "Continuously autoscale" is on.
    private bool _pickerLoadSuppressed;

    // Set at the END of the constructor: XAML events fire mid-
    // InitializeComponent — the checkbox's IsChecked="True" fires
    // OnAutoscaleToggled before PlotControl (later in the tree) exists.
    private bool _pageReady;

    public HistoryPage()
    {
        InitializeComponent();

        var app = Application.Current;
        if (app is not App sysPwrMonApp)
            throw new InvalidOperationException("Expected the SysPwrMon application instance.");

        _store = sysPwrMonApp.SettingsStore;

        StartPicker.GotFocus += (s, e) => _startPickerFocused = true;
        StartPicker.LostFocus += (s, e) => _startPickerFocused = false;
        EndPicker.GotFocus += (s, e) => _endPickerFocused = true;
        EndPicker.LostFocus += (s, e) => _endPickerFocused = false;

        // Picking a date loads immediately — the Load button stays as the
        // explicit re-run/default path. (WinAppSDK 2.7.0's DatePicker has no
        // SelectionChanged — compiler-verified; SelectedDateChanged is the
        // real event.)
        StartPicker.SelectedDateChanged += OnPickerSelectionChanged;
        EndPicker.SelectedDateChanged += OnPickerSelectionChanged;

        // Wire the plot once: the control creates its own Plot instance;
        // the property is read-only, so there is nothing to guard.
        var plot = PlotControl.Plot;
        plot.Axes.DateTimeTicksBottom();
        plot.Axes.ContinuouslyAutoscale = AutoscaleCheckBox.IsChecked == true;
        plot.RenderManager.RenderFinished += OnRenderFinished;

        // The plot owns the mouse wheel (wheel = zoom): mark the event
        // handled so it doesn't bubble to the page's ScrollViewer and
        // scroll the page mid-zoom. WinUIPlot processes the wheel itself
        // but leaves Handled false, so without this both happen at once.
        PlotControl.PointerWheelChanged += (_, e) => e.Handled = true;

        _pageReady = true;
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        // The registry is the source of truth (Settings-page convention):
        // re-read settings on every visit, and load the default 72-hour
        // window (requirement).
        var settings = _store.Load();
        LoadTiers(settings.EnergyRateJson);

        if (!settings.IsComplete)
        {
            ClearPlot();
            StatusTextBlock.Text = "MongoDB is not configured — set the connection on the Settings page, then reopen this page.";
            return;
        }

        // DatePickers are date-only, so the range unit is the day: the
        // loaded window spans from 00:00:00.00 on the start day through
        // 23:59:59.999 on the end day.
        var now = DateTime.Now;
        var start = now - DefaultWindow;
        _pickerLoadSuppressed = true;
        StartPicker.SelectedDate = start.Date;
        EndPicker.SelectedDate = now.Date;
        _pickerLoadSuppressed = false;
        _lastSyncedStart = DateTime.MinValue;
        _lastSyncedEnd = DateTime.MinValue;
        _ = LoadRangeAsync(start.Date, FullEndOfDay(now));
    }

    private async void OnLoadClicked(object sender, RoutedEventArgs e)
    {
        var (start, end) = ResolvedRange();
        await LoadRangeAsync(start, end);
    }

    // Requirement: picking a date should load it — no separate Load click.
    // SelectedDateChanged also fires for programmatic SelectedDate writes
    // (OnNavigatedTo, autoscale sync), so the guard suppresses those; a
    // load already in flight (LoadButton disabled) is skipped so quick
    // double-picks don't stack two Mongo queries on one plot. The args are
    // unused — we read SelectedDate directly — so the handler takes object
    // to stay independent of the args type's exact name.
    private void OnPickerSelectionChanged(object sender, object e)
    {
        if (_pickerLoadSuppressed || LoadButton.IsEnabled == false)
            return;

        var (start, end) = ResolvedRange();
        _ = LoadRangeAsync(start, end);
    }

    // The (start, end) window the pickers currently describe — one
    // source for both the Load button and selection changes.
    private (DateTime start, DateTime end) ResolvedRange()
    {
        var now = DateTime.Now;
        var start = StartPicker.SelectedDate?.Date ?? (now - DefaultWindow).Date;
        var end = EndPicker.SelectedDate?.Date ?? now.Date;
        return (start, FullEndOfDay(end));
    }

    private void OnAutoscaleToggled(object sender, RoutedEventArgs e)
    {
        // See _pageReady: the XAML IsChecked="True" fires this during
        // InitializeComponent, before PlotControl exists.
        if (!_pageReady)
            return;

        // The requirement's "Continuously Autoscale" feature: when on,
        // ScottPlot rescales the axes on every pan/zoom so the visible
        // window follows the data, and the pickers sync to it.
        PlotControl.Plot.Axes.ContinuouslyAutoscale = AutoscaleCheckBox.IsChecked == true;
    }

    private async Task LoadRangeAsync(DateTime startLocal, DateTime endLocal)
    {
        var settings = _store.Load();
        if (!settings.IsComplete)
        {
            StatusTextBlock.Text = "MongoDB is not configured — set the connection on the Settings page.";
            return;
        }
        if (endLocal <= startLocal)
        {
            StatusTextBlock.Text = "The end of the range must be after the start.";
            return;
        }

        LoadButton.IsEnabled = false;
        StatusTextBlock.Text = $"Loading from MongoDB… {startLocal:MMM dd, yyyy} → {endLocal:MMM dd, yyyy}";

        var (xs, ys, error) = await Task.Run(() =>
            QueryRange(settings, startLocal.ToUniversalTime(), endLocal.ToUniversalTime()));

        LoadButton.IsEnabled = true;

        if (error is not null)
        {
            StatusTextBlock.Text = error;
            ClearPlot();
            return;
        }

        if (xs.Length == 0)
        {
            StatusTextBlock.Text = $"No samples between {startLocal:MMM dd, yyyy} and {endLocal:MMM dd, yyyy}.";
            ClearPlot();
            return;
        }

        ApplyData(xs, ys);
        StatusTextBlock.Text = $"Loaded {ys.Length:N0} samples.";
    }

    // Query + map, on the pool thread. Fail-fast, and — critically —
    // never echo the Mongo URI (which may embed credentials) into the
    // status message: parse errors are reported generically; runtime
    // errors keep the driver's message (host/port, not credentials).
    private static (double[] Xs, double[] Ys, string? Error) QueryRange(AppSettings settings, DateTime startUtc, DateTime endUtc)
    {
        IMongoClient client;
        try
        {
            client = new MongoClient(new MongoUrl(settings.MongoUri));
        }
        catch
        {
            return ([], [], "The connection string in Settings is not a valid MongoDB URI.");
        }

        try
        {
            var collection = client.GetDatabase(settings.DatabaseName)
                .GetCollection<PowerSample>(settings.CollectionName);

            // The `&` operator composes filters (FilterDefinition has no
            // instance And in this driver version).
            var filter = Builders<PowerSample>.Filter.Gte(nameof(PowerSample.Timestamp), startUtc)
                & Builders<PowerSample>.Filter.Lte(nameof(PowerSample.Timestamp), endUtc);

            // Projection: only the two fields the page plots — 250k+ docs
            // × every GPU field would be orders of magnitude more than
            // this page needs.
            using var cts = new CancellationTokenSource(QueryTimeout);
            var docs = collection.Find(filter)
                .Project(p => new PowerSample { Timestamp = p.Timestamp, TotalPower = p.TotalPower })
                .SortBy(s => s.Timestamp)
                .Limit(MaxSamples)
                .ToListAsync(cts.Token)
                .GetAwaiter().GetResult();

            var (xs, ys) = MapDocs(docs);
            return (xs, ys, null);
        }
        catch (OperationCanceledException)
        {
            return ([], [], $"The query took longer than {QueryTimeout.TotalMinutes:0} minutes and was cancelled.");
        }
        catch (Exception ex)
        {
            return ([], [], $"Cannot connect to MongoDB: {ex.Message}");
        }
        finally
        {
            client.Dispose();
        }
    }

    // Docs → plot arrays, on the pool thread (plain data in, plain data
    // out). The DB stores UTC but the pickers, the rate tiers, and the
    // date axis are all local — so each doc is converted exactly once
    // here, not on every render. Null TotalPower means "no power
    // sensors" (PowerSample's own contract) → exclude, don't plot 0.
    private static (double[] Xs, double[] Ys) MapDocs(List<PowerSample> docs)
    {
        var xs = new double[docs.Count];
        var ys = new double[docs.Count];
        int n = 0;
        foreach (var doc in docs)
        {
            if (doc.TotalPower is not double watts)
                continue;
            xs[n] = doc.Timestamp.ToLocalTime().ToOADate();
            ys[n] = watts;
            n++;
        }

        return (xs[..n], ys[..n]);
    }

    private void ApplyData(double[] xs, double[] ys)
    {
        _xs = xs;
        _ys = ys;

        var plot = PlotControl.Plot;

        // Rebuild the series: SignalXY.Data is get-only in ScottPlot 5,
        // so the supported pattern is remove-and-re-add, not an
        // in-place data swap.
        RemovePlottablesOfType(plot, typeof(SignalXY));
        RemovePlottablesOfType(plot, typeof(FillY));
        RemovePlottablesOfType(plot, typeof(InteractiveHorizontalSpan));

        var fill = plot.Add.FillY(xs, ys, new double[xs.Length]);
        fill.FillStyle.Color = AccentBlue.WithAlpha(0.15f);

        var line = plot.Add.SignalXY(xs, ys);
        line.LineColor = AccentBlue;
        line.LineWidth = 1.5f;
        line.LegendText = "Total power (W)";

        // Draggable selection band (the requirement's "Axis Spans"):
        // starts covering the full loaded range so the selection section
        // always has something to report. ScottPlot 5's LineStyle/
        // FillStyle are read-only structs — style through the subfields.
        // ResizableHorizontalSpan (not the stock plottable) because the
        // stock 2px edge lines give no visual affordance for the native
        // 10px-radius edge hit zones — un-grabbable in practice. The
        // subclass draws grip bars at the edges; hit test stays the
        // vendor's. RemovePlottablesOfType below still catches it
        // (IsAssignableFrom on the base type).
        var span = new ResizableHorizontalSpan(xs[0], xs[^1]);
        plot.PlottableList.Add(span);
        span.LineStyle.Color = AccentAmber;
        span.LineStyle.Width = 1.5f;
        span.FillStyle.Color = AccentAmber.WithAlpha(0.08f);
        span.GripColor = AccentAmber;
        _span = span;

        // Explicit x window (the loaded range); bottom pinned at 0 —
        // power isn't negative — and the top sized from the data so the
        // autoscale baseline isn't fighting the initial view.
        var top = ys.Max() * 1.05;
        plot.Axes.SetLimits(xs[0] - 0.001, xs[^1] + 0.001, 0, Math.Max(10, top));

        _dataLoaded = true;
        _lastViewLeft = double.NegativeInfinity; // force first recompute
        _lastSelectionLeft = double.NegativeInfinity;
        PlotControl.Refresh();
    }

    // RenderFinished fires on every render — including renders where
    // nothing moved, and band drags that don't change axis limits — so
    // the band position is read from the plottable and no-op updates
    // are skipped.
    private void OnRenderFinished(object? sender, RenderDetails details)
    {
        if (!_dataLoaded || _span is null)
            return;

        var limits = details.AxisLimits;
        var selLeft = Math.Min(_span.X1, _span.X2);
        var selRight = Math.Max(_span.X1, _span.X2);

        if (limits.Left == _lastViewLeft
            && limits.Right == _lastViewRight
            && selLeft == _lastSelectionLeft
            && selRight == _lastSelectionRight)
            return;

        _lastViewLeft = limits.Left;
        _lastViewRight = limits.Right;
        _lastSelectionLeft = selLeft;
        _lastSelectionRight = selRight;

        UpdateHeader(limits.Left, limits.Right, selLeft, selRight);
        MaybeSyncPickers(limits.Left, limits.Right);
    }

    // Requirement: the date-range filter auto-updates from the current
    // view while "Continuously autoscale" is on. Never stomp a date the
    // user is mid-picking, and never write an identical value.
    private void MaybeSyncPickers(double left, double right)
    {
        if (AutoscaleCheckBox.IsChecked != true)
            return;
        if (_startPickerFocused || _endPickerFocused)
            return;

        var start = DateTime.FromOADate(left);
        var end = DateTime.FromOADate(right);
        if (start == _lastSyncedStart && end == _lastSyncedEnd)
            return;

        _lastSyncedStart = start;
        _lastSyncedEnd = end;
        _pickerLoadSuppressed = true;
        StartPicker.SelectedDate = start.Date;
        EndPicker.SelectedDate = end.Date;
        _pickerLoadSuppressed = false;
    }

    // --- range-picker helpers -----------------------------------------

    // A picked date covers that entire local day (00:00:00.00 →
    // 23:59:59.999) — the DatePicker has no time component, so the day
    // is the unit of the range.
    private static DateTime FullEndOfDay(DateTime day)
        => day.Date.AddDays(1).AddTicks(-1);

    private void UpdateHeader(double viewLeft, double viewRight, double selLeft, double selRight)
    {
        VisibleRangeText.Text = RangeText(DateTime.FromOADate(viewLeft), DateTime.FromOADate(viewRight));

        (var vLo, var vHi) = IndexRange(viewLeft, viewRight);
        if (vLo > vHi)
        {
            VisibleEnergyText.Text = "— (no data in view)";
            VisibleAvgPowerText.Text = "—";
            VisiblePeakPowerText.Text = "—";
            VisibleCostText.Text = NoRateText;
        }
        else
        {
            (var energyWh, var avgW, var peakW) = Stats(vLo, vHi);
            VisibleEnergyText.Text = EnergyText(energyWh);
            VisibleAvgPowerText.Text = PowerText(avgW);
            VisiblePeakPowerText.Text = PowerText(peakW);
            VisibleCostText.Text = CostText(vLo, vHi);
        }

        SelectionRangeText.Text = RangeText(DateTime.FromOADate(selLeft), DateTime.FromOADate(selRight));

        (var sLo, var sHi) = IndexRange(selLeft, selRight);
        if (sLo > sHi)
        {
            SelectionEnergyText.Text = "— (no data in selection)";
            SelectionAvgPowerText.Text = "—";
            SelectionCostText.Text = NoRateText;
        }
        else
        {
            (var selEnergyWh, var selAvgW, _) = Stats(sLo, sHi);
            SelectionEnergyText.Text = EnergyText(selEnergyWh);
            SelectionAvgPowerText.Text = PowerText(selAvgW);
            SelectionCostText.Text = CostText(sLo, sHi);
        }
    }

    // Binary search over sorted xs: lo = first index ≥ left, hi = last
    // index ≤ right. Keeps per-render cost O(log n) even at 250k samples.
    private (int Lo, int Hi) IndexRange(double left, double right)
        => (LowerBound(_xs, left), UpperBound(_xs, right) - 1);

    private static int LowerBound(double[] xs, double value)
    {
        int lo = 0;
        int hi = xs.Length;
        while (lo < hi)
        {
            int mid = (lo + hi) / 2;
            if (xs[mid] < value)
                lo = mid + 1;
            else
                hi = mid;
        }

        return lo;
    }

    private static int UpperBound(double[] xs, double value)
    {
        int lo = 0;
        int hi = xs.Length;
        while (lo < hi)
        {
            int mid = (lo + hi) / 2;
            if (xs[mid] <= value)
                lo = mid + 1;
            else
                hi = mid;
        }

        return lo;
    }

    // Energy over [lo..hi] = Σ watts_i × Δt_i, where Δt_i is the gap to
    // the next sample (or one sample-second past the end). Uses the real
    // gap, not an assumed 1 Hz, so the number stays honest if the log
    // ever runs sparse (missed ticks, logging pauses).
    private (double EnergyWh, double AvgW, double PeakW) Stats(int lo, int hi)
    {
        double joules = 0;
        double seconds = 0;
        double peak = 0;
        for (int i = lo; i <= hi; i++)
        {
            var dtDays = i < hi ? _xs[i + 1] - _xs[i] : LastSampleSpan.TotalDays;
            joules += _ys[i] * dtDays * 86_400.0;
            seconds += dtDays * 86_400.0;
            if (_ys[i] > peak)
                peak = _ys[i];
        }

        var avgW = seconds > 0 ? joules / seconds : 0;
        return (joules / 3600.0, avgW, peak); // J/3600 = Wh
    }

    // Cost over [lo..hi]: each sample is charged at the $/kWh tier that
    // covers its local wall-clock hour. Samples outside every tier are
    // excluded and noted — the page must never invent a price.
    private string CostText(int lo, int hi)
    {
        if (_tiers.Count == 0)
            return NoRateText;

        double wh = 0;
        double cost = 0;
        int uncovered = 0;
        for (int i = lo; i <= hi; i++)
        {
            var dtDays = i < hi ? _xs[i + 1] - _xs[i] : LastSampleSpan.TotalDays;
            var sampleWh = _ys[i] * dtDays * 86_400.0 / 3600.0;
            wh += sampleWh;
            var hour = DateTime.FromOADate(_xs[i]).TimeOfDay.TotalHours;
            var tier = TierAt(hour);
            if (tier is null)
            {
                uncovered++;
                continue;
            }
            // Wh → kWh: rates are $ PER kilowatt-hour, so charge on
            // kilowatt-hours — raw Wh × $/kWh would be 1000× too high.
            cost += sampleWh / 1000.0 * tier.PricePerKwh;
        }

        var text = $"${cost:0.00} for {wh / 1000:0.###} kWh";
        return uncovered > 0
            ? $"{text} ({uncovered:N0} samples outside tiers)"
            : text;
    }

    private EnergyRateTier? TierAt(double hour)
    {
        foreach (var tier in _tiers)
            if (tier.ContainsHour(hour))
                return tier;
        return null;
    }

    // --- display helpers -------------------------------------------------

    private static string RangeText(DateTime start, DateTime end)
    {
        var span = end - start;
        var duration = span.TotalDays >= 1
            ? $"{(int)span.TotalDays}d {span.Hours}h"
            : $"{span.Hours}h {span.Minutes:00}m";
        return $"{start:MMM dd, HH:mm} → {end:MMM dd, HH:mm} ({duration})";
    }

    // Requirement: total watts/kilowatts in the visible range — show
    // both units so the raw number is never hidden.
    private static string EnergyText(double wh)
        => $"{wh:0.#} Wh ({wh / 1000:0.###} kWh)";

    private static string PowerText(double watts)
        => $"{watts:0.#} W";

    // --- plot plumbing ---------------------------------------------------

    // PlottableList must not be mutated while enumerating: snapshot the
    // matches first, then remove them one by one.
    private static void RemovePlottablesOfType(Plot plot, Type type)
    {
        var toRemove = new List<IPlottable>();
        foreach (var plottable in plot.PlottableList)
            if (type.IsAssignableFrom(plottable.GetType()))
                toRemove.Add(plottable);
        foreach (var plottable in toRemove)
            plot.Remove(plottable);
    }

    // --- rate-tier editor --------------------------------------------------

    private void LoadTiers(string? json)
    {
        _tiers = [];
        if (!string.IsNullOrWhiteSpace(json))
        {
            try
            {
                _tiers = System.Text.Json.JsonSerializer.Deserialize<List<EnergyRateTier>>(json) ?? [];
            }
            catch (System.Text.Json.JsonException)
            {
                // Corrupt saved tiers are treated as "none" — the page
                // must work; the value is rewritten on the next
                // "Save rates".
            }
        }
        RebuildTierRows();
    }

    // Always offer at least one row: the flat whole-day rate
    // (requirement) is a single 00:00 → 24:00 row, and "Add tier" should
    // not be the only place one is seen.
    private void RebuildTierRows()
    {
        TierRowsPanel.Children.Clear();
        var emptyTier = new EnergyRateTier(0, 0, 0);
        for (int i = 0; i < Math.Max(1, _tiers.Count); i++)
            TierRowsPanel.Children.Add(CreateTierRow(i < _tiers.Count ? _tiers[i] : emptyTier));
    }

    private Grid CreateTierRow(EnergyRateTier tier)
    {
        var grid = new Grid();
        grid.ColumnSpacing = 8;
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(90) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(20) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(90) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(110) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(32) });

        var startBox = new TextBox { Text = FormatHour(tier.StartHour), PlaceholderText = "Start (HH:mm)" };
        var dash = new TextBlock { Text = "–" };
        var endBox = new TextBox { Text = FormatHour(tier.EndHour), PlaceholderText = "End (HH:mm)" };
        var priceBox = new TextBox
        {
            Text = tier.PricePerKwh > 0 ? tier.PricePerKwh.ToString("0.0000", CultureInfo.InvariantCulture) : string.Empty,
            PlaceholderText = "$ / kWh"
        };
        var deleteButton = new Button { Content = "✕" };

        Grid.SetColumn(startBox, 0);
        Grid.SetColumn(dash, 1);
        Grid.SetColumn(endBox, 2);
        Grid.SetColumn(priceBox, 3);
        Grid.SetColumn(deleteButton, 4);
        grid.Children.Add(startBox);
        grid.Children.Add(dash);
        grid.Children.Add(endBox);
        grid.Children.Add(priceBox);
        grid.Children.Add(deleteButton);

        // Delete only removes the row from the panel — nothing is
        // persisted until "Save rates" (the store is the only writer).
        deleteButton.Click += (s, e) => TierRowsPanel.Children.Remove(grid);

        return grid;
    }

    private void OnAddTierClicked(object sender, RoutedEventArgs e)
        => TierRowsPanel.Children.Add(CreateTierRow(new EnergyRateTier(0, 0, 0)));

    private void OnSaveRatesClicked(object sender, RoutedEventArgs e)
    {
        var tiers = new List<EnergyRateTier>();
        foreach (var row in TierRowsPanel.Children)
        {
            if (row is not Grid grid)
                continue;
            var startText = (grid.Children[0] as TextBox)?.Text ?? string.Empty;
            var endText = (grid.Children[2] as TextBox)?.Text ?? string.Empty;
            var priceText = (grid.Children[3] as TextBox)?.Text ?? string.Empty;

            // A row left entirely blank is not a tier — skip it so the
            // always-offered empty row doesn't fail validation.
            if (string.IsNullOrWhiteSpace(startText)
                && string.IsNullOrWhiteSpace(endText)
                && string.IsNullOrWhiteSpace(priceText))
                continue;

            if (ParseHour(startText) is not double start
                || ParseHour(endText) is not double end
                || start == end)
            {
                TierStatusTextBlock.Text = "Times must be HH:mm between 00:00 and 24:00, start ≠ end.";
                return;
            }
            if (!double.TryParse(priceText.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var price) || price < 0)
            {
                TierStatusTextBlock.Text = "Rate must be a number ≥ 0 (USD per kWh).";
                return;
            }
            tiers.Add(new EnergyRateTier(start, end, price));
        }

        _tiers = tiers;

        // Load-modify-save (the store's contract): this page owns only the
        // tiers JSON — the Mongo settings, tray toggle, and window bounds
        // must survive.
        var json = tiers.Count > 0 ? System.Text.Json.JsonSerializer.Serialize(tiers) : null;
        var settings = _store.Load() with { EnergyRateJson = json };
        _store.Save(settings);

        TierStatusTextBlock.Text = tiers.Count > 0
            ? $"Saved {tiers.Count} tier(s)."
            : "Saved (no tiers — cost is hidden).";
        ForceHeaderRefresh();
    }

    // Rates just changed on disk — recompute the cost lines now.
    private void ForceHeaderRefresh()
    {
        if (!_dataLoaded || _span is null)
            return;
        var limits = PlotControl.Plot.Axes.GetLimits();
        var selLeft = Math.Min(_span.X1, _span.X2);
        var selRight = Math.Max(_span.X1, _span.X2);
        _lastViewLeft = double.NegativeInfinity;
        _lastSelectionLeft = double.NegativeInfinity;
        UpdateHeader(limits.Left, limits.Right, selLeft, selRight);
    }

    private static string FormatHour(double hour)
    {
        var whole = Math.Floor(hour);
        var minutes = (int)Math.Round((hour - whole) * 60);
        return $"{(int)whole:00}:{minutes:00}";
    }

    // Accepts "9", "09", "09:00", "24:00" → decimal hours 0-24.
    private static double? ParseHour(string text)
    {
        var parts = text.Trim().Split(':', 2);
        if (!int.TryParse(parts[0], out var hours))
            return null;
        var minutes = 0;
        if (parts.Length == 2 && !int.TryParse(parts[1], out minutes))
            return null;
        if (hours < 0 || hours > 24 || minutes < 0 || minutes >= 60)
            return null;
        return hours + minutes / 60.0;
    }

    // --- clear -------------------------------------------------------------

    private void ClearPlot()
    {
        _dataLoaded = false;
        _span = null;
        _xs = [];
        _ys = [];
        var plot = PlotControl.Plot;
        RemovePlottablesOfType(plot, typeof(SignalXY));
        RemovePlottablesOfType(plot, typeof(FillY));
        RemovePlottablesOfType(plot, typeof(InteractiveHorizontalSpan));

        // Reset the header so a stale summary doesn't survive a failed
        // load.
        VisibleRangeText.Text = "—";
        VisibleEnergyText.Text = "—";
        VisibleAvgPowerText.Text = "—";
        VisiblePeakPowerText.Text = "—";
        SelectionRangeText.Text = "—";
        SelectionEnergyText.Text = "—";
        SelectionAvgPowerText.Text = "—";
        VisibleCostText.Text = "—";
        SelectionCostText.Text = "—";

        PlotControl.Refresh();
    }
}
