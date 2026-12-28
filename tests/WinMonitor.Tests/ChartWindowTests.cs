using System.Reflection;
using WinMonitor.Config;
using WinMonitor.Core;
using WinMonitor.UI;

/// <summary>Exercises rendering against caller-owned history buffers with unused capacity.</summary>
internal static class ChartWindowTests
{
    public static void Run()
    {
        using var chart = new ChartControl { Size = new Size(640, 240) };
        using var bitmap = new Bitmap(chart.Width, chart.Height);
        var sources = new[]
        {
            new ChartSeriesSource("/test/power", "Power", Color.Blue,
                float.MaxValue, float.MaxValue, SensorQuantity.Power, false),
        };
        int stage = 0;
        int calls = 0;
        TimedValue[]? firstBuffer = null;
        DateTime requestedStart = default;

        HistoryWindowReadResult Provide(string id, DateTime fromUtc,
                                         ref TimedValue[] buffer, long knownVersion)
        {
            Check.Equal("/test/power", id, "The window provider should receive the selected sensor.");
            if (calls > 0)
                Check.Equal(7L, knownVersion, "The chart must pass back the last history version.");
            calls++;
            requestedStart = fromUtc;
            if (buffer.Length < 8) buffer = new TimedValue[8];
            if (firstBuffer is null) firstBuffer = buffer;
            else Check.True(ReferenceEquals(firstBuffer, buffer), "Refresh must reuse the chart-owned buffer.");

            // A stale capacity tail must never enter the scale, point geometry, or latest value.
            for (int i = 0; i < buffer.Length; i++)
                buffer[i] = new TimedValue(fromUtc.AddHours(1), 1_000_000f);
            if (stage == 0)
            {
                buffer[0] = new TimedValue(fromUtc.AddSeconds(-10), 0f);
                buffer[1] = new TimedValue(fromUtc.AddSeconds(10), 20f);
                buffer[2] = new TimedValue(fromUtc.AddSeconds(20), 30f);
                return new HistoryWindowReadResult(7, 3);
            }
            if (stage == 1)
            {
                buffer[0] = new TimedValue(fromUtc.AddSeconds(20), 25f);
                return new HistoryWindowReadResult(7, 1);
            }
            return new HistoryWindowReadResult(7, 0);
        }

        DateTime before = DateTime.UtcNow.AddMinutes(-1);
        chart.SetSources(sources, Provide, windowMinutes: 1);
        Check.True(requestedStart >= before && requestedStart <= DateTime.UtcNow.AddMinutes(-1),
            "The provider cutoff must be the selected one-minute window, not the full history.");
        chart.DrawToBitmap(bitmap, new Rectangle(Point.Empty, chart.Size));
        Check.Equal(3, Field<List<int>>(chart, "_historyCounts")[0], "Only the returned history prefix is valid.");
        Check.Equal(3, Field<List<int>>(chart, "_pointCounts")[0],
            "The entering boundary and two visible samples should produce three points.");
        PointF[] points = Field<List<PointF[]>>(chart, "_pointBuffers")[0];
        Check.True(Math.Abs(points[0].X - 54f) < 0.01f,
            "The pre-window sample must be interpolated at the left pane edge.");
        Check.True(points[0].Y > points[1].Y && points[1].Y > points[2].Y,
            "Boundary interpolation must preserve the rising line instead of flattening it with stale values.");
        Check.True(Math.Abs(points[0].Y - points[2].Y) > chart.Height / 2f,
            "Unused buffer capacity must not expand the Y scale.");

        stage = 1;
        chart.RefreshData();
        chart.DrawToBitmap(bitmap, new Rectangle(Point.Empty, chart.Size));
        Check.Equal(1, Field<List<int>>(chart, "_historyCounts")[0], "A shorter same-version window must replace Count.");
        Check.Equal(1, Field<List<int>>(chart, "_pointCounts")[0], "Old buffer entries must not remain plotted.");

        stage = 2;
        chart.RefreshData();
        chart.DrawToBitmap(bitmap, new Rectangle(Point.Empty, chart.Size));
        Check.Equal(0, Field<List<int>>(chart, "_historyCounts")[0], "An empty window must clear the valid prefix.");
        Check.Equal(0, Field<List<int>>(chart, "_pointCounts")[0], "An empty window must clear hit-test geometry.");
        Check.Equal(3, calls, "Every refresh must obtain fresh raw values even when the version is unchanged.");
    }

    /// <summary>After a sleep or an outage there are no readings, so there must be no line either.</summary>
    public static void GapsAreNotBridged()
    {
        // Seconds relative to the start of a ten-minute window. A line break counts as one point.
        AssertPoints("an old reading from before a long sleep", 2, breaks: 0, (-1200, 95f), (560, 40f), (562, 41f));
        AssertPoints("a recent reading just outside the window", 3, breaks: 0, (-10, 38f), (20, 40f), (22, 41f));
        AssertPoints("a five-minute sleep inside the window", 5, breaks: 1, (100, 40f), (102, 41f), (402, 60f), (404, 61f));
        AssertPoints("the slowest normal cadence", 3, breaks: 0, (100, 40f), (200, 41f), (300, 42f));

        // Point reduction must not hide a gap: thousands of samples, one break.
        var dense = new List<(double, float)>();
        for (int i = 0; i < 4000; i++) dense.Add((i * 0.05, 40f));
        for (int i = 0; i < 4000; i++) dense.Add((390 + i * 0.05, 60f));
        AssertPoints("a gap between thousands of samples", null, breaks: 1, dense.ToArray());

        // Slow settings are no outage: every reading that was planned is there.
        var slow = new AppConfig { PollIntervalMs = 5000, BatteryPollMultiplier = 10, EcReadEveryNTicks = 10 };
        Check.Equal(TimeSpan.FromMinutes(5), SensorService.SlowestCadence(slow), "The poll interval ends at 30 seconds.");
        Check.Equal(TimeSpan.FromSeconds(8), SensorService.SlowestCadence(new AppConfig()), "2 s, doubled on battery, every second tick.");
        Draw("the slowest possible cadence", 2, 0, SensorService.SlowestCadence(slow), 10, (100, 40f), (400, 41f)).Dispose();

        // The clock was set back: readings "from the future" are not limited by the window.
        var future = new List<(double, float)>();
        for (int i = 0; i < 40; i++) future.Add((500 + i * 180, 40f));
        AssertPoints("a clock that was set back", 79, breaks: 39, future.ToArray());

        // A reading with a gap on both sides has no line, so its marker must not be thinned out.
        // In an hour-long window it is only a few pixels away from its neighbours.
        using Bitmap lone = Draw("a single reading between two gaps", 5, 2, default, 60, (100, 40f), (230, 95f), (360, 41f));
        Check.True(HasColorNear(lone, 1), "The reading between the gaps should be visible.");
    }

    private static PointF[] _lastPoints = Array.Empty<PointF>();

    private static bool HasColorNear(Bitmap bitmap, int reading)
    {
        PointF point = _lastPoints.Where(p => !float.IsNaN(p.X)).ElementAt(reading);
        for (int x = (int)point.X - 5; x <= point.X + 5; x++)
            for (int y = (int)point.Y - 5; y <= point.Y + 5; y++)
                if (bitmap.GetPixel(x, y) is { R: < 90, B: > 180 }) return true;
        return false;
    }

    private static void AssertPoints(string scenario, int? expected, int breaks, params (double Second, float Value)[] samples)
        => Draw(scenario, expected, breaks, default, 10, samples).Dispose();

    private static Bitmap Draw(string scenario, int? expected, int breaks, TimeSpan cadence, int windowMinutes,
        params (double Second, float Value)[] samples)
    {
        using var chart = new ChartControl { Size = new Size(640, 240) };
        var bitmap = new Bitmap(chart.Width, chart.Height);
        var sources = new[]
        {
            new ChartSeriesSource("/test/temperature", "CPU", Color.Blue, 50f, 80f, SensorQuantity.Temperature, false),
        };
        chart.SetSources(sources, (string _, DateTime start, ref TimedValue[] buffer, long _) =>
        {
            if (buffer.Length < samples.Length) buffer = new TimedValue[samples.Length];
            for (int i = 0; i < samples.Length; i++)
                buffer[i] = new TimedValue(start.AddSeconds(samples[i].Second), samples[i].Value);
            return new HistoryWindowReadResult(1, samples.Length);
        }, windowMinutes, cadence);
        chart.DrawToBitmap(bitmap, new Rectangle(Point.Empty, chart.Size));

        int count = Field<List<int>>(chart, "_pointCounts")[0];
        PointF[] points = Field<List<PointF[]>>(chart, "_pointBuffers")[0];
        if (expected is { } number) Check.Equal(number, count, "Wrong number of points for " + scenario + ".");
        Check.Equal(breaks, points.Take(count).Count(p => float.IsNaN(p.X)), "Wrong number of line breaks for " + scenario + ".");
        Check.True(!float.IsNaN(points[0].X) && !float.IsNaN(points[count - 1].X),
            "A line break belongs between two readings: " + scenario + ".");
        _lastPoints = points.Take(count).ToArray();
        return bitmap;
    }

    private static T Field<T>(object instance, string name)
    {
        FieldInfo? field = instance.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic);
        if (field is null) throw new InvalidOperationException("Missing chart field: " + name);
        return (T)field.GetValue(instance)!;
    }
}
