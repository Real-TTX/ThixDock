using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using MatDesktop;
using ThixDock.Controls;
using ThixDock.Core.Business;
using ThixDock.Core.Models;

namespace ThixDock.Pages;

/// <summary>
/// The access of a connection to an environment of MatDock (the tab Zugang of <see cref="ConnectionForm"/>): the sign-in of this computer in the
/// browser – MatDock answers a code, the browser opens MatDock's page to allow it, the code shows here to compare, Abbrechen stops waiting – and
/// the environment of MatDock the connection shows. Everything goes through <see cref="MatDockService"/>; what fails goes to the form.
/// </summary>
public sealed class MatDockAccess : StackPanel
{
    private readonly Func<string> _address;
    private readonly Action<BusinessException> _showError;
    private readonly Action<string, InfoSeverity> _showMessage;
    private readonly InfoBar _httpWarning = new();
    private readonly Button _signIn = PageLayout.Primary("globe", "Im Browser anmelden");
    private readonly TextBlock _account = new() { VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(12, 0, 0, 0) };
    private readonly Border _codeCard = new() { IsVisible = false, Margin = new Thickness(0, 0, 0, 12) };
    private readonly TextBlock _code = new() { FontSize = 22, FontWeight = FontWeight.SemiBold };
    private readonly ComboBox _environment = new() { MinWidth = 320, PlaceholderText = "Erst anmelden, dann wählen" };
    private readonly Button _reload = PageLayout.Button("refresh", "Neu laden");
    private CancellationTokenSource? _signingIn;
    private CancellationTokenSource? _loading;
    private (long Id, string Name) _saved;
    private string? _loadedFor;

    /// <param name="address">The address of MatDock as the form has it now.</param>
    public MatDockAccess(Func<string> address, Action<BusinessException> showError, Action<string, InfoSeverity> showMessage)
    {
        _address = address;
        _showError = showError;
        _showMessage = showMessage;
        Spacing = 4;

        var note = FormFields.Hint("MatDock erreicht den Host der Umgebung (über SSH oder seinen Socket) und reicht die Docker-API an ThixDock durch – auf dem Host "
                                   + "wird nichts geöffnet. Verbinden kann nur ein Administrator von MatDock.");
        _httpWarning.Show("Die Adresse beginnt mit http:// – der Schlüssel dieses Computers und alles, was ThixDock mit der Engine spricht, gehen unverschlüsselt "
                          + "durchs Netzwerk. Nur in einem vertrauenswürdigen Netzwerk nutzen, besser https://.", InfoSeverity.Warning);

        _account.Themed("MatText.Muted");
        _signIn.Click += async (_, _) => await SignInAsync();
        var signIn = new DockPanel { Children = { Docked(_signIn, Dock.Left), _account } };

        var cancel = PageLayout.Button("x", "Abbrechen");
        cancel.Click += (_, _) => _signingIn?.Cancel();
        _code.Use(TextBlock.ForegroundProperty, "Mat.AccentText");
        _code.Use(TextBlock.FontFamilyProperty, "Mat.Mono");
        AutomationProperties.SetName(_code, "Code");
        _codeCard.Child = new StackPanel
        {
            Spacing = 8,
            Children =
            {
                new TextBlock { Text = "Dein Code" }.Themed("MatText.Muted"),
                _code,
                FormFields.Hint("Vergleiche den Code mit dem in MatDock und wähle dort „Allow“. ThixDock verbindet sich, sobald du erlaubt hast."),
                new ActionBar { Children = { cancel } },
            },
        };
        _codeCard.Themed("MatCard");

        AutomationProperties.SetName(_environment, "Umgebung");
        _environment.SelectionChanged += (_, _) =>
        {
            if (_environment.SelectedItem is ComboBoxItem { Tag: MatDockEnvironment environment })
            {
                EnvironmentChosen?.Invoke(this, environment);
            }
        };
        _reload.Click += async (_, _) => await LoadEnvironmentsAsync();
        var environmentRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { _environment, _reload } };

        Children.Add(note);
        Children.Add(_httpWarning);
        Children.Add(FormFields.Field("Anmeldung", signIn, MatDockService.SignInField,
            "ThixDock öffnet MatDock im Browser; dort erlaubst du diesen Computer. Er bekommt einen eigenen Schlüssel, der verschlüsselt auf diesem Gerät bleibt, "
            + "nie in der Cloud. In MatDock unter Profile › Apps trennst du ihn wieder."));
        Children.Add(_codeCard);
        Children.Add(FormFields.Field("Umgebung", environmentRow, nameof(ConnectionInput.EnvironmentId),
            "Die Umgebung von MatDock, die diese Verbindung zeigt. Jede Umgebung ist eine Verbindung für sich."));
        AddressChanged();
    }

    /// <summary>An environment was chosen in the list (the form takes its name when it has none yet).</summary>
    public event EventHandler<MatDockEnvironment>? EnvironmentChosen;

    public Button SignInButton => _signIn;

    public TextBlock AccountText => _account;

    public TextBlock CodeText => _code;

    public Border CodeCard => _codeCard;

    public ComboBox EnvironmentBox => _environment;

    public InfoBar HttpWarning => _httpWarning;

    /// <summary>
    /// The chosen environment: one of MatDock's list, or the saved one while MatDock was not asked (once MatDock named its environments, only one of
    /// them counts – a saved one that is gone has to be chosen again).
    /// </summary>
    public long EnvironmentId => Chosen?.Id ?? (_loadedFor is null ? _saved.Id : 0);

    public string EnvironmentName => Chosen?.Name ?? (_loadedFor is null ? _saved.Name : "");

    private MatDockEnvironment? Chosen => (_environment.SelectedItem as ComboBoxItem)?.Tag as MatDockEnvironment;

    /// <summary>The environment of a saved connection (or none for a new one); MatDock is asked when the tab is shown (<see cref="RefreshAsync"/>).</summary>
    public void Load(EngineConnection? connection)
    {
        Stop();
        _saved = connection is { Kind: ConnectionKind.MatDock } ? (connection.EnvironmentId, connection.EnvironmentName) : (0, "");
        _loadedFor = null;
        LastAccount = null;
        ShowSaved();
        AddressChanged();
    }

    /// <summary>The address changed: what is known of the other address no longer applies.</summary>
    public void AddressChanged()
    {
        var address = _address();
        _httpWarning.IsVisible = MatDockService.IsUnencrypted(address);
        if (_loadedFor is not null && _loadedFor != MatDockService.Normalize(address))
        {
            _loadedFor = null;
            LastAccount = null;
            ShowSaved();
        }

        if (_signingIn is null && _loading is null)
        {
            ShowSignedIn(MatDockService.IsSignedIn(address), null);
        }
    }

    /// <summary>Asks MatDock for its environments when this computer is signed in there and they are not known yet for this address.</summary>
    public async Task RefreshAsync()
    {
        var address = MatDockService.Normalize(_address());
        if (address is not null && address != _loadedFor && MatDockService.IsSignedIn(address))
        {
            await LoadEnvironmentsAsync();
        }
    }

    /// <summary>Stops a sign-in that waits and a question to MatDock (the form is left or loads another connection).</summary>
    public void Stop()
    {
        _signingIn?.Cancel();
        _loading?.Cancel();
    }

    private async Task SignInAsync()
    {
        if (_signingIn is not null)
        {
            return;
        }

        var address = _address();
        var signingIn = _signingIn = new CancellationTokenSource();
        _signIn.IsEnabled = false;
        FormErrors.ShowError(this, null, "");
        try
        {
            var start = await MatDockService.StartSignInAsync(address, signingIn.Token);
            _code.Text = start.UserCode;
            _codeCard.IsVisible = true;
            Ui.OpenExternal(start.VerificationUrl);
            var account = await MatDockService.WaitForSignInAsync(address, start, signingIn.Token);
            _codeCard.IsVisible = false;
            ShowSignedIn(true, account);
            _showMessage("Angemeldet. Wähle die Umgebung und speichere die Verbindung.", InfoSeverity.Success);
            _loadedFor = null;
            await LoadEnvironmentsAsync();
        }
        catch (OperationCanceledException)
        {
            _showMessage("Die Anmeldung wurde abgebrochen.", InfoSeverity.Info);
        }
        catch (BusinessException exception)
        {
            _showError(exception);
        }
        finally
        {
            _codeCard.IsVisible = false;
            _signIn.IsEnabled = true;
            _signingIn = null;
            signingIn.Dispose();
            if (_loading is null)
            {
                ShowSignedIn(MatDockService.IsSignedIn(address), LastAccount);
            }
        }
    }

    private async Task LoadEnvironmentsAsync()
    {
        _loading?.Cancel();
        var loading = _loading = new CancellationTokenSource();
        var address = _address();
        _reload.IsEnabled = false;
        _account.Text = "Frage MatDock …";
        FormErrors.ShowError(this, null, "");
        try
        {
            var answer = await MatDockService.EnvironmentsAsync(address, loading.Token);
            if (loading.IsCancellationRequested)
            {
                return;
            }

            LastAccount = answer.AccountName;
            _loadedFor = MatDockService.Normalize(address);
            ShowEnvironments(answer.Environments);
        }
        catch (OperationCanceledException)
        {
        }
        catch (BusinessException exception)
        {
            if (!loading.IsCancellationRequested)
            {
                _showError(exception);
            }
        }
        finally
        {
            if (_loading == loading)
            {
                _loading = null;
                _reload.IsEnabled = true;
                ShowSignedIn(MatDockService.IsSignedIn(address), LastAccount);
            }

            loading.Dispose();
        }
    }

    /// <summary>The account MatDock named last (shown beside the sign-in).</summary>
    private string? LastAccount { get; set; }

    private void ShowSignedIn(bool signedIn, string? account)
    {
        _account.Text = !signedIn ? "Noch nicht angemeldet."
            : string.IsNullOrWhiteSpace(account) ? "Dieser Computer ist angemeldet."
            : $"Angemeldet als {account}.";
        var label = signedIn ? "Neu anmelden" : "Im Browser anmelden";
        _signIn.Content = new IconLabel { Icon = "globe", Text = label };
        AutomationProperties.SetName(_signIn, label);
        _reload.IsVisible = signedIn;
    }

    /// <summary>The environments of MatDock; one that cannot be connected shows why and cannot be chosen. The saved one stays chosen when it is there.</summary>
    private void ShowEnvironments(IReadOnlyList<MatDockEnvironment> environments)
    {
        var (chosenId, chosenName) = Chosen is { } chosen ? (chosen.Id, chosen.Name) : _saved;
        var items = environments.Select(environment => new ComboBoxItem
        {
            Content = TextOf(environment),
            Tag = environment,
            IsEnabled = environment.CanConnect,
        }).ToList();
        _environment.ItemsSource = items;
        _environment.SelectedItem = items.FirstOrDefault(item => ((MatDockEnvironment)item.Tag!).Id == chosenId);
        _environment.PlaceholderText = items.Count == 0 ? "MatDock hat keine Umgebung" : "Umgebung wählen";
        if (_environment.SelectedItem is null && chosenId > 0)
        {
            _showMessage($"Die Umgebung „{chosenName}“ gibt es in MatDock nicht mehr. Wähle eine andere.", InfoSeverity.Warning);
        }
    }

    /// <summary>Only the saved environment, as it was named (MatDock not asked yet).</summary>
    private void ShowSaved()
    {
        _environment.ItemsSource = _saved.Id > 0
            ? new[] { new ComboBoxItem { Content = _saved.Name.Length > 0 ? _saved.Name : $"Umgebung {_saved.Id}" } }
            : Array.Empty<ComboBoxItem>();
        _environment.SelectedIndex = _saved.Id > 0 ? 0 : -1;
        _environment.PlaceholderText = "Erst anmelden, dann wählen";
    }

    /// <summary>"prod (SSH · deploy@prod.example.com)", "test – in MatDock ausgeschaltet".</summary>
    internal static string TextOf(MatDockEnvironment environment)
    {
        var connection = environment.Connection.ToLowerInvariant();
        var way = connection switch
        {
            "ssh" => "SSH",
            "local" => "Socket von MatDock",
            "tcp" => "TCP",
            "bridge" => "über einen anderen MatDock",
            var other => other,
        };
        var where = environment.Host.Length > 0 ? $"{way} · {environment.Host}" : way;
        if (environment.CanConnect)
        {
            return $"{environment.Name} ({where})";
        }

        // MatDock's reason is English (for its log): the known ones in German, from what the environment is
        var reason = !environment.Enabled ? "in MatDock ausgeschaltet"
            : connection == "bridge" ? "über einen anderen MatDock erreicht – verbinde ThixDock mit jenem MatDock"
            : environment.Reason ?? "lässt sich nicht verbinden";
        return $"{environment.Name} – {reason}";
    }

    private static Control Docked(Control control, Dock dock)
    {
        DockPanel.SetDock(control, dock);
        return control;
    }
}
