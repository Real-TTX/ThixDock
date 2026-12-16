using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Threading;
using MatDesktop;
using ThixDock.Controls;
using ThixDock.Core.Business;
using ThixDock.Core.Models;

namespace ThixDock.Pages;

/// <summary>
/// "Image taggen": the image and the new name it gets (with a registry in front it can be pushed there); Speichern and Zurück.
/// </summary>
public sealed class TagForm : UserControl
{
    private readonly TextBlock _title = new() { Text = T("Image taggen", "Tag image") };
    private readonly TextBlock _subtitle = new()
    {
        Text = T("Gibt dem Image einen weiteren Namen – etwa für eine eigene Registry. Der bisherige Tag bleibt.",
            "Gives the image one more name – for example for a registry of your own. The current tag stays."),
    };
    private readonly InfoBar _message = new();
    private readonly MatFacts _facts = new();
    private readonly TextBox _reference = FormFields.TextBox(T("z. B. registry.example.com:5000/team/app:1.0", "e.g. registry.example.com:5000/team/app:1.0"));
    private readonly Button _saveButton = PageLayout.Primary("save", T("Speichern", "Save"));
    private ImageInfo? _image;

    public TagForm()
    {
        this.Use(BackgroundProperty, "Mat.Surface");
        AutomationProperties.SetName(_reference, T("Neuer Name", "New name"));
        _saveButton.IsDefault = true;
        _saveButton.Click += async (_, _) => await SaveAsync();
        var back = PageLayout.Back();
        back.Click += (_, _) => Closed?.Invoke(this, null);

        var body = FormFields.Column(
            _facts.With(facts => facts.Margin = new Thickness(0, 0, 0, 14)),
            FormFields.Field(T("Neuer Name", "New name"), _reference, "Reference", T("Repository und „:Version“. Mit einer Registry davor lässt sich das Image dorthin hochladen.",
                "Repository and “:version”. With a registry in front, the image can be pushed there.")));
        Content = PageLayout.Form(PageLayout.Header(_title, _subtitle), _message, new ScrollViewer { Content = body }, new ActionBar { Children = { _saveButton, back } });
    }

    /// <summary>The form was left (the new tag, or null).</summary>
    public event EventHandler<string?>? Closed;

    public TextBox ReferenceBox => _reference;

    public InfoBar Message => _message;

    public Button SaveButton => _saveButton;

    public void Load(ImageInfo image, string reference)
    {
        _image = image;
        _message.Hide();
        FormErrors.ShowError(this, null, "");
        _facts.Facts =
        [
            new MatFact("Image", reference.Length > 0 ? reference : "<none>"),
            new MatFact("ID", image.ShortId, IsMono: true),
        ];
        _reference.Text = reference;
        _saveButton.IsEnabled = AccessGuard.CanChange;
        Dispatcher.UIThread.Post(() =>
        {
            _reference.Focus();
            _reference.SelectAll();
        }, DispatcherPriority.Loaded);
    }

    public async Task SaveAsync()
    {
        if (_image is not { } image)
        {
            return;
        }

        FormErrors.ShowError(this, null, "");
        _message.Hide();
        var reference = (_reference.Text ?? "").Trim();
        _saveButton.IsEnabled = false;
        try
        {
            await ImageService.TagAsync(image.Id, reference);
            Closed?.Invoke(this, ImageService.Normalize(reference));
        }
        catch (BusinessException exception)
        {
            PageLayout.ShowError(this, null, _message, exception);
        }
        finally
        {
            _saveButton.IsEnabled = AccessGuard.CanChange;
        }
    }
}
