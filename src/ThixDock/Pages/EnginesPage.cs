using Avalonia.Controls;
using MatDesktop;
using ThixDock.Controls;

namespace ThixDock.Pages;

/// <summary>The engines (placeholder until the page is built).</summary>
public sealed class EnginesPage : UserControl, IEnginePage
{
    public EnginesPage()
    {
        this.Use(BackgroundProperty, "Mat.Surface");
        Content = new TextBlock { Text = "Engines", Margin = PageLayout.PageMargin }.Themed("MatText.PageTitle");
    }

    public void Refresh()
    {
    }

}
