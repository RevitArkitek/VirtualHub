using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using RevitVr.Core.Progress;

namespace RevitVr.Addin.Export;

/// <summary>
/// The progress bar shown while an export runs.
///
/// Revit's API must be called on the thread the command started on, so the export cannot be moved
/// to a worker thread to keep a window alive: the window is shown modeless instead and its message
/// loop is pumped from inside the export (see <see cref="Pump"/>) about sixteen times a second.
/// Without that pump the window paints once and then freezes, which is the exact "is it still
/// working?" impression the bar exists to remove.
/// </summary>
public sealed class ProgressWindow : Window, IExportProgressHost
{
    private const int PumpEveryMs = 60;

    private readonly TextBlock _phase = new();
    private readonly TextBlock _detail = new();
    private readonly TextBlock _clock = new();
    private readonly ProgressBar _bar = new();
    private readonly Stopwatch _since = Stopwatch.StartNew();
    private long _lastPump;
    private bool _pumping;
    private bool _finished;

    public ProgressWindow(string title)
    {
        Title = title;
        Width = 480;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStyle = WindowStyle.ToolWindow;
        ShowInTaskbar = false;
        Topmost = true;                       // Revit's own window is busy; don't let it cover this
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Background = SystemColors.WindowBrush;

        _phase.Text = "starting…";
        _phase.FontSize = 14;
        _phase.FontWeight = FontWeights.SemiBold;
        _phase.Foreground = SystemColors.WindowTextBrush;
        _phase.TextTrimming = TextTrimming.CharacterEllipsis;

        _bar.Minimum = 0;
        _bar.Maximum = 100;
        _bar.Value = 0;
        _bar.Height = 14;
        _bar.Margin = new Thickness(0, 12, 0, 8);

        _detail.FontSize = 11;
        _detail.Foreground = SystemColors.GrayTextBrush;
        _detail.TextTrimming = TextTrimming.CharacterEllipsis;
        _detail.Text = "";

        _clock.FontSize = 11;
        _clock.Foreground = SystemColors.GrayTextBrush;
        _clock.HorizontalAlignment = HorizontalAlignment.Right;
        _clock.Margin = new Thickness(0, 6, 0, 0);
        _clock.Text = "";

        var stack = new StackPanel { Margin = new Thickness(18, 16, 18, 14) };
        stack.Children.Add(_phase);
        stack.Children.Add(_bar);
        stack.Children.Add(_detail);
        stack.Children.Add(_clock);
        Content = stack;

        // The X is the only control on the window. Closing it would leave a multi-minute export
        // running with no sign of life and no way back, so it is refused until Finish().
        Closing += (_, e) => e.Cancel = !_finished;
    }

    public void Report(string phase, double fraction, string? detail = null)
    {
        if (_finished) return;

        if (!Dispatcher.CheckAccess())
        {
            // The occlusion bake reports from its worker threads. A dispatcher that is gone just
            // means Revit is shutting down mid-export; there is nothing to draw then.
            try
            {
                Dispatcher.BeginInvoke(DispatcherPriority.Background,
                    new Action(() => Report(phase, fraction, detail)));
            }
            catch (TaskCanceledException) { }
            catch (InvalidOperationException) { }
            return;
        }

        // Never backwards: a stage boundary that reports a hair behind the previous stage's end
        // reads as a bug in the export rather than in the reporting.
        _bar.Value = Math.Max(_bar.Value, Math.Clamp(fraction, 0.0, 1.0) * 100.0);
        if (!string.IsNullOrEmpty(phase)) _phase.Text = phase;
        if (detail is not null) _detail.Text = detail;
        _clock.Text = $"{_since.Elapsed.TotalSeconds:0} s";

        var now = Environment.TickCount64;
        if (now - _lastPump < PumpEveryMs) return;
        _lastPump = now;
        Pump();
    }

    /// <summary>
    /// Runs whatever Revit and Windows have queued, then hands control straight back to the export.
    ///
    /// PushFrame is the only way to do this from inside a command: a DispatcherTimer never fires
    /// because this thread is busy, and moving the export to a worker would be calling the Revit
    /// API off-thread. Messages are pumped at Background priority so the export keeps the CPU.
    /// </summary>
    private void Pump()
    {
        // Marshalled AO reports run inside the frame this pushes; without the guard each of them
        // would push another frame and the stack would grow for the length of the bake.
        if (_pumping || _finished) return;

        _pumping = true;
        try
        {
            var frame = new DispatcherFrame();
            Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => frame.Continue = false));
            Dispatcher.PushFrame(frame);
        }
        finally
        {
            _pumping = false;
        }
    }

    /// <summary>
    /// Runs work on a worker thread while this thread keeps pumping, for work that cannot call the
    /// Revit API — the occlusion bake, which is a parallel loop over vertices and would otherwise
    /// freeze the window for its whole duration.
    /// </summary>
    public T RunDetached<T>(Func<T> work)
    {
        var task = Task.Run(work);
        while (!task.IsCompleted)
        {
            Pump();
            // Pump returns as soon as the queue is empty, so give the worker something to report
            // on rather than spinning this thread flat out.
            if (!task.IsCompleted) Thread.Sleep(15);
        }
        return task.GetAwaiter().GetResult();
    }

    /// <summary>Lets the window close, then closes it. Safe to call twice — the command calls it in a finally.</summary>
    public void Finish()
    {
        _finished = true;
        try { Close(); } catch { /* already gone */ }
    }
}
