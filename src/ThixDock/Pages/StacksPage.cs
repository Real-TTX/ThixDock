using Avalonia.Controls;
using MatDesktop;
using ThixDock.Controls;

namespace ThixDock.Pages;

/// <summary>The stacks (placeholder until the page is built).</summary>
public sealed class StacksPage : UserControl, IEnginePage
{
    public StacksPage()
    {
        this.Use(BackgroundProperty, "Mat.Surface");
        Content = new TextBlock { Text = "Stacks", Margin = PageLayout.PageMargin }.Themed("MatText.PageTitle");
    }

    public void Refresh()
    {
    }

    public void ShowStack(string stackName)
    {
    }
}
