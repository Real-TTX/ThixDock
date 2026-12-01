using Avalonia.Controls;
using MatDesktop;
using ThixDock.Controls;

namespace ThixDock.Pages;

/// <summary>The templates (placeholder until the page is built).</summary>
public sealed class TemplatesPage : UserControl, IEnginePage
{
    public TemplatesPage()
    {
        this.Use(BackgroundProperty, "Mat.Surface");
        Content = new TextBlock { Text = "Vorlagen", Margin = PageLayout.PageMargin }.Themed("MatText.PageTitle");
    }

    public void Refresh()
    {
    }

    public void ShowNew(Core.Models.RunSpec spec, string name)
    {
    }
}
