using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using Gallery.Desktop.ViewModels;

namespace Gallery.Desktop.Views;

/// <summary>
/// The slideshow's view. Each new slide goes into whichever of the two layers isn't showing the one on screen, and comes
/// in over it: a cross-fade, or a fly-over (it flies in from the side as the old one sinks back and fades). Moving the
/// mouse shows the buttons; a click on the picture pauses or plays. The pointer hides with the buttons.
/// </summary>
public partial class SlideshowView : UserControl
{
    private SlideshowViewModel? _vm;
    private Image _front, _back;
    private DispatcherTimer? _tween;

    public SlideshowView()
    {
        InitializeComponent();
        _front = LayerA;
        _back = LayerB;
        LayerA.DataContext = LayerB.DataContext = null;
        Stage.SizeChanged += (_, _) => TellSize();
        PointerMoved += (_, _) => _vm?.ShowControls();
        Stage.PointerPressed += (_, e) =>
        {
            if (_vm is null || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
            _vm.SetPaused(!_vm.IsPaused);
            e.Handled = true;
        };
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_vm is not null)
        {
            _vm.Shown -= OnShown;
            _vm.PropertyChanged -= OnVmChanged;
        }
        _tween?.Stop();
        Reset(LayerA); Reset(LayerB);
        LayerA.DataContext = LayerB.DataContext = null;
        _vm = DataContext as SlideshowViewModel;
        if (_vm is null) return;
        _vm.Shown += OnShown;
        _vm.PropertyChanged += OnVmChanged;
        TellSize();
        Focus();
    }

    private void OnVmChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SlideshowViewModel.ShowBar)) Cursor = _vm?.ShowBar == false ? new Cursor(StandardCursorType.None) : Cursor.Default;
    }

    private void TellSize()
    {
        if (_vm is null || Stage.Bounds.Width < 2) return;
        var scaling = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1;
        _vm.StagePixels = (Stage.Bounds.Width * scaling, Stage.Bounds.Height * scaling);
    }

    private static void Reset(Image layer)
    {
        layer.Opacity = 1;
        layer.RenderTransform = null;
        layer.ZIndex = 0;
    }

    private void OnShown(Slide slide, Slide? old, int dir, string transition)
    {
        _tween?.Stop();
        // The layer not showing the slide that is going out takes the new one.
        var incoming = old is not null && ReferenceEquals(_front.DataContext, old) ? _back : _front;
        var outgoing = ReferenceEquals(incoming, _front) ? _back : _front;
        if (!ReferenceEquals(outgoing.DataContext, old)) outgoing.DataContext = old;
        Reset(incoming); Reset(outgoing);
        incoming.DataContext = slide;
        incoming.ZIndex = 1;
        _front = incoming;
        _back = outgoing;

        var fly = transition == SlideshowOptions.Fly && old is not null;
        var ms = old is null ? SlideshowViewModel.FirstMs : fly ? SlideshowViewModel.FlyMs : SlideshowViewModel.FadeMs;
        var width = Math.Max(1, Stage.Bounds.Width);
        var clock = Stopwatch.StartNew();
        void Step(double t)
        {
            if (fly)
            {
                var e = 1 - Math.Pow(1 - t, 3); // eases out: fast in, settling into place
                var s = 0.9 + 0.1 * e;
                incoming.RenderTransform = new MatrixTransform(Matrix.CreateScale(s, s) * Matrix.CreateTranslation(dir * (1 - e) * width, 0));
                incoming.Opacity = 0.6 + 0.4 * e;
                var sink = 1 - 0.18 * t * t;
                outgoing.RenderTransform = new MatrixTransform(Matrix.CreateScale(sink, sink));
                outgoing.Opacity = 1 - t;
            }
            else
            {
                var e = t * t * (3 - 2 * t);
                incoming.Opacity = e;
                outgoing.Opacity = 1 - e;
            }
        }
        Step(0);
        var tween = _tween = new DispatcherTimer(TimeSpan.FromMilliseconds(15), DispatcherPriority.Render, (_, _) => { });
        tween.Tick += (_, _) =>
        {
            var t = Math.Min(1, clock.Elapsed.TotalMilliseconds / ms);
            Step(t);
            if (t < 1) return;
            tween.Stop();
            Reset(incoming);
            incoming.ZIndex = 1;
            Reset(outgoing);
            outgoing.DataContext = null;
        };
        tween.Start();
    }
}
