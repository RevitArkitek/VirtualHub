namespace RevitVr.Core.Progress;

/// <summary>
/// Somewhere to send progress for a long export: what stage is running, how far through the whole
/// export it is, and an optional detail line ("12,340 / 88,000 elements").
///
/// Kept in Core so the GLB builder and the occlusion bake can report without knowing whether the
/// host is Revit (a WPF window) or a headless tool (nothing at all).
/// </summary>
public interface IExportProgress
{
    /// <param name="phase">What is happening now, in the user's words.</param>
    /// <param name="fraction">0..1 across the entire export, not just this stage.</param>
    /// <param name="detail">Counts or a file name; null leaves the previous line alone.</param>
    void Report(string phase, double fraction, string? detail = null);
}

/// <summary>Report sink for tools and tests, where there is no window to draw.</summary>
public sealed class NullExportProgress : IExportProgress
{
    public static readonly NullExportProgress Instance = new();
    public void Report(string phase, double fraction, string? detail = null) { }
}

/// <summary>
/// A progress sink that can also keep itself alive during work that blocks its own thread.
///
/// The occlusion bake is the case: it is pure computation over CPU cores, so it can be moved to a
/// worker while the UI thread pumps the window. Nothing that calls the Revit API may use this —
/// that must stay on the thread the command started on.
/// </summary>
public interface IExportProgressHost : IExportProgress
{
    T RunDetached<T>(Func<T> work);
}

/// <summary>
/// One stage of an export. Each stage reports its own 0..1 and this maps it onto the slice of the
/// overall bar the stage was given, so the pipeline can be re-weighted in one place (ExportJob)
/// without every stage knowing what came before or after it.
///
/// Reports are throttled: a bar cannot show more than ~20 updates a second, and each update costs a
/// thread hop into the UI where the export is competing for the same thread.
/// </summary>
public sealed class StageProgress
{
    private const int MinIntervalMs = 50;

    private readonly IExportProgress _sink;
    private readonly string _phase;
    private readonly double _from;
    private readonly double _to;
    private readonly object _gate = new();
    private long _lastTicks = -MinIntervalMs;

    public StageProgress(IExportProgress sink, string phase, double from, double to)
    {
        _sink = sink;
        _phase = phase;
        _from = from;
        _to = to;
    }

    /// <summary>A stage with nowhere to report, so callers need no null checks.</summary>
    public static StageProgress None { get; } = new(NullExportProgress.Instance, "", 0, 0);

    public static StageProgress OrNone(StageProgress? stage) => stage ?? None;

    public void Report(double local, string? detail = null)
    {
        if (ReferenceEquals(_sink, NullExportProgress.Instance)) return;

        var now = Environment.TickCount64;
        lock (_gate)
        {
            // The final report of a stage always goes through: a stage that ends at 0.99 because
            // its last update was throttled looks stuck.
            if (local < 1.0 && now - _lastTicks < MinIntervalMs) return;
            _lastTicks = now;
        }

        var fraction = _from + Math.Clamp(local, 0.0, 1.0) * (_to - _from);
        _sink.Report(_phase, fraction, detail);
    }
}
