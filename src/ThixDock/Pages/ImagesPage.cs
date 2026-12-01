using Avalonia.Controls;
using MatDesktop;
using ThixDock.Controls;

namespace ThixDock.Pages;

/// <summary>The images (placeholder until the page is built).</summary>
public sealed class ImagesPage : UserControl, IEnginePage
{
    public ImagesPage()
    {
        this.Use(BackgroundProperty, "Mat.Surface");
        Content = new TextBlock { Text = "Images", Margin = PageLayout.PageMargin }.Themed("MatText.PageTitle");
    }

    public void Refresh()
    {
    }

    public void ShowDetails(string imageId)
    {
    }
}
