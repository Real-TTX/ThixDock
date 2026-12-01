using Avalonia.Controls;
using MatDesktop;
using ThixDock.Controls;

namespace ThixDock.Pages;

/// <summary>The volumes (placeholder until the page is built).</summary>
public sealed class VolumesPage : UserControl, IEnginePage
{
    public VolumesPage()
    {
        this.Use(BackgroundProperty, "Mat.Surface");
        Content = new TextBlock { Text = "Volumes", Margin = PageLayout.PageMargin }.Themed("MatText.PageTitle");
    }

    public void Refresh()
    {
    }

    public void ShowDetails(string volumeName)
    {
    }
}
