using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Threading;
using MatDesktop;
using ThixDock.Controls;
using ThixDock.Core.Business;
using ThixDock.Core.Models;

namespace ThixDock.Pages;

/// <summary>
/// "Image ziehen": a reference (Docker Hub or another registry), the progress of the pull, the buttons Ziehen and Zurück. The business layer checks
/// the reference; its error shows at the field.
/// </summary>
public sealed class PullForm : UserControl
{
    private readonly TextBlock _title = new() { Text = T("Image ziehen", "Pull an image") };
    private readonly TextBlock _subtitle = new()
    {
        Text = T("Lädt ein Image aus dem Docker Hub oder einer anderen Registry auf die Engine. Für eine private Registry gilt ihr Konto unter Registries.",
            "Loads an image from Docker Hub or another registry onto the engine. For a private registry its account under Registries applies."),
    };
    private readonly InfoBar _message = new();
    private readonly TextBox _reference = FormFields.TextBox(T("z. B. nginx:latest oder ghcr.io/team/app:2.0", "e.g. nginx:latest or ghcr.io/team/app:2.0"));
    private readonly ProgressBar _progress = new() { Maximum = 1, IsVisible = false, Height = 6, MaxWidth = 560, HorizontalAlignment = HorizontalAlignment.Left };
    private readonly TextBlock _progressText = new() { IsVisible = false };
    private readonly Button _pullButton = PageLayout.Primary("download", T("Ziehen", "Pull"));
    private CancellationTokenSource? _pulling;

    public PullForm()
    {
        this.Use(BackgroundProperty, "Mat.Surface");
        _progress.Themed("MatProgress");
        _progressText.Themed("MatText.Muted");
        AutomationProperties.SetName(_reference, "Image");
        _pullButton.IsDefault = true;
        _pullButton.Click += async (_, _) => await PullAsync();
        var back = PageLayout.Back();
        back.Click += (_, _) =>
        {
            _pulling?.Cancel();
            Closed?.Invoke(this, null);
        };

        var body = FormFields.Column(
            FormFields.Field("Image", _reference, "Reference", T("Ohne „:Version“ wird „latest“ gezogen. Ohne Registry davor kommt das Image aus dem Docker Hub.",
                "Without “:version”, “latest” is pulled. Without a registry in front, the image comes from Docker Hub.")),
            new StackPanel { Spacing = 6, Margin = new Thickness(0, 4, 0, 0), Children = { _progressText, _progress } });
        Content = PageLayout.Form(PageLayout.Header(_title, _subtitle), _message, new ScrollViewer { Content = body }, new ActionBar { Children = { _pullButton, back } });
    }

    /// <summary>The form was left (the reference pulled, or null).</summary>
    public event EventHandler<string?>? Closed;

    public TextBox ReferenceBox => _reference;

    public InfoBar Message => _message;

    public Button PullButton => _pullButton;

    public void Load(string? reference = null)
    {
        _message.Hide();
        FormErrors.ShowError(this, null, "");
        _progress.IsVisible = _progressText.IsVisible = false;
        _reference.Text = reference ?? "";
        _pullButton.IsEnabled = AccessGuard.CanChange;
        Dispatcher.UIThread.Post(() => _reference.Focus(), DispatcherPriority.Loaded);
    }

    /// <summary>Pulls the image (the progress shows), then goes back to the list.</summary>
    public async Task PullAsync()
    {
        FormErrors.ShowError(this, null, "");
        _message.Hide();
        _pullButton.IsEnabled = false;
        _pulling = new CancellationTokenSource();
        _progress.Value = 0;
        _progress.IsVisible = _progressText.IsVisible = true;
        _progressText.Text = T("Verbinde …", "Connecting …");
        var reference = (_reference.Text ?? "").Trim();
        try
        {
            var progress = new Progress<PullProgress>(step =>
            {
                _progress.Value = step.Overall;
                _progressText.Text = step.LayerId is null ? step.Status : $"{step.Status} {step.LayerId}";
            });
            await ImageService.PullAsync(reference, progress, _pulling.Token);
            _progress.IsVisible = _progressText.IsVisible = false;
            Closed?.Invoke(this, ImageService.Normalize(reference));
        }
        catch (OperationCanceledException)
        {
            _progress.IsVisible = _progressText.IsVisible = false;
        }
        catch (BusinessException exception)
        {
            _progress.IsVisible = _progressText.IsVisible = false;
            PageLayout.ShowError(this, null, _message, exception);
        }
        finally
        {
            _pullButton.IsEnabled = AccessGuard.CanChange;
            _pulling = null;
        }
    }
}
