using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace ChronoIsle.App.Views;

internal sealed class WheelScroll
{
    readonly FrameworkElement host;
    ScrollViewer? moving;
    double start, target;
    long started;

    public WheelScroll(FrameworkElement host)
    {
        this.host = host;
        host.PreviewMouseWheel += OnWheel;
        host.PreviewMouseDown += (_, _) => Stop();
        host.PreviewKeyDown += (_, _) => Stop();
        host.Unloaded += (_, _) => Stop();
    }

    void OnWheel(object sender, MouseWheelEventArgs e)
    {
        if (e.Handled || Keyboard.Modifiers != ModifierKeys.None || !SystemParameters.ClientAreaAnimation) return;
        ScrollViewer? viewer = null;
        for (var node = e.OriginalSource as DependencyObject; node is not null; node = Parent(node))
        {
            if (node is System.Windows.Controls.ComboBox) return;
            if (node is ScrollViewer scroll && scroll.ScrollableHeight > 0 && scroll.VerticalScrollBarVisibility != ScrollBarVisibility.Disabled)
            {
                // Nested editors and drop-downs own their own wheel input.
                if (scroll != host && scroll.TemplatedParent != host) return;
                viewer = scroll;
                break;
            }
            if (node == host) break;
        }
        if (viewer is null) return;
        var lines = SystemParameters.WheelScrollLines;
        if (lines == 0) { Stop(); e.Handled = true; return; }
        var delta = -e.Delta / 120d * (lines < 0 ? viewer.ViewportHeight : 16d * lines);
        var offset = viewer.VerticalOffset;
        var continuing = moving == viewer && Math.Sign(delta) == Math.Sign(target - offset);
        var next = Math.Clamp((continuing ? target : offset) + delta, 0, viewer.ScrollableHeight);
        if (next == offset) { Stop(); return; }
        target = next;
        start = offset;
        started = Stopwatch.GetTimestamp();
        if (moving is null) CompositionTarget.Rendering += OnFrame;
        moving = viewer;
        e.Handled = true;
    }

    static DependencyObject? Parent(DependencyObject node) => node is Visual
        ? VisualTreeHelper.GetParent(node)
        : node is FrameworkContentElement content ? content.Parent : LogicalTreeHelper.GetParent(node);

    void OnFrame(object? sender, EventArgs e)
    {
        if (moving is not { IsVisible: true } viewer) { Stop(); return; }
        var remaining = Math.Max(0, 1 - Stopwatch.GetElapsedTime(started).TotalMilliseconds / 110);
        viewer.ScrollToVerticalOffset(target + (start - target) * remaining * remaining);
        if (remaining == 0) Stop();
    }

    void Stop()
    {
        if (moving is null) return;
        CompositionTarget.Rendering -= OnFrame;
        moving = null;
    }
}
