using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using PCL.Core.App;
using PCL.Core.Minecraft;
using PCL.Core.UI;
using PCL.Core.App.Localization;

namespace PCL;

public partial class JavaSettingsView
{
    private bool isLoad = false;

    public ModLoader.LoaderTask<bool, List<JavaEntry>> loader;

    public JavaSettingsView()
    {
        InitializeComponent();
        loader = new ModLoader.LoaderTask<bool, List<JavaEntry>>("JavaPageLoader", Load_GetJavaList);
        Loaded += PageSetupLaunch_Loaded;
        TextJavaScanDirs.Text = Config.Launch.JavaScanDirs;
        TextJavaScanDirs.TextChanged += TextJavaScanDirs_TextChanged;
    }

    private DateTime _scanDirsSaveTime = DateTime.MinValue;

    /// <summary>保存自定义扫描目录并在停止输入 800ms 后强制重新扫描。</summary>
    private void TextJavaScanDirs_TextChanged(object sender, TextChangedEventArgs e)
    {
        Config.Launch.JavaScanDirs = TextJavaScanDirs.Text;
        _scanDirsSaveTime = DateTime.Now;
        _ = Task.Run(async () =>
        {
            await Task.Delay(800);
            if (DateTime.Now - _scanDirsSaveTime < TimeSpan.FromMilliseconds(750)) return;
            await JavaService.JavaManager.ScanJavaAsync(force: true);
            ModBase.RunInUi(() =>
            {
                if (IsLoaded) loader.Start(true, true);
            });
        });
    }

    private void PageSetupLaunch_Loaded(object sender, RoutedEventArgs e)
    {
        PageLoaderInit(PanLoad, CardLoad, PanMain, null, loader, _ => OnLoadFinished(), Load_Input);
    }

    private object Load_Input()
    {
        return false;
    }

    private void Load_GetJavaList(ModLoader.LoaderTask<bool, List<JavaEntry>> loader)
    {
        if (loader.input || loader.isForceRestarting)
        {
            JavaService.JavaManager.ScanJavaAsync(force: true).GetAwaiter().GetResult();
            JavaService.JavaManager.CheckAllAvailability();
        }
        loader.output = ModJava.Javas.GetSortedJavaList();
    }

    private void OnLoadFinished()
    {
        PanContent.Children.Clear();
        var itemAuto = new SelectionRow
        {
            Type = SelectionRow.CheckType.RadioBox,
            Title = Lang.Text("Setup.Java.AutoSelect.Title"),
            Info = Lang.Text("Setup.Java.AutoSelect.Info")
        };
        itemAuto.Check += (sender, e) => Config.Launch.SelectedJava = "";
        PanContent.Children.Add(itemAuto);
        var currentSetJava = Config.Launch.SelectedJava;
        foreach (var entry in ModJava.Javas.GetSortedJavaList())
        {
            var item = ItemBuild(entry);
            PanContent.Children.Add(item);
            if (entry.Installation.JavaExePath == currentSetJava)
                item.SetChecked(true, false, false);
        }

        if (string.IsNullOrEmpty(currentSetJava))
            itemAuto.SetChecked(true, false, false);
    }
    
    private SelectionRow ItemBuild(JavaEntry j)
    {
        var item = new SelectionRow();
        var versionTypeDesc = j.Installation.IsJre ? "JRE" : "JDK";
        var versionNameDesc = j.Installation.MajorVersion.ToString();
        item.Title = $"{versionTypeDesc} {versionNameDesc}";

        item.Info = j.Installation.JavaFolder;
        var displayTags = new List<string>();
        var displayBits = j.Installation.Is64Bit ? "64 Bit" : "32 Bit";
        displayTags.Add(displayBits);
        var displayBrand = j.Installation.Brand.ToString();
        displayTags.Add(displayBrand);
        item.Tags = displayTags;

        item.Type = SelectionRow.CheckType.RadioBox;
        item.Check += (sender, e) =>
        {
            if (!j.Installation.IsStillAvailable)
            {
                HintService.Hint(Lang.Text("Setup.Java.Unavailable"));
                return;
            }

            if (j.IsEnabled)
                Config.Launch.SelectedJava = j.Installation.JavaExePath;
            else
            {
                HintService.Hint(Lang.Text("Setup.Java.EnableBeforeSelect"));
                e.handled = true;
            }
        };
        var btnOpenFolder = new SymbioIconButton();
        btnOpenFolder.SvgIcon = "lucide/folder-open";
        btnOpenFolder.ToolTip = Lang.Text("Common.Action.Open");
        btnOpenFolder.Click += (sender, e) =>
        {
            if (!j.Installation.IsStillAvailable)
            {
                HintService.Hint(Lang.Text("Setup.Java.Unavailable"));
                return;
            }

            ModBase.OpenExplorer(j.Installation.JavaFolder);
        };
        var btnInfo = new SymbioIconButton();
        btnInfo.SvgIcon = "lucide/info";
        btnInfo.ToolTip = Lang.Text("Setup.Java.Detail.ToolTip");
        btnInfo.Click += (sender, e) =>
        {
            if (!j.Installation.IsStillAvailable)
            {
                HintService.Hint(Lang.Text("Setup.Java.Unavailable"));
                return;
            }

            ModMain.MyMsgBox(
                Lang.Text("Setup.Java.Info.Format",
                    versionTypeDesc,
                    j.Installation.Version.ToString(),
                    j.Installation.Architecture.ToString(),
                    displayBits,
                    displayBrand,
                    j.Installation.JavaFolder),
                Lang.Text("Setup.Java.Info.Title"));
        };
        var btnEnableSwitch = new SymbioIconButton();
        
        item.Buttons = [btnOpenFolder, btnInfo, btnEnableSwitch];

        void UpdateEnableStyle(bool isCurEnable)
        {
            if (!j.Installation.IsStillAvailable)
            {
                HintService.Hint(Lang.Text("Setup.Java.Unavailable"));
                return;
            }

            if (isCurEnable)
            {
                item.LabTitle.TextDecorations = null;
                item.LabTitle.SetResourceReference(TextBlock.ForegroundProperty, "SyText");
                btnEnableSwitch.SvgIcon = "lucide/circle-minus";
                btnEnableSwitch.ToolTip = Lang.Text("Setup.Java.Disable");
            }
            else
            {
                item.LabTitle.TextDecorations = TextDecorations.Strikethrough;
                item.LabTitle.SetResourceReference(TextBlock.ForegroundProperty, "SyTextTertiary");
                btnEnableSwitch.SvgIcon = "lucide/circle-check";
                btnEnableSwitch.ToolTip = Lang.Text("Setup.Java.Enable");
            }
        }
        
        btnEnableSwitch.Click += (_, _) =>
        {
            try
            {
                var target = ModJava.Javas.AddOrGet(j.Installation.JavaExePath);
                if (target is null)
                {
                    HintService.Hint(Lang.Text("Setup.Java.Unavailable"));
                    return;
                }

                if (target.IsEnabled && Config.Launch.SelectedJava == target.Installation.JavaExePath)
                {
                    HintService.Hint(Lang.Text("Setup.Java.DeselectBeforeDisable"));
                    return;
                }

                target.IsEnabled = !target.IsEnabled;
                UpdateEnableStyle(target.IsEnabled);
                ModJava.Javas.SaveConfig();
            }
            catch (Exception ex)
            {
                ModBase.Log(
                    ex,
                    Lang.Text("Setup.Java.EnableFailed"),
                    ModBase.LogLevel.Hint,
                    userSummary: Lang.Text("Setup.Java.EnableFailed"));
            }
        };
        UpdateEnableStyle(j.IsEnabled);

        return item;
    }

    private void BtnAdd_Click(object sender, System.Windows.RoutedEventArgs e)
    {
        var ret = SystemDialogs.SelectFile(Lang.Text("Setup.Java.SelectFile.Filter"), Lang.Text("Setup.Java.SelectFile.Title"));
        if (string.IsNullOrEmpty(ret) || !File.Exists(ret))
            return;
        if (ModJava.Javas.Exist(ret))
            HintService.Hint(Lang.Text("Setup.Java.AlreadyExists"));
        else
            Dispatcher.BeginInvoke(new Action(async () =>
            {
                await Task.Run(() =>
                {
                    ModJava.Javas.AddOrGet(ret);
                    ModJava.Javas.SaveConfig();
                });
                if (ModJava.Javas.Exist(ret))
                {
                    HintService.Hint(Lang.Text("Setup.Java.Added"), HintType.Success);
                    loader.Start(true, true);
                }
                else
                {
                    HintService.Hint(Lang.Text("Setup.Java.AddFailed"), HintType.Error);
                }
            }));
    }

    private void BtnDownload_Click(object sender, RoutedEventArgs e)
    {
        var majors = new[] { 8, 11, 17, 21, 25 };
        // 在同一个弹窗里直接列出「主版本 × JRE/JDK」，默认使用 Eclipse Temurin 发行版，
        // 用户无需再逐层确认；需要冷门发行版时可走底部的更多发行版流程。
        var choices = new List<(int Major, string PackageType, string TitleKey, string InfoKey)>();
        foreach (var major in majors)
        {
            choices.Add((major, "jre", "Setup.Java.Download.TypeJre", "Setup.Java.Download.TypeJreInfo"));
            choices.Add((major, "jdk", "Setup.Java.Download.TypeJdk", "Setup.Java.Download.TypeJdkInfo"));
        }
        var options = choices.Select(choice => (IMyRadio)new SelectionRow
        {
            Type = SelectionRow.CheckType.RadioBox,
            Title = $"Java {choice.Major} · {Lang.Text(choice.TitleKey)}",
            Info = Lang.Text(choice.InfoKey)
        }).ToList();
        options.Add(new SelectionRow
        {
            Type = SelectionRow.CheckType.RadioBox,
            Title = Lang.Text("Setup.Java.Download.MoreTitle"),
            Info = Lang.Text("Setup.Java.Download.MoreInfo")
        });
        var selection = ModMain.MyMsgBoxSelect(options, Lang.Text("Setup.Java.Download.PickTitle"),
            button2: Lang.Text("Common.Action.Cancel"));
        if (selection is null || selection.Value < 0 || selection.Value >= options.Count) return;

        void Start(int major, string distribution, string packageType) =>
            ModJava.StartJavaDownload(major, distribution, () => loader.Start(true, true), packageType);

        if (selection.Value < choices.Count)
        {
            var choice = choices[selection.Value];
            Start(choice.Major, "temurin", choice.PackageType);
            return;
        }

        // 更多发行版：发行版 → 包类型 → 主版本
        var distributions = ModJavaFoojay.SupportedDistributions;
        var distributionOptions = distributions.Select(item => (IMyRadio)new SelectionRow
        {
            Type = SelectionRow.CheckType.RadioBox,
            Title = item.Name,
            Info = item.Id
        }).ToList();
        var distribution = ModMain.MyMsgBoxSelect(distributionOptions,
            Lang.Text("Setup.Java.Download.DistributionTitle"), button2: Lang.Text("Common.Action.Cancel"));
        if (distribution is null || distribution.Value < 0 || distribution.Value >= distributions.Count) return;

        var packageTypes = new (string Id, string TitleKey, string InfoKey)[]
        {
            ("jre", "Setup.Java.Download.TypeJre", "Setup.Java.Download.TypeJreInfo"),
            ("jdk", "Setup.Java.Download.TypeJdk", "Setup.Java.Download.TypeJdkInfo")
        };
        var typeOptions = packageTypes.Select(item => (IMyRadio)new SelectionRow
        {
            Type = SelectionRow.CheckType.RadioBox,
            Title = Lang.Text(item.TitleKey),
            Info = Lang.Text(item.InfoKey)
        }).ToList();
        var packageType = ModMain.MyMsgBoxSelect(typeOptions,
            Lang.Text("Setup.Java.Download.PackageTypeTitle"), button2: Lang.Text("Common.Action.Cancel"));
        if (packageType is null || packageType.Value < 0 || packageType.Value >= packageTypes.Length) return;

        var versionOptions = majors.Select(major => (IMyRadio)new SelectionRow
        {
            Type = SelectionRow.CheckType.RadioBox,
            Title = $"Java {major}"
        }).ToList();
        var version = ModMain.MyMsgBoxSelect(versionOptions, Lang.Text("Setup.Java.Download.VersionTitle"),
            button2: Lang.Text("Common.Action.Cancel"));
        if (version is null || version.Value < 0 || version.Value >= majors.Length) return;

        Start(majors[version.Value], distributions[distribution.Value].Id, packageTypes[packageType.Value].Id);
    }
}
