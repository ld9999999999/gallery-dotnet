using Avalonia.Controls;
using Gallery.Desktop.ViewModels;

namespace Gallery.Desktop.Views;

/// <summary>Shows a <see cref="CollageViewModel"/>: tells it how large the preview is, so its thumbnails are sharp.</summary>
public partial class CollageView : UserControl
{
    public CollageView()
    {
        InitializeComponent();
        Stage.SizeChanged += (_, _) => MeasureStage();
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        MeasureStage();
    }

    private void MeasureStage()
    {
        if (DataContext is not CollageViewModel vm) return;
        var scale = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1;
        vm.SetStage(Stage.Bounds.Width * scale, Stage.Bounds.Height * scale);
    }
}
