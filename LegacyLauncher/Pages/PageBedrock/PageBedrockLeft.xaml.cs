using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using PCL.Core.App;
using PCL.Core.App.Localization;
using PCL.Core.UI;

namespace PCL;

public partial class PageBedrockLeft
{
    // Xbox 应用的族名与固定 App Id；实际 AUMID 需要按当前用户已注册的包拼出来
    private const string XboxAppFamilyName = "Microsoft.GamingApp_8wekyb3d8bbwe";
    private const string XboxAppPackagePrefix = "Microsoft.GamingApp_";
    private const string XboxAppApplicationId = "Microsoft.Xbox.App";

    // 当前用户已注册的 UWP 包列表；用它判断 Xbox 应用是否可用，而不是把固定 AUMID 直接交给 explorer
    private const string PackageRepositoryKey =
        @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages";

    // 未安装 Xbox 应用时引导用户前往商店，商店不可用时回退到网页版商店
    private const string XboxAppStoreUri = "ms-windows-store://pdp/?ProductId=9MV0B5HZVK9Z";
    private const string XboxAppStoreWebsite = "https://apps.microsoft.com/detail/9MV0B5HZVK9Z";

    private static readonly string[] BedrockPackageFamilies =
    [
        "Microsoft.MinecraftUWP_8wekyb3d8bbwe",
        "Microsoft.Minecraft_8wekyb3d8bbwe"
    ];

    private bool isLoad;

    // 状态行展示「点击复制安装路径」时保存可复制的路径
    private string? _detailCopyPath;

    // 设备码登录互斥标记：浏览器验证期间禁止再次发起登录
    private int _loginRunning;

    // 宿主窗口，用于在从 Xbox 应用切回时刷新账号
    private Window? _hostWindow;

    private System.Windows.Controls.Panel? _settingsHome;
    public PageBedrockLeft()
    {
        InitializeComponent();
        ModBedrockAccounts.AvatarChanged += OnLauncherAvatarChanged;
        // 面板收起后把输入区的缩放与透明度还原（与 Java 版一致）
        PanLaunching.Hidden += (_, _) => RestoreLaunchInput();
        Loaded += PageBedrockLeft_Loaded;
        Unloaded += PageBedrockLeft_Unloaded;
    }

    private void PageBedrockLeft_Loaded(object sender, RoutedEventArgs e)
    {
        // 每次回到该页面时都重新读取账号与状态，切换账号 / 安装版本后能及时反映
        RefreshAccount();
        RefreshStatus();

        AttachHostWindow();

        if (isLoad) return;
        isLoad = true;

        // 首次进入时通知右侧页面执行一次完整检测
        if (ModMain.frmBedrockRight is not null)
            ModMain.frmBedrockRight.RefreshPage();

        RefreshStatus();
    }

    private void PageBedrockLeft_Unloaded(object sender, RoutedEventArgs e)
    {
        ModBedrockAccounts.AvatarChanged -= OnLauncherAvatarChanged;
        if (_hostWindow is null) return;
        _hostWindow.Activated -= HostWindow_Activated;
        _hostWindow = null;
    }

    /// <summary>
    ///     从 Xbox 应用切回启动器时立即刷新账号，不必只依赖轮询或手动点刷新。
    /// </summary>
    private void HostWindow_Activated(object? sender, EventArgs e)
    {
        RefreshAccount();
        RefreshStatus();

    }

    private void AttachHostWindow()
    {
        if (_hostWindow is not null) return;
        _hostWindow = Window.GetWindow(this);
        if (_hostWindow is not null) _hostWindow.Activated += HostWindow_Activated;
    }

    private void BtnLaunch_Click(object sender, MouseButtonEventArgs e)
    {
        if (ModMain.frmBedrockRight is not null)
            ModMain.frmBedrockRight.BtnLaunch_Click(sender, e);
    }

    #region 账号

    // Xbox 账号所在的根注册表位置，按优先级排列；账号也可能写在它们的子键里，检测时会一并枚举
    private static readonly string[] XboxAccountRoots =
    [
        @"Software\Microsoft\XboxLive",
        @"Software\Microsoft\Xbox"
    ];

    private sealed record XboxAccountInfo(string? Gamertag, string? Mail, string? Xuid, string Source);

    /// <summary>
    ///     读取当前 Windows 登录的 Xbox 账号信息。
    /// </summary>
    private void RefreshAccount()
    {
        // 启动器里登录并选中的基岩版账号优先：启动时注入游戏的就是它；
        // 这里若继续显示系统 Xbox 账号，会让人以为切换压根没生效。
        var launcherAccount = ModBedrockAccounts.Active;
        if (launcherAccount is not null)
        {
            LabAvatar.Text = GetAvatarText(launcherAccount.Gamertag);
            ApplyLauncherAvatar(launcherAccount);
            LabGamertag.Text = launcherAccount.Gamertag;
            LabAccountMail.Text = Lang.Text("Symbio.Account.Xuid", launcherAccount.Xuid);
            BtnSwitchAccount.ToolTip = Lang.Text("Bedrock.Account.SwitchShort");
            LabAccountHint.Text = Lang.Text("Bedrock.Account.LauncherSelectedHint");
            return;
        }

        var account = DetectXboxAccount();
        ApplyAvatar(account?.Gamertag ?? account?.Xuid);
        if (account is null)
        {
            // 没有 Xbox 账号时，再看 Windows 是否至少登录了 Microsoft 账号
            var msa = DetectMicrosoftAccount();
            if (msa is not null)
            {
                LabAvatar.Text = GetAvatarText(msa);
                LabGamertag.Text = Lang.Text("Bedrock.Account.MsaOnly");
                LabAccountMail.Text = msa;
                BtnSwitchAccount.ToolTip = Lang.Text("Bedrock.Account.SignIn");
                LabAccountHint.Text = Lang.Text("Bedrock.Account.MsaOnlyHint", msa);
                return;
            }

            LabAvatar.Text = "?";
            LabGamertag.Text = Lang.Text("Bedrock.Account.NotLoggedIn");
            LabAccountMail.Text = Lang.Text("Bedrock.Account.SignInHint");
            BtnSwitchAccount.ToolTip = Lang.Text("Bedrock.Account.SignIn");
            LabAccountHint.Text = GetInstalledXboxAppAumid() is null
                ? Lang.Text("Bedrock.Account.XboxNotInstalledHint")
                : Lang.Text("Bedrock.Account.Hint");
            return;
        }

        var name = account.Gamertag ?? account.Mail;
        if (name is null)
        {
            // 系统只写入了 Xbox 身份标识（Xuid 等），没有缓存玩家代号
            LabAvatar.Text = "X";
            LabGamertag.Text = Lang.Text("Bedrock.Account.XboxOnly");
            LabAccountMail.Text = account.Xuid is null
                ? Lang.Text("Bedrock.Account.MicrosoftAccount")
                : $"XUID {account.Xuid}";
            BtnSwitchAccount.ToolTip = Lang.Text("Bedrock.Account.Switch");
            LabAccountHint.Text = Lang.Text("Bedrock.Account.XboxOnlyHint");
            return;
        }

        LabAvatar.Text = GetAvatarText(name);
        LabGamertag.Text = name;
        LabAccountMail.Text = string.IsNullOrWhiteSpace(account.Mail)
            ? Lang.Text("Bedrock.Account.MicrosoftAccount")
            : account.Mail;
        BtnSwitchAccount.ToolTip = Lang.Text("Bedrock.Account.Switch");
        LabAccountHint.Text = Lang.Text("Bedrock.Account.SwitchHint");
    }

    /// <summary>
    ///     用 Windows 本地接口取到的头像替换圆形底图；取不到时回退为首字母 + 纯色底。
    ///     图片会先缓存到本地目录，避免每次都读系统文件。
    /// </summary>
    private void ApplyAvatar(string? seed)
    {
        var path = ModBedrockAvatar.Resolve(seed);
        if (path is null)
        {
            ShapeAvatar.Fill = (System.Windows.Media.Brush)FindResource("ColorBrush3");
            LabAvatar.Visibility = Visibility.Visible;
            return;
        }

        try
        {
            var bitmap = new System.Windows.Media.Imaging.BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
            bitmap.CreateOptions = System.Windows.Media.Imaging.BitmapCreateOptions.IgnoreImageCache;
            bitmap.UriSource = new Uri(path);
            bitmap.EndInit();
            bitmap.Freeze();
            ShapeAvatar.Fill = new System.Windows.Media.ImageBrush(bitmap)
            {
                Stretch = System.Windows.Media.Stretch.UniformToFill
            };
            
            LabAvatar.Visibility = Visibility.Collapsed;
ModBase.Log($"[Bedrock] 已载入系统头像：{path}", ModBase.LogLevel.Debug);
        }
        catch (Exception ex)
        {
            ModBase.Log(ex, "[Bedrock] 载入系统头像失败，回退为首字母", ModBase.LogLevel.Debug);
            ShapeAvatar.Fill = (System.Windows.Media.Brush)FindResource("ColorBrush3");
            LabAvatar.Visibility = Visibility.Visible;
        }
    }

    /// <summary>显示启动器保存的 Xbox 头像；取不到时回退到系统头像的首字母显示。</summary>
    private void ApplyLauncherAvatar(ModBedrockAccounts.Entry entry)
    {
        ModBedrockAccounts.QueueAvatar(entry);
        if (entry.Avatar is not null)
        {
            ShapeAvatar.Fill = new System.Windows.Media.ImageBrush(entry.Avatar)
            {
                Stretch = System.Windows.Media.Stretch.UniformToFill
            };
            LabAvatar.Visibility = Visibility.Collapsed;
            return;
        }

        ShapeAvatar.Fill = (System.Windows.Media.Brush)FindResource("ColorBrush3");
        LabAvatar.Text = GetAvatarText(entry.Gamertag);
        LabAvatar.Visibility = Visibility.Visible;
    }

    /// <summary>头像下载完成后刷新正在显示的账号。</summary>
    private void OnLauncherAvatarChanged(ModBedrockAccounts.Entry entry)
    {
        Dispatcher.InvokeAsync(() =>
        {
            if (IsLoaded && ModBedrockAccounts.IsActive(entry)) RefreshAccount();
        }, DispatcherPriority.Background);
    }

    /// <summary>
    ///     依次尝试各个注册表位置读取 Xbox 账号，全部读不到时返回 null。
    ///     除根键外还会枚举子键，兼容 DefaultUser、Identity、Authentication 等不同系统与 Xbox 应用的写法。
    /// </summary>
    private static XboxAccountInfo? DetectXboxAccount(bool writeLog = true)
    {
        foreach (var path in GetXboxAccountKeyPaths(writeLog))
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(path);
                if (key is null) continue;

                // 只记录值名，不记录账号内容，避免日志泄露
                if (writeLog)
                    ModBase.Log($"[Bedrock] 账号检测：注册表 {path} 的值 = {string.Join(", ", key.GetValueNames())}",
                        ModBase.LogLevel.Debug);

                var gamertag = FirstNonEmpty(
                    ReadRegistryValue(key, "ModernGamertag"),
                    ReadRegistryValue(key, "UniqueModernGamertag"),
                    ReadRegistryValue(key, "Gamertag"),
                    ReadRegistryValue(key, "DisplayName"),
                    ReadRegistryValue(key, "PlayerName"));
                var suffix = ReadRegistryValue(key, "ModernGamertagSuffix");
                if (gamertag is not null && suffix is not null && !gamertag.Contains('#'))
                    gamertag = $"{gamertag}#{suffix}";

                var mail = FirstNonEmpty(
                    ReadRegistryValue(key, "UserName"),
                    ReadRegistryValue(key, "Email"),
                    ReadRegistryValue(key, "EmailAddress"),
                    ReadRegistryValue(key, "AccountName"));
                var xuid = FirstNonEmpty(
                    ReadRegistryValue(key, "Xuid"),
                    ReadRegistryValue(key, "UserXUID"),
                    ReadRegistryValue(key, "XboxUserId"));

                // 部分系统只写入身份标识（Xuid、AccountId），不缓存昵称与邮箱，此时同样视为已登录
                var hasIdentity = xuid is not null ||
                                  ReadRegistryValue(key, "AccountId") is not null ||
                                  ReadRegistryValue(key, "UserId") is not null;

                // Gamertag、邮箱与身份标识都没有时视为该位置没有可用账号，继续尝试下一个
                if (gamertag is null && mail is null && !hasIdentity) continue;
                if (writeLog) ModBase.Log($"[Bedrock] 账号检测：命中注册表 {path}", ModBase.LogLevel.Normal);
                return new XboxAccountInfo(gamertag, mail, xuid, path);
            }
            catch (Exception ex)
            {
                if (writeLog)
                    ModBase.Log($"[Bedrock] 账号检测：读取 {path} 失败：{ex.Message}", ModBase.LogLevel.Debug);
            }
        }

        if (writeLog) ModBase.Log("[Bedrock] 账号检测：所有 Xbox 注册表位置均未找到账号", ModBase.LogLevel.Normal);
        return null;
    }

    /// <summary>
    ///     列出需要尝试的注册表路径：先根键，再枚举其子键。
    /// </summary>
    private static List<string> GetXboxAccountKeyPaths(bool writeLog = true)
    {
        var paths = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var root in XboxAccountRoots)
        {
            if (seen.Add(root)) paths.Add(root);

            string[] subKeys;
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(root);
                subKeys = key?.GetSubKeyNames() ?? [];
            }
            catch (Exception ex)
            {
                if (writeLog)
                    ModBase.Log($"[Bedrock] 账号检测：枚举 {root} 的子键失败：{ex.Message}", ModBase.LogLevel.Debug);
                continue;
            }

            foreach (var subKey in subKeys)
            {
                var path = $@"{root}\{subKey}";
                if (seen.Add(path)) paths.Add(path);
            }
        }

        return paths;
    }

    /// <summary>读取字符串值；值名不区分大小写，非字符串类型（如令牌二进制）直接忽略。</summary>
    private static string? ReadRegistryValue(RegistryKey key, string name) => key.GetValue(name) switch
    {
        string text => string.IsNullOrWhiteSpace(text) ? null : text.Trim(),
        string[] parts => FirstNonEmpty(parts),
        _ => null
    };

    /// <summary>
    ///     读取 Windows 已登录的 Microsoft 账号（IdentityCRL）。
    ///     系统会保留多个历史账号，无法判断 Xbox 当前使用的是哪一个，此时取第一个，
    ///     由界面标注为仅 Microsoft 账号，而不是直接判定为未登录。
    /// </summary>
    private static string? DetectMicrosoftAccount()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\IdentityCRL\UserExtendedProperties");
            var identities = key?.GetSubKeyNames();
            if (identities is not { Length: > 0 })
            {
                ModBase.Log("[Bedrock] 账号检测：IdentityCRL 中没有 Microsoft 账号", ModBase.LogLevel.Normal);
                return null;
            }

            ModBase.Log($"[Bedrock] 账号检测：使用 IdentityCRL 中的 Microsoft 账号（共 {identities.Length} 个）",
                ModBase.LogLevel.Normal);
            return identities[0];
        }
        catch (Exception ex)
        {
            ModBase.Log($"[Bedrock] 账号检测：读取 Microsoft 账号失败：{ex.Message}", ModBase.LogLevel.Debug);
            return null;
        }
    }

    private static string? FirstNonEmpty(params string?[] values)
    {
        foreach (var value in values)
            if (!string.IsNullOrWhiteSpace(value))
                return value.Trim();
        return null;
    }

    /// <summary>打开实例选择浮层：左侧切换数据目录，右侧挑选实例。</summary>
    private void BtnInstance_Click(object sender, MouseButtonEventArgs e)
    {
        ModMain.frmMain.PageChange(FormMain.PageType.BedrockInstanceSelect);
    }

    /// <summary>打开实例设置：与 Java 版一致，使用整页界面而不是弹窗。</summary>
    private void BtnInstanceSettings_Click(object sender, MouseButtonEventArgs e)
    {
        var version = EnsureSelectedVersion();
        if (version is null)
        {
            HintService.Hint(Lang.Text("Bedrock.Instance.None"), HintType.Error);
            return;
        }

        ModMain.frmBedrockInstanceLeft ??= new PageBedrockInstanceLeft();
        ModMain.frmBedrockInstanceLeft.pageID = FormMain.PageSubType.VersionSetup;
        PageBedrockInstanceLeft.CurrentVersion = version;
        ModMain.frmMain.PageChange(FormMain.PageType.BedrockInstance, FormMain.PageSubType.VersionSetup);
    }

    private static string ChannelText(string versionId) => ModBedrockInstance.GetChannel(versionId) switch
    {
        "preview" => Lang.Text("Download.Bedrock.Channel.Preview"),
        "beta" => Lang.Text("Download.Bedrock.Channel.Beta"),
        _ => Lang.Text("Download.Bedrock.Channel.Release")
    };

    /// <summary>把设置面板挂到弹窗层，显示为整窗浮层。</summary>
    private void AttachSettingsOverlay()
    {
        var contentHost = ModMain.frmMain?.PanMain;
        if (contentHost?.Parent is not Panel host) return;
        if (PanInstanceSettings.Parent is Panel parent && !ReferenceEquals(parent, host))
        {
            _settingsHome = parent;
            parent.Children.Remove(PanInstanceSettings);
        }

        // 与 Java 版实例页一致：铺满内容区，并带入场动画
        PanInstanceSettings.HorizontalAlignment = HorizontalAlignment.Stretch;
        PanInstanceSettings.VerticalAlignment = VerticalAlignment.Stretch;
        PanInstanceSettings.Width = double.NaN;
        PanInstanceSettings.Height = double.NaN;
        PanInstanceSettings.Visibility = Visibility.Visible;
        Panel.SetZIndex(PanInstanceSettings, 99);
        Grid.SetRow(PanInstanceSettings, Grid.GetRow(contentHost));
        Grid.SetRowSpan(PanInstanceSettings, Grid.GetRowSpan(contentHost));
        if (!host.Children.Contains(PanInstanceSettings)) host.Children.Add(PanInstanceSettings);

        var slide = new TranslateTransform(0d, 28d);
        PanInstanceSettings.RenderTransform = slide;
        PanInstanceSettings.Opacity = 0d;
        ModAnimation.AniStart(new[]
        {
            ModAnimation.AaOpacity(PanInstanceSettings, 1d, 160),
            ModAnimation.AaDouble(i => slide.Y += (double)i, -slide.Y, 300,
                ease: new ModAnimation.AniEaseOutFluent(ModAnimation.AniEasePower.Weak))
        }, "Bedrock Instance Settings");
    }

    /// <summary>关闭后把面板塞回左栏，避免影响下一次显示。</summary>
    private void DetachSettingsOverlay()
    {
        PanInstanceSettings.Visibility = Visibility.Collapsed;
        if (PanInstanceSettings.Parent is not Panel parent || ReferenceEquals(parent, _settingsHome)) return;

        parent.Children.Remove(PanInstanceSettings);
        PanInstanceSettings.Width = double.NaN;
        PanInstanceSettings.Height = double.NaN;
        PanInstanceSettings.RenderTransform = Transform.Identity;
        PanInstanceSettings.Opacity = 1d;
        PanInstanceSettings.HorizontalAlignment = HorizontalAlignment.Stretch;
        PanInstanceSettings.VerticalAlignment = VerticalAlignment.Stretch;
        _settingsHome?.Children.Add(PanInstanceSettings);
    }

    private void SettingsTab_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is not MyListItem item || item.Parent is not Panel nav) return;
        // 导航面板第一个子元素是标题，所以索引要减一
        ShowSettingsTab(nav.Children.IndexOf(item) - 1);
    }

    private void ShowSettingsTab(int tab)
    {
        PanSettingsDetail.Visibility = tab == 0 ? Visibility.Visible : Visibility.Collapsed;
        PanSettingsLoader.Visibility = tab == 1 ? Visibility.Visible : Visibility.Collapsed;
        PanSettingsData.Visibility = tab == 2 ? Visibility.Visible : Visibility.Collapsed;
        PanSettingsShortcuts.Visibility = tab == 3 ? Visibility.Visible : Visibility.Collapsed;

        // 导航项本身也保持选中态，视觉上与 Java 版一致
        var nav = tab switch
        {
            1 => NavLoader,
            2 => NavData,
            3 => NavShortcuts,
            _ => NavDetail
        };
        nav.SetChecked(true, false, false);
    }

    /// <summary>关闭浮层时保存加载器选择。</summary>
    private void BtnInstanceSettingsClose_Click(object sender, MouseButtonEventArgs e)
    {
        var version = EnsureSelectedVersion();
        if (version is not null)
        {
            var loader = RadioLeviLamina.Checked == true
                ? ModBedrockLoader.LeviLamina
                : RadioBLoader.Checked == true
                    ? ModBedrockLoader.BLoader
                    : ModBedrockLoader.Vanilla;
            ModBedrockLoader.SetLoader(version, loader);
            HintService.Hint(Lang.Text("Bedrock.Instance.LoaderSaved", version), HintType.Success);
        }

        DetachSettingsOverlay();
    }

    private void ShowLaunchLog_Change(object sender, bool user)
    {
        if (!user) return;
        States.UI.ShowLaunchLog = CheckShowLaunchLog.Checked == true;
    }

    /// <summary>把设置面板交给页面宿主使用。</summary>
    public FrameworkElement TakeSettingsPage()
    {
        if (PanInstanceSettings.Parent is Panel parent) parent.Children.Remove(PanInstanceSettings);
        PanInstanceSettings.Width = double.NaN;
        PanInstanceSettings.Height = double.NaN;
        PanInstanceSettings.HorizontalAlignment = HorizontalAlignment.Stretch;
        PanInstanceSettings.VerticalAlignment = VerticalAlignment.Stretch;
        PanInstanceSettings.Visibility = Visibility.Visible;
        return PanInstanceSettings;
    }

    /// <summary>当前选中的实例；没有选中时退回本地列表里的第一个。</summary>
    private static string? EnsureSelectedVersion()
    {
        if (!string.IsNullOrWhiteSpace(ModBedrockInstance.SelectedVersionId)) return ModBedrockInstance.SelectedVersionId;
        var versions = ModBedrockInstance.GetLocalVersions();
        if (versions.Count == 0) return null;
        ModBedrockInstance.SelectedVersionId = versions[0];
        return versions[0];
    }
    private static string GetAvatarText(string name) =>
        name.Length > 1 && char.IsHighSurrogate(name[0]) ? name[..2] : name[..1].ToUpperInvariant();

    #region 启动中面板

    // 直接复用 Java 版同款启动面板 CompLaunchingStatus，这里只做线程与文案转接
    public void ShowLaunchOverlay(string? name, bool portable)
    {
        RunOnUi(() =>
        {
            // 与 Java 版一致：背后的输入区放大到 1.2 并淡出
            PanInput.IsHitTestVisible = false;
            PanInput.Visibility = Visibility.Visible;
            ModAnimation.AniStart(new[]
            {
                ModAnimation.AaOpacity(PanInput, -PanInput.Opacity, 120),
                ModAnimation.AaScaleTransform(PanInput,
                    1.2d - ((ScaleTransform)PanInput.RenderTransform).ScaleX, 160)
            }, "Bedrock Launching Input");

            PanLaunching.Show(Lang.Text("Bedrock.Launching.Title"), name,
                Lang.Text(portable ? "Bedrock.Launching.Method.Portable" : "Bedrock.Launching.Method.Store"));
        });
    }

    /// <summary>启动面板收起后，把输入区缩放回 1 并淡入。</summary>
    private void RestoreLaunchInput()
    {
        RunOnUi(() =>
        {
            ModAnimation.AniStart(new[]
            {
                ModAnimation.AaOpacity(PanInput, 1d - PanInput.Opacity, 250, 50),
                ModAnimation.AaScaleTransform(PanInput,
                    1d - ((ScaleTransform)PanInput.RenderTransform).ScaleX, 300, 50,
                    new ModAnimation.AniEaseOutBack(ModAnimation.AniEasePower.Weak)),
                ModAnimation.AaCode(() => PanInput.IsHitTestVisible = true, 200)
            }, "Bedrock Launching Input");
        });
    }

    public void SetLaunchOverlayProgress(double? progress, string? stage = null)
    {
        RunOnUi(() => PanLaunching.SetProgress(progress, stage));
    }

    public void EndLaunchOverlay(bool success, string? stage = null)
    {
        RunOnUi(() => PanLaunching.Finish(success, Lang.Text("Bedrock.Launching.Started"), stage));
    }

    private void RunOnUi(Action action)
    {
        if (Dispatcher.CheckAccess()) action();
        else ModBase.RunInUi(action);
    }

    #endregion
    private void RefreshAccount_Click(object sender, EventArgs e)
    {
        RefreshAccount();
        RefreshStatus();
    }

    private void BtnSwitchAccount_Click(object sender, ModBase.RouteEventArgs e)
    {
        // 账号由启动器接管：弹已保存账号列表（含移除），「登录新账号」走设备码直登，
        // 不再依赖 Xbox 应用与系统注册表登录——那是「进游戏还是本机账号」的根源。
        ShowSavedAccountSwitcher();
    }

    /// <summary>弹出已保存基岩版账号的选择列表，并切换到所选账号。</summary>
    private void ShowSavedAccountSwitcher()
    {
        var saved = ModBedrockAccounts.All.ToList();
        var options = saved.Select((entry, index) => (IMyRadio)new MyListItem
        {
            Title = entry.Gamertag,
            Info = Lang.Text("Symbio.Account.Xuid", entry.Xuid),
            SvgIcon = "lucide/user",
            Type = MyListItem.CheckType.RadioBox,
            Checked = ModBedrockAccounts.IsActive(entry),
            Tag = index
        }).ToList();
        options.Add(new MyListItem
        {
            Title = Lang.Text("Bedrock.Account.SignIn"),
            Info = Lang.Text("Bedrock.Account.SignInHint"),
            SvgIcon = "lucide/user-plus",
            Type = MyListItem.CheckType.RadioBox,
            Tag = -1
        });

        var selected = ModMain.MyMsgBoxSelect(options, Lang.Text("Bedrock.Account.Switch"),
            button1: Lang.Text("Common.Action.Confirm"), button2: Lang.Text("Common.Action.Cancel"));
        if (selected is null) return;

        if (selected.Value < 0 || selected.Value >= saved.Count)
        {
            // 选了「登录新账号」：设备码直登，浏览器完成验证后自动保存并激活。
            StartDeviceCodeLogin();
            return;
        }

        ActivateSavedAccount(saved[selected.Value]);
    }

    /// <summary>设备码登录：复制验证码并打开验证页面，完成后自动写入账号列表。</summary>
    private void StartDeviceCodeLogin()
    {
        // 设备码流程要等浏览器验证；并发调用会互相覆盖账号，按新 UI 的方式加互斥。
        if (Interlocked.Exchange(ref _loginRunning, 1) == 1)
        {
            HintService.Hint(Lang.Text("Bedrock.Account.Waiting"), HintType.Info);
            return;
        }

        BtnSwitchAccount.IsEnabled = false;
        LabAccountHint.Text = Lang.Text("Bedrock.Account.Waiting");
        ModBase.RunInNewThread(() =>
        {
            using var cancellation = new CancellationTokenSource();
            try
            {
                var result = ModMain.frmMain!.Verification.RunAsync<BLoaderXUserLogin.LoginResult>(
                    true, cancellation, BLoaderXUserLogin.LoginAsync).GetAwaiter().GetResult();

                var account = ModBedrockAccounts.SaveLogin(result);
                ModBedrockAccounts.QueueAvatar(account, result.Session, refresh: true);
                if (string.IsNullOrWhiteSpace(result.RefreshToken))
                    ModBase.Log("[Bedrock] 本次登录未取得 refresh_token，账号将按票据有效期缓存，过期后需重新登录",
                        ModBase.LogLevel.Debug);

                ModBase.RunInUi(() =>
                {
                    HintService.Hint(Lang.Text("Bedrock.Account.Switched", result.Session.XblGamertag), HintType.Success);
                    RefreshAccount();
                    RefreshStatus();
                });
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                ModBase.RunInUi(() => RefreshAccount());
            }
            catch (Exception ex)
            {
                ModBase.Log(ex, "基岩版 Xbox 登录失败", ModBase.LogLevel.Hint,
                    userSummary: $"基岩版 Xbox 登录失败：{ex.Message}");
                ModBase.RunInUi(() =>
                {
                    HintService.Hint(Lang.Text("Symbio.Account.SwitchFailed", ex.Message), HintType.Error);
                    RefreshAccount();
                });
            }
            finally
            {
                Interlocked.Exchange(ref _loginRunning, 0);
                ModBase.RunInUi(() => BtnSwitchAccount.IsEnabled = true);
            }
        }, "Bedrock Xbox Login");
    }

    /// <summary>切换到已保存的账号：写回活动标记并刷新显示；会话在下次启动时由模块自动续期。</summary>
    private void ActivateSavedAccount(ModBedrockAccounts.Entry entry)
    {
        LabAccountHint.Text = Lang.Text("Bedrock.Account.Switching", entry.Gamertag ?? entry.Xuid);
        _ = Task.Run(async () =>
        {
            Exception? error = null;
            try
            {
                await ModBedrockAccounts.SetActiveAsync(entry.Xuid).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                error = ex;
            }

            ModBase.RunInUi(() =>
            {
                if (error is not null)
                {
                    ModBase.Log(error, "切换基岩版账号失败", ModBase.LogLevel.Hint);
                    HintService.Hint(Lang.Text("Bedrock.Account.SwitchFailed", error.Message), HintType.Error);
                    return;
                }

                HintService.Hint(Lang.Text("Bedrock.Account.Switched", entry.Gamertag ?? entry.Xuid), HintType.Success);
                RefreshAccount();
                RefreshStatus();
            });
        });
    }

    /// <summary>
    ///     打开 Xbox 应用。先确认当前用户注册了该应用，未安装时直接返回 false，
    ///     避免 explorer 找不到目标后转而打开“文档”文件夹。
    /// </summary>
    private static bool OpenXboxApp()
    {
        var aumid = GetInstalledXboxAppAumid();
        if (aumid is null)
        {
            ModBase.Log("[Bedrock] 未检测到可用的 Xbox 应用，已取消打开", ModBase.LogLevel.Normal);
            return false;
        }

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"shell:AppsFolder\\{aumid}",
                UseShellExecute = true
            });
            ModBase.Log($"[Bedrock] 已打开 Xbox 应用：{aumid}");
            return true;
        }
        catch (Exception ex)
        {
            ModBase.Log($"[Bedrock] 打开 Xbox 应用失败：{ex.Message}", ModBase.LogLevel.Debug);
            return false;
        }
    }

    /// <summary>
    ///     读取当前用户已注册的 Xbox 应用 AUMID，未安装时返回 null。
    /// </summary>
    private static string? GetInstalledXboxAppAumid()
    {
        try
        {
            using var packages = Registry.CurrentUser.OpenSubKey(PackageRepositoryKey);
            if (packages is null) return null;

            foreach (var package in packages.GetSubKeyNames())
            {
                if (!package.StartsWith(XboxAppPackagePrefix, StringComparison.OrdinalIgnoreCase)) continue;

                using var packageKey = packages.OpenSubKey(package);
                if (packageKey is null) continue;

                var appIds = packageKey.GetSubKeyNames();
                var appId = appIds.FirstOrDefault(id =>
                                string.Equals(id, XboxAppApplicationId, StringComparison.OrdinalIgnoreCase))
                            ?? appIds.FirstOrDefault(id =>
                                id.StartsWith(XboxAppApplicationId, StringComparison.OrdinalIgnoreCase));
                if (appId is null) continue;

                var aumid = $"{XboxAppFamilyName}!{appId}";
                ModBase.Log($"[Bedrock] 检测到 Xbox 应用：{aumid}", ModBase.LogLevel.Debug);
                return aumid;
            }
        }
        catch (Exception ex)
        {
            ModBase.Log($"[Bedrock] 检测 Xbox 应用失败：{ex.Message}", ModBase.LogLevel.Debug);
        }

        return null;
    }

    /// <summary>
    ///     未能打开 Xbox 应用时提示安装，用户确认后前往 Microsoft Store。
    /// </summary>
    private static void PromptInstallXboxApp()
    {
        if (ModMain.MyMsgBox(Lang.Text("Bedrock.Account.OpenXboxFailed"),
                Lang.Text("Bedrock.Account.OpenXboxFailedTitle"),
                Lang.Text("Bedrock.Account.InstallXbox"), Lang.Text("Common.Action.Cancel")) != 1)
            return;

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = XboxAppStoreUri,
                UseShellExecute = true
            });
            ModBase.Log("[Bedrock] 已打开 Microsoft Store 的 Xbox 应用页面");
        }
        catch (Exception ex)
        {
            ModBase.Log($"[Bedrock] 打开 Microsoft Store 失败：{ex.Message}", ModBase.LogLevel.Normal);
            ModBase.OpenWebsite(XboxAppStoreWebsite);
        }
    }

    #endregion

    #region 快捷操作

    private void OpenEditor_Click(object sender, MouseButtonEventArgs e)
    {
        if (ModMain.frmBedrockRight is not { IsBedrockInstalled: true })
        {
            ModMain.MyMsgBox(Lang.Text("Bedrock.Editor.NotInstalled"), Lang.Text("Bedrock.Editor.Title"));
            return;
        }

        if (ModBedrockUwp.LaunchEditor()) return;
        ModMain.MyMsgBox(Lang.Text("Bedrock.Editor.Failed"), Lang.Text("Bedrock.Editor.Title"));
    }

    private void BackupWorlds_Click(object sender, MouseButtonEventArgs e)
    {
        var worlds = ModBedrockWorldBackup.GetWorlds();
        if (worlds.Count == 0)
        {
            HintService.Hint(Lang.Text("Bedrock.Backup.None"), HintType.Error);
            return;
        }

        var path = SystemDialogs.SelectSaveFile(
            Lang.Text("Bedrock.Backup.Title"),
            $"Bedrock-Worlds-{DateTime.Now:yyyyMMdd-HHmmss}.zip",
            Lang.Text("Bedrock.Backup.Filter"));
        if (string.IsNullOrEmpty(path)) return;

        Task.Run(() =>
        {
            try
            {
                var count = ModBedrockWorldBackup.BackupAll(path,
                    name => ModBase.RunInUi(() => HintService.Hint(Lang.Text("Bedrock.Backup.Running", name), log: false)));
                ModBase.Log($"[Bedrock] 已备份 {count} 个世界到 {path}", ModBase.LogLevel.Normal);
                HintService.Hint(Lang.Text("Bedrock.Backup.Success", count));
            }
            catch (Exception ex)
            {
                ModBase.Log(ex, "备份基岩版世界失败", ModBase.LogLevel.Feedback,
                    userSummary: Lang.Text("Bedrock.Backup.Failed", ex.Message));
            }
        });
    }

    private void OpenSavesFolder_Click(object sender, MouseButtonEventArgs e)
    {
        var dataDir = FindBedrockDataDir();
        if (dataDir is null)
        {
            ModMain.MyMsgBox(Lang.Text("Bedrock.Folder.NotFound"), Lang.Text("Bedrock.Shortcuts.OpenSaves"));
            return;
        }

        var saves = Path.Combine(dataDir, "games", "com.mojang", "minecraftWorlds");
        OpenFolder(Directory.Exists(saves) ? saves : dataDir, Lang.Text("Bedrock.Folder.Saves"));
    }

    private void OpenPackageFolder_Click(object sender, MouseButtonEventArgs e)
    {
        var dir = ModBedrockInstance.VersionsDirectory;
        if (!Directory.Exists(dir))
        {
            ModMain.MyMsgBox(Lang.Text("Bedrock.Folder.NoPackages"), Lang.Text("Bedrock.Shortcuts.OpenPackages"));
            return;
        }

        OpenFolder(dir, Lang.Text("Bedrock.Folder.Packages"));
    }

    private void OpenScreenshotFolder_Click(object sender, MouseButtonEventArgs e)
    {
        var dataDir = FindBedrockDataDir();
        var shots = dataDir is null ? null : Path.Combine(dataDir, "screenshots");
        if (shots is not null && Directory.Exists(shots))
        {
            OpenFolder(shots, Lang.Text("Bedrock.Folder.Screenshots"));
            return;
        }

        // 回退到 Xbox Game Bar 的截图目录
        var gameBarShots = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "Screenshots");
        if (Directory.Exists(gameBarShots))
        {
            OpenFolder(gameBarShots, Lang.Text("Bedrock.Folder.Screenshots"));
            return;
        }

        ModMain.MyMsgBox(Lang.Text("Bedrock.Folder.NoScreenshots"), Lang.Text("Bedrock.Shortcuts.OpenScreenshots"));
    }

    private void OpenXboxApp_Click(object sender, MouseButtonEventArgs e)
    {
        if (OpenXboxApp()) return;
        PromptInstallXboxApp();
    }

    private static string? FindBedrockDataDir()
    {
        var packages = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Packages");
        foreach (var family in BedrockPackageFamilies)
        {
            var dir = Path.Combine(packages, family, "LocalState");
            if (Directory.Exists(dir)) return dir;
        }

        return null;
    }

    private static void OpenFolder(string path, string name)
    {
        if (!Directory.Exists(path))
        {
            ModMain.MyMsgBox(Lang.Text("Bedrock.Folder.NotFoundPath", name, path),
                Lang.Text("Bedrock.Folder.OpenTitle", name));
            return;
        }

        ModBase.OpenExplorer(path.TrimEnd('\\') + "\\");
    }

    #endregion

    #region 状态

    public void RefreshStatus()
    {
        var selected = GetSelectedLocalVersion();
        var right = ModMain.frmBedrockRight;
        var version = selected ?? right?.BedrockVersion;
        LabLaunchVersion.Text = version ?? "";
        LabLaunchVersion.Visibility = string.IsNullOrWhiteSpace(version)
            ? Visibility.Collapsed
            : Visibility.Visible;

        if (right is null)
        {
            // 右侧页面尚未创建时也要把状态重置为“未检测到”，避免显示上一次的残留信息
            ShapeStatusDot.Fill = (Brush)FindResource("ColorBrushGray4");
            LabStatus.Text = Lang.Text("Bedrock.Status.NotFound");
            SetDetailPath(null);
            return;
        }

        var installed = right.IsBedrockInstalled;
        ShapeStatusDot.Fill = (Brush)FindResource(installed || selected is not null ? "ColorBrush3" : "ColorBrushGray4");
        LabStatus.Text = installed ? Lang.Text("Bedrock.Status.Detected") : Lang.Text("Bedrock.Status.NotFound");
        SetDetailPath(installed ? right.BedrockInstallPath : null);
    }

    /// <summary>当前选中的本地实例：优先配置里的选择，其次内存里记录的版本。</summary>
    private static string? GetSelectedLocalVersion()
    {
        var versions = ModBedrockInstance.GetLocalVersions();
        if (versions.Count == 0) return null;

        var configured = Config.Launch.BedrockSelectedVersion;
        if (!string.IsNullOrWhiteSpace(configured) && versions.Contains(configured)) return configured;

        var memory = ModBedrockInstance.SelectedVersionId;
        if (!string.IsNullOrWhiteSpace(memory) && versions.Contains(memory)) return memory;

        return null;
    }

    /// <summary>路径不直接展示，悬停查看、点击复制。</summary>
    private void SetDetailPath(string? path)
    {
        _detailCopyPath = string.IsNullOrEmpty(path) ? null : path;
        LabDetail.Text = _detailCopyPath is null
            ? Lang.Text("Bedrock.Status.AvailableToDownload")
            : Lang.Text("Bedrock.Status.CopyPathHint");
        LabDetail.ToolTip = _detailCopyPath;
        LabDetail.Cursor = _detailCopyPath is null ? null : Cursors.Hand;
    }

    private void LabDetail_Click(object sender, MouseButtonEventArgs e)
    {
        if (string.IsNullOrEmpty(_detailCopyPath)) return;

        try
        {
            Clipboard.SetText(_detailCopyPath);
            HintService.Hint(Lang.Text("Bedrock.Status.PathCopied"), HintType.Success);
        }
        catch (Exception ex)
        {
            ModBase.Log(ex, "[Bedrock] 复制安装路径失败");
            HintService.Hint(Lang.Text("Bedrock.Status.PathCopyFailed"), HintType.Error);
        }
    }

    #endregion
}
