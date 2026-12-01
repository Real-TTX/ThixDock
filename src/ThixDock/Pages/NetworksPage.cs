using Avalonia.Controls;
using MatDesktop;
using ThixDock.Controls;

namespace ThixDock.Pages;

/// <summary>The networks (placeholder until the page is built).</summary>
public sealed class NetworksPage : UserControl, IEnginePage
{
    public NetworksPage()
    {
        this.Use(BackgroundProperty, "Mat.Surface");
        Content = new TextBlock { Text = "Netzwerke", Margin = PageLayout.PageMargin }.Themed("MatText.PageTitle");
    }

    public void Refresh()
    {
    }

    public void ShowDetails(string networkId)
    {
    }
}
