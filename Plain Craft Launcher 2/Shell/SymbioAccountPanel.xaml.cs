using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using PCL.Core.App;
using PCL.Core.App.Localization;
using PCLLF.Wpf.Motion;

namespace PCL;

public partial class SymbioAccountPanel
{
    private enum AccountKind { Microsoft, Offline, Auth, Bedrock }

    /// <summary>Raised for the Xbox device-code login used by Bedrock accounts.</summary>
    public event Action? BedrockLoginRequested;

    /// <summary>Raised when the user asks for the skin library.</summary>
    public event Action? SkinLibraryRequested;

    /// <summary>Raised after the selected account or the account list changed.</summary>
    public event Action? AccountsChanged;

    public string LoginInputText => LoginInput.Text.Trim();

    private AccountKind kind = AccountKind.Microsoft;
    private bool loginOpen;
    private ModYggdrasilConnect.ServerInfo? discoveredServer;
    private string? resolvedServer;
    private CancellationTokenSource? serverProbe;
    private CancellationTokenSource? microsoftLogin;
    private int loginRevision;
    private bool signingIn;

    public SymbioAccountPanel()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            ModBedrockAccounts.AvatarChanged += OnBedrockAvatarChanged;
            Refresh(true);
        };
        Unloaded += (_, _) => ModBedrockAccounts.AvatarChanged -= OnBedrockAvatarChanged;
    }

    public void OpenLogin(ModLaunch.McLoginType type, string? server = null)
    {
        kind = KindOf(type);
        Refresh(false);
        ShowLogin(type);
        if (server is not null) ServerAddress.Text = server;
    }

    /// <summary>Opens the page on the account kind that matches the current edition.</summary>
    public void ShowFor(bool bedrock)
    {
        var target = bedrock ? AccountKind.Bedrock : KindOf(ModProfile.selectedProfile?.Type ?? ModLaunch.McLoginType.Ms);
        if (target != kind) HideLogin();
        kind = target;
        if (IsLoaded) Refresh(true);
    }

    public void RefreshAccounts() => Refresh(true);

    public void SetLoginStatus(string title, string detail, bool canRetry)
    {
        LoginTitle.Text = title;
        LoginDetail.Text = detail;
        BtnLoginStart.IsEnabled = canRetry;
    }

    public void PlayPageTransition()
    {
        if (!IsLoaded || loginOpen) return;
        SymbioMotion.Reset(ListHost);
        SymbioMotion.EnterDepth(ListHost, 8, 1, SymbioMotion.Pop);
    }

    #region List

    private static AccountKind KindOf(ModLaunch.McLoginType type) => type switch
    {
        ModLaunch.McLoginType.Legacy => AccountKind.Offline,
        ModLaunch.McLoginType.Auth => AccountKind.Auth,
        _ => AccountKind.Microsoft
    };

    private static ModLaunch.McLoginType LoginTypeOf(AccountKind kind) => kind switch
    {
        AccountKind.Offline => ModLaunch.McLoginType.Legacy,
        AccountKind.Auth => ModLaunch.McLoginType.Auth,
        _ => ModLaunch.McLoginType.Ms
    };

    private void Refresh(bool animate)
    {
        BtnMicrosoft.IsChecked = kind == AccountKind.Microsoft;
        BtnOffline.IsChecked = kind == AccountKind.Offline;
        BtnAuth.IsChecked = kind == AccountKind.Auth;
        BtnBedrock.IsChecked = kind == AccountKind.Bedrock;

        AccountItems.Children.Clear();
        CurrentAvatar.Content = null;
        AccountHeader.ContextMenu = CurrentMenu.ContextMenu = null;
        ActiveBadge.Visibility = CurrentMenu.Visibility = Visibility.Collapsed;
        KindIcon.Visibility = Visibility.Visible;
        KindIcon.Icon = (string)(kind switch
        {
            AccountKind.Offline => BtnOffline,
            AccountKind.Auth => BtnAuth,
            AccountKind.Bedrock => BtnBedrock,
            _ => BtnMicrosoft
        }).Tag;
        CurrentName.Text = Lang.Text($"Symbio.Account.{kind}.Title");
        CurrentInfo.Text = Lang.Text($"Symbio.Account.{kind}.Detail");
        UpdateAddButton();
        if (kind == AccountKind.Bedrock)
        {
            foreach (var entry in ModBedrockAccounts.All) AddBedrockAccount(entry);
        }
        else
        {
            ModProfile.GetProfile();
            var type = LoginTypeOf(kind);
            foreach (var profile in ModProfile.profileList.Where(x => x.Type == type)) AddJavaAccount(profile);
        }

        if (animate)
        {
            AccountListScroll.ScrollToTop();
            PlayPageTransition();
        }
    }

    private void OnBedrockAvatarChanged(ModBedrockAccounts.Entry entry)
    {
        Dispatcher.InvokeAsync(() =>
        {
            if (IsLoaded && kind == AccountKind.Bedrock) Refresh(false);
        }, DispatcherPriority.Background);
    }

    private void AddJavaAccount(ModProfile.McProfile profile)
    {
        var isActive = ReferenceEquals(profile, ModProfile.selectedProfile);
        var info = ModProfile.GetProfileInfo(profile)?.ToString() ?? Lang.Text("Tools.Lan.Edition.Java");
        var menu = new ContextMenu();
        void Add(string label, Action action)
        {
            var item = new MenuItem { Header = label };
            item.Click += (_, _) => action();
            menu.Items.Add(item);
        }
        Add(Lang.Text("Launch.Account.Profile.CopyUuid"), () => ModBase.ClipboardSet(profile.Uuid));
        if (profile.Type == ModLaunch.McLoginType.Legacy)
            Add(Lang.Text("Launch.Account.Profile.ChangeUuid"), () => { ModProfile.EditOfflineUuid(profile); RefreshAccounts(); AccountsChanged?.Invoke(); });
        if (profile.Type == ModLaunch.McLoginType.Auth)
            Add(Lang.Text("Launch.Account.Profile.ChangeAuthServerName"), () =>
            {
                var name = ModMain.MyMsgBoxInput(Lang.Text("Launch.Account.Profile.EditServerName.Title"),
                    Lang.Text("Launch.Account.Profile.EditServerName.Message"), profile.ServerName);
                if (name is not null) { ModProfile.EditAuthServerName(profile, name); RefreshAccounts(); AccountsChanged?.Invoke(); }
            });
        if (isActive)
        {
            Add(Lang.Text("Launch.Account.ProfileSkin.RefreshSkin"), ProfileSkins.RefreshSelected);
            if (profile.Type != ModLaunch.McLoginType.Legacy)
            {
                Add(Lang.Text("Launch.Account.ProfileSkin.EditUsername"), ModProfile.EditProfileId);
                Add(Lang.Text("Launch.Account.ProfileSkin.EditPassword"), () => ModBase.OpenWebsite(profile.Type == ModLaunch.McLoginType.Ms
                    ? "https://account.live.com/password/Change"
                    : profile.Server.TrimEnd('/').Replace("/api/yggdrasil/authserver", "/user/profile")));
            }
        }
        menu.Items.Add(new Separator());
        AddAccount(profile.Username, info, SymbioAvatars.Java(profile), isActive, menu,
            _ =>
            {
                ModProfile.selectedProfile = profile;
                ModProfile.SaveProfile();
                ProfileSkins.LoadSelected();
                Refresh(false);
                AccountListScroll.ScrollToTop();
                AccountsChanged?.Invoke();
            },
            () =>
            {
                if (ModMain.MyMsgBox(Lang.Text("Symbio.Account.RemovePrompt", profile.Username),
                        Lang.Text("Symbio.Account.Remove"), Lang.Text("Symbio.Account.Remove"), Lang.Text("Common.Action.Cancel"),
                        isWarn: true, forceWait: true) == 2)
                    return;
                ModProfile.RemoveProfile(profile);
                Refresh(false);
                AccountListScroll.ScrollToTop();
                AccountsChanged?.Invoke();
            });
    }

    private void AddBedrockAccount(ModBedrockAccounts.Entry entry)
    {
        var isActive = ModBedrockAccounts.IsActive(entry);
        AddAccount(entry.Gamertag, Lang.Text("Symbio.Account.Xuid", entry.Xuid), SymbioAvatars.Bedrock(entry), isActive, new ContextMenu(),
            async use =>
            {
                use.IsEnabled = false;
                use.Content = Lang.Text("Symbio.Account.Switching");
                try
                {
                    await Task.Run(() => ModBedrockAccounts.SetActiveAsync(entry.Xuid));
                    HintService.Hint(Lang.Text("Symbio.Account.Switched", entry.Gamertag), HintType.Success);
                }
                catch (Exception ex)
                {
                    ModBase.Log(ex, "切换基岩版账号失败", ModBase.LogLevel.Hint, userSummary: Lang.Text("Symbio.Account.SwitchFailed", ex.Message));
                    HintService.Hint(Lang.Text("Symbio.Account.SwitchFailed", ex.Message), HintType.Error);
                }
                Refresh(false);
                AccountListScroll.ScrollToTop();
                AccountsChanged?.Invoke();
            },
            () =>
            {
                if (ModMain.MyMsgBox(Lang.Text("Symbio.Account.RemovePrompt", entry.Gamertag),
                        Lang.Text("Symbio.Account.Remove"), Lang.Text("Symbio.Account.Remove"), Lang.Text("Common.Action.Cancel"), isWarn: true, forceWait: true) == 2)
                    return;
                ModBedrockAccounts.Remove(entry.Xuid);
                HintService.Hint(Lang.Text("Symbio.Account.Removed", entry.Gamertag));
                Refresh(false);
                AccountListScroll.ScrollToTop();
                AccountsChanged?.Invoke();
            });
    }

    private void More_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { ContextMenu: { } menu } button) return;
        menu.PlacementTarget = button;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    private void AddAccount(string name, string detail, ImageSource? avatar, bool isActive, ContextMenu menu,
        Action<Button> use, Action remove)
    {
        var delete = new MenuItem { Header = Lang.Text("Symbio.Account.Remove") };
        delete.SetResourceReference(ForegroundProperty, "SyCritical");
        delete.Click += (_, _) => remove();
        menu.Items.Add(delete);
        if (isActive)
        {
            KindIcon.Visibility = Visibility.Collapsed;
            ActiveBadge.Visibility = CurrentMenu.Visibility = Visibility.Visible;
            AccountHeader.ContextMenu = CurrentMenu.ContextMenu = menu;
            CurrentAvatar.Content = CreateAvatar(name, avatar, 52);
            CurrentName.Text = name;
            CurrentInfo.Text = detail;
            return;
        }

        var row = new Border
        {
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(16, 10, 10, 10),
            Margin = new Thickness(0, 0, 0, 6),
            BorderThickness = new Thickness(1),
            ContextMenu = menu,
            MinHeight = 64
        };
        row.SetResourceReference(Border.BackgroundProperty, "SyCardFill");
        row.SetResourceReference(Border.BorderBrushProperty, "SyCardStroke");

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        grid.Children.Add(CreateAvatar(name, avatar, 36));

        var text = new StackPanel { Margin = new Thickness(14, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(new TextBlock { Text = name, ToolTip = name, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
        var info = new TextBlock { Text = detail, ToolTip = detail, FontSize = 12, Margin = new Thickness(0, 2, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis };
        info.SetResourceReference(TextBlock.ForegroundProperty, "SyTextSecondary");
        text.Children.Add(info);
        Grid.SetColumn(text, 1);
        grid.Children.Add(text);

        var switchButton = new Button { Content = Lang.Text("Symbio.Account.Switch"), MinWidth = 76, VerticalAlignment = VerticalAlignment.Center };
        switchButton.SetResourceReference(StyleProperty, "SyButton");
        switchButton.Click += (_, _) => use(switchButton);
        Grid.SetColumn(switchButton, 2);
        grid.Children.Add(switchButton);

        var more = new Button { ContextMenu = menu };
        more.SetResourceReference(StyleProperty, "AccountMoreButton");
        more.Click += More_Click;
        Grid.SetColumn(more, 3);
        grid.Children.Add(more);
        row.Child = grid;
        AccountItems.Children.Add(row);
    }

    private static FrameworkElement CreateAvatar(string name, ImageSource? avatar, double size)
    {
        var host = new Grid { Width = size, Height = size, VerticalAlignment = VerticalAlignment.Center };
        var disc = new Border { CornerRadius = new CornerRadius(6) };
        disc.SetResourceReference(Border.BackgroundProperty, "SyControl");
        host.Children.Add(disc);
        if (avatar is null)
        {
            var glyph = new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(name) ? "?" : System.Globalization.StringInfo.GetNextTextElement(name).ToUpperInvariant(),
                FontSize = size * .46,
                FontWeight = FontWeights.SemiBold,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            glyph.SetResourceReference(TextBlock.ForegroundProperty, "SyTextSecondary");
            host.Children.Add(glyph);
        }
        else
        {
            var image = new Image
            {
                Source = avatar,
                Stretch = Stretch.UniformToFill
            };
            RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.NearestNeighbor);
            host.Children.Add(image);
        }
        return host;
    }

    #endregion

    #region Login

    private void Add_Click(object sender, RoutedEventArgs e)
    {
        if (kind == AccountKind.Bedrock)
        {
            BedrockLoginRequested?.Invoke();
            return;
        }
        ShowLogin(LoginTypeOf(kind));
    }

    private void ShowLogin(ModLaunch.McLoginType type)
    {
        if (kind == AccountKind.Microsoft)
        {
            if (loginOpen) HideLogin();
            _ = SignInAsync(false);
            return;
        }

        loginOpen = true;
        LoginTitle.Text = Lang.Text($"Symbio.Account.{kind}.Login");
        LoginDetail.Text = Lang.Text($"Symbio.Account.{kind}.Hint");
        LoginStartText.Text = Lang.Text(kind == AccountKind.Offline ? "Launch.Account.Profile.Create" : "Launch.Account.Login");
        ++loginRevision;
        BtnLoginStart.IsEnabled = !signingIn;
        LoginInput.Text = CustomUuid.Text = "";
        UuidMode.SelectedIndex = 0;
        var offline = type == ModLaunch.McLoginType.Legacy;
        OfflineOptions.Visibility = offline ? Visibility.Visible : Visibility.Collapsed;
        AuthName.Clear();
        AuthPassword.Clear();
        ServerAddress.Clear();
        ServerName.Text = "";
        discoveredServer = null;
        WebSignIn.Visibility = Visibility.Collapsed;
        AuthForm.Visibility = type == ModLaunch.McLoginType.Auth ? Visibility.Visible : Visibility.Collapsed;
        UpdateRegistration();

        ListHost.Visibility = Visibility.Collapsed;
        LoginHost.Visibility = Visibility.Visible;
        AccountListScroll.ScrollToTop();
        StaggeredEntrance.Play([LoginHost]);
        if (offline)
            Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() => LoginInput.Focus()));
    }

    private void UpdateAddButton()
    {
        var pending = kind == AccountKind.Microsoft && microsoftLogin is not null;
        MicrosoftPending.Visibility = pending ? Visibility.Visible : Visibility.Collapsed;
        BtnAdd.IsEnabled = !pending;
        BtnAddText.Text = Lang.Text(pending ? "Symbio.Account.SigningIn" : $"Symbio.Account.{kind}.Add");
    }

    private void CancelMicrosoft_Click(object sender, RoutedEventArgs e) => microsoftLogin?.Cancel();

    private void HideLogin()
    {
        loginOpen = false;
        serverProbe?.Cancel();
        ++loginRevision;
        AuthPassword.Clear();
        LoginHost.Visibility = Visibility.Collapsed;
        ListHost.Visibility = Visibility.Visible;
        AccountListScroll.ScrollToTop();
    }

    private void UuidMode_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (CustomUuid is not null) CustomUuid.Visibility = UuidMode.SelectedIndex == 2 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void LittleSkin_Click(object sender, RoutedEventArgs e) => ServerAddress.Text = "https://littleskin.cn/api/yggdrasil";

    private async void Server_Changed(object sender, TextChangedEventArgs e)
    {
        serverProbe?.Cancel();
        resolvedServer = null;
        discoveredServer = null;
        if (WebSignIn is not null) WebSignIn.Visibility = Visibility.Collapsed;
        if (ServerName is not null) ServerName.Text = "";
        var input = ServerAddress.Text.Trim();
        if (!loginOpen || !Uri.TryCreate(input, UriKind.Absolute, out var uri) ||
            (uri.Scheme != "https" && uri.Scheme != "http")) return;
        var revision = loginRevision;
        using var probe = new CancellationTokenSource();
        serverProbe = probe;
        bool Current() => !probe.IsCancellationRequested && revision == loginRevision && ServerAddress.Text.Trim() == input;
        try
        {
            await Task.Delay(250, probe.Token);
            try
            {
                var resolved = await AccountSignIn.ResolveServerAsync(input);
                if (!Current()) return;
                resolvedServer = resolved.Root;
                ServerName.Text = resolved.Name;
            }
            catch (Exception ex) when (!probe.IsCancellationRequested)
            {
                ModBase.Log(ex, "获取验证服务器名称失败", ModBase.LogLevel.Debug);
            }
            if (!Current()) return;
            var info = await ModYggdrasilConnect.DiscoverAsync(resolvedServer ?? input, probe.Token);
            if (!Current()) return;
            discoveredServer = info;
            WebSignIn.Visibility = info is null ? Visibility.Collapsed : Visibility.Visible;
        }
        catch (OperationCanceledException) when (probe.IsCancellationRequested) { }
        catch (Exception ex) { ModBase.Log(ex, "探测网页登录支持失败", ModBase.LogLevel.Debug); }
        finally { if (ReferenceEquals(serverProbe, probe)) serverProbe = null; }
    }

    private void UpdateRegistration()
    {
        if (Registration is null) return;
        var address = Config.InstanceAuth.AuthRegisterAddress.ToString();
        Registration.Visibility = Uri.TryCreate(address, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https"
            ? Visibility.Visible : Visibility.Collapsed;
        Registration.Content = Lang.Text(string.IsNullOrEmpty(AuthName.Text) ? "Launch.Account.Auth.Register" : "Launch.Account.Auth.ForgotPassword");
    }

    private void AuthName_Changed(object sender, TextChangedEventArgs e) => UpdateRegistration();

    private void Registration_Click(object sender, RoutedEventArgs e)
    {
        var url = Config.InstanceAuth.AuthRegisterAddress.ToString();
        ModBase.OpenWebsite(string.IsNullOrEmpty(AuthName.Text) ? url : url.Replace("/auth/register", "/auth/forgot"));
    }

    private async void WebSignIn_Click(object sender, RoutedEventArgs e) => await SignInAsync(true);
    private async void LoginStart_Click(object sender, RoutedEventArgs e) => await SignInAsync(false);

    private async Task SignInAsync(bool browser)
    {
        var microsoft = kind == AccountKind.Microsoft;
        if (signingIn || (!microsoft && !loginOpen)) return;
        var revision = loginRevision;
        if (!AccountSignIn.TryBegin())
        {
            HintService.Hint(Lang.Text("Symbio.Account.Wait"));
            return;
        }
        signingIn = true;
        try
        {
            AccountsChanged?.Invoke();
            BtnLoginStart.IsEnabled = WebSignIn.IsEnabled = false;
            switch (kind)
            {
                case AccountKind.Microsoft:
                    microsoftLogin = new CancellationTokenSource();
                    UpdateAddButton();
                    await NewMicrosoftLogin.LoginAsync(microsoftLogin.Token);
                    break;
                case AccountKind.Offline:
                    var name = LoginInputText;
                    if (name.Length == 0)
                    {
                        SymbioMotion.Shake(LoginInput);
                        LoginInput.Focus();
                        throw new ArgumentException(Lang.Text("Launch.Account.Offline.PlayerNameRequired"));
                    }
                    if (!AccountSignIn.ValidPlayerName(name) && ModMain.MyMsgBox(
                        Lang.Text("Launch.Account.Offline.InvalidPlayerId.Message"), Lang.Text("Launch.Account.Offline.InvalidPlayerId.Title"),
                        Lang.Text("Common.Action.Continue"), Lang.Text("Common.Action.Cancel"), isWarn: true, forceWait: true) == 2)
                    {
                        SymbioMotion.Shake(LoginInput);
                        LoginInput.Focus();
                        return;
                    }
                    AccountSignIn.CreateOffline(name, (OfflineUuidMode)UuidMode.SelectedIndex, CustomUuid.Text.Trim());
                    break;
                case AccountKind.Auth when browser && discoveredServer is { } info:
                    await AccountSignIn.LoginWithBrowserAsync(info, code => ModBase.RunInUi(() =>
                    {
                        var url = string.IsNullOrWhiteSpace(code.VerificationUriComplete) ? code.VerificationUri : code.VerificationUriComplete;
                        ModBase.ClipboardSet(code.UserCode ?? "");
                        if (!string.IsNullOrWhiteSpace(url)) ModBase.OpenWebsite(url);
                        ModMain.MyMsgBox(Lang.Text("Launch.Account.Auth.WebLogin.Instructions", code.UserCode ?? "", url),
                            Lang.Text("Launch.Account.Auth.WebLogin.Title"));
                    }));
                    break;
                case AccountKind.Auth when !browser:
                    var progress = new Progress<double>(p => { if (signingIn && revision == loginRevision) LoginDetail.Text = Lang.Number(p, "P0"); });
                    await AccountSignIn.LoginWithPasswordAsync(resolvedServer ?? ServerAddress.Text.Trim(), AuthName.Text.Trim(), AuthPassword.Password, progress);
                    break;
                default: return;
            }
            if (microsoft)
            {
                // 浏览器验证期间可能已切到其他账号类型，保留用户正在填写的表单。
                ProfileSkins.LoadSelected();
                if (kind == AccountKind.Microsoft) Refresh(true);
            }
            else if (revision == loginRevision) CompleteLogin();
            else AccountsChanged?.Invoke();
        }
        catch (OperationCanceledException) when (microsoftLogin?.IsCancellationRequested == true) { }
        catch (Exception ex)
        {
            if (microsoft)
                HintService.Hint(Lang.Text("Launch.Account.Microsoft.LoginFailed.WithDetail", ex.Message.TrimStart('$')), HintType.Error);
            else if (revision == loginRevision)
                SetLoginStatus(Lang.Text("Symbio.Account.Incomplete"), ex.Message.TrimStart('$'), true);
            ModBase.Log(ex, "账号登录未完成", ModBase.LogLevel.Debug);
        }
        finally
        {
            signingIn = false;
            AccountSignIn.End();
            if (microsoft)
            {
                microsoftLogin?.Dispose();
                microsoftLogin = null;
                UpdateAddButton();
            }
            AccountsChanged?.Invoke();
            BtnLoginStart.IsEnabled = WebSignIn.IsEnabled = true;
        }
    }

    private void LoginInput_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        LoginStart_Click(sender, e);
        e.Handled = true;
    }

    private void LoginBack_Click(object sender, RoutedEventArgs e) => HideLogin();

    /// <summary>Called by the host once a login flow has saved a new account.</summary>
    public void CompleteLogin()
    {
        HideLogin();
        ProfileSkins.LoadSelected();
        Refresh(true);
        AccountsChanged?.Invoke();
    }

    #endregion

    private void TypeButton_Click(object sender, RoutedEventArgs e)
    {
        var next = sender == BtnOffline ? AccountKind.Offline
            : sender == BtnAuth ? AccountKind.Auth
            : sender == BtnBedrock ? AccountKind.Bedrock
            : AccountKind.Microsoft;
        if (next == kind) return;
        HideLogin();
        kind = next;
        Refresh(true);
    }

    private void Skin_Click(object sender, RoutedEventArgs e) => SkinLibraryRequested?.Invoke();
}
